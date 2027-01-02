using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Antiphon.Server.Api.Endpoints;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.HostLoad;
using Antiphon.Server.Infrastructure.Orchestration;
using Antiphon.Server.Infrastructure.Realtime;
using Antiphon.Server.Infrastructure.Security;
using Antiphon.Tests.Application;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Serilog.Core;
using Serilog.Events;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Api;

[Category("Integration")]
[ClassDataSource<C2531Factory>(Shared = SharedType.PerClass)]
public sealed class C2531HeldSyncDebtTests(C2531Factory factory)
{
    private static CancellationToken Ct => TestContext.Current!.Execution.CancellationToken;
    private static DateTime Cutoff => new(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc);
    // Host-load stamps are written by the observer that runs in this host. A refused request
    // is unchanged only once those columns are left out of the image.
    private static readonly JsonSerializerOptions SnapshotJson = new(JsonSerializerOptions.Default)
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { OmitLoadObservation } },
    };

    private static void OmitLoadObservation(JsonTypeInfo info)
    {
        if (info.Type != typeof(AgentTaskEvent)) return;
        foreach (var property in info.Properties)
            if (property.Name.StartsWith("Load", StringComparison.Ordinal))
                property.ShouldSerialize = static (_, _) => false;
    }

    private static string Json(object? value) => JsonSerializer.Serialize(value, SnapshotJson);

    [Test, NotInParallel("c2531-due")]
    public async Task ReleasedSucceeded()
    {
        using var s = await SeedAsync((task, debt) =>
        {
            task.RemoteWorkspaceSlotReleasedAt = Cutoff.AddDays(-1);
            task.RemoteWorktreePath = null;
            debt.ReasonCode = RemoteSettlementSyncReasons.SettlementSyncEpisodeChanged;
            debt.NextAttemptAt = Cutoff;
        }, evidence: true);
        var clock = new FakeTimeProvider(Cutoff);
        await using (var db = factory.Db())
        {
            var sweep = C2531Seed.Sweep(db, clock, new MockEventBus());
            (await new SettlementSyncRecoveryStore(db).ListDueAsync(Cutoff, Ct)).Select(row => row.Debt.Id).ToArray().ShouldBe(new[] { s.Debt.Id }, "aged due");
            (await sweep.SweepAsync(Ct)).ShouldBe(0, "aged attempts");
            var aged = await db.AgentTaskSyncDebts.SingleAsync(d => d.Id == s.Debt.Id, Ct);
            aged.State.ShouldBe(AgentTaskSyncDebtState.Held, "aged-restamp");
            aged.Attempts.ShouldBe(s.Debt.Attempts, "no attempt");
            aged.NextAttemptAt.ShouldBe(Cutoff.AddHours(1), "hourly");
            aged.Revision.ShouldBe(s.Debt.Revision + 1, "restamp revision");
            aged.RemoteWorktreePath.ShouldNotBeNull("historic path");
            s.Task.RemoteWorktreePath.ShouldBeNull("released");
        }
        clock.Advance(TimeSpan.FromHours(1));
        await ViewsAsync(s, true, clock.GetUtcNow().UtcDateTime);
        using var limit = Deadline();
        using var socket = await factory.Server.CreateWebSocketClient()
            .ConnectAsync(new Uri("ws://localhost/hubs/antiphon"), limit.Token);
        var recipient = new Dashboard(socket, s.Task, limit.Token);
        await recipient.ListenAsync();
        await ResolveAsync(s, "   x   ", "released", recipient, limit.Token);
    }

    [Test]
    public async Task FailedWithAnotherHolder()
    {
        using var s = await SeedAsync((task, debt) =>
        {
            task.Status = AgentTaskStatus.Failed;
            task.Attempt = debt.Attempt = 2;
        }, evidence: true, sibling: true);
        await ViewsAsync(s, true);
        s.FailPublish = true;
        await ResolveAsync(s, "preserved by actor=Alice, \"checked\"!".PadRight(200, '.'), "missed-publish", null, Ct);
        s.PublishFailures.ShouldBe(1, "missed once");
    }

    [Test]
    public async Task CanceledPriorAttempt()
    {
        using var s = await SeedAsync((task, debt) =>
        {
            task.Status = AgentTaskStatus.Canceled;
            task.Attempt = 3;
            debt.Attempts = 48;
            debt.ReasonCode = RemoteSettlementSyncReasons.SettlementSyncAttemptsExhausted;
            debt.SourceSha = new string('c', 64);
        }, evidence: true);
        await ViewsAsync(s, true);
        await ResolveAsync(s, "retained elsewhere", "prior", null, Ct);
    }

    private async Task ResolveAsync(C2531Subject s, string reason, string label, Dashboard? recipient, CancellationToken ct)
    {
        var before = await ImageAsync(s);
        using var response = await PostAsync(s, ct, reason);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, label);
        var after = await ImageAsync(s);
        var debt = after.Debt!;
        debt.State.ToString().ShouldBe("Abandoned", "stored state");
        ((int)debt.State).ShouldBe(4, "persisted ordinal");
        debt.ConfirmedSha.ShouldBeNull("confirmation");
        debt.SourceReadyAt.ShouldBeNull("ready timestamp");
        debt.NextAttemptAt.ShouldBeNull("no retry");
        debt.Attempts.ShouldBe(before.Debt!.Attempts, "attempts-after");
        debt.ReasonCode.ShouldBe("settlement_sync_abandoned", "disposition code");
        debt.Revision.ShouldBe(before.Debt.Revision + 1, "revision");
        debt.UpdatedAt.Kind.ShouldBe(DateTimeKind.Utc, "UTC");
        debt.UpdatedAt.ShouldBeGreaterThan(before.Debt.UpdatedAt, "update");
        var expected = before.Debt;
        expected.State = (AgentTaskSyncDebtState)4;
        expected.NextAttemptAt = null;
        expected.ReasonCode = "settlement_sync_abandoned";
        expected.Revision++;
        expected.UpdatedAt = debt.UpdatedAt;
        Json(debt).ShouldBe(Json(expected), "all original coordinates");
        after.History.ShouldBe(before.History, "immutable evidence");
        Json(after.Sibling).ShouldBe(Json(before.Sibling), "other debt");
        var audit = Audit(before, after, s, reason);
        s.Observations.Single().ShouldBe(("Abandoned", 1), "visible-at-publish");
        if (recipient != null)
            (await recipient.DrainAsync()).ShouldBe(1, "recipient");

        // Recover via a fresh reader without using the POST receipt, even on the prior attempt.
        using var client = factory.CreateClient();
        JsonElement detail;
        using (TestTiming.BeginPhase(TestPhaseKind.NetworkLoopback, "after"))
            detail = await client.GetFromJsonAsync<JsonElement>($"/api/agent-tasks/{s.Task.Id}", ct);
        var item = detail.GetProperty("events").EnumerateArray().Single(e => e.GetProperty("type").GetString() == "Warning");
        item.GetProperty("detail").GetString().ShouldBe(audit.Detail, "timeline audit");
        item.GetProperty("at").GetDateTime().ShouldBe(audit.At, "timeline time");
        var current = detail.TryGetProperty("syncDebt", out var value) && value.ValueKind == JsonValueKind.Object;
        if (s.Task.Attempt == debt.Attempt)
        {
            (current ? value.GetProperty("id").GetGuid() : (Guid?)null).ShouldBe(debt.Id, "catch-up");
            value.GetProperty("state").GetString().ShouldBe("Abandoned", "detail state");
            value.GetProperty("reasonCode").GetString().ShouldBe(debt.ReasonCode, "detail reason");
            value.GetProperty("confirmedSha").ValueKind.ShouldBe(JsonValueKind.Null, "detail confirmation");
            value.GetProperty("sourceReadyAt").ValueKind.ShouldBe(JsonValueKind.Null, "detail time");
        }
        else current.ShouldBeFalse("no current debt");
        await ReceiptAsync(response, audit, s, ct);
        await ViewsAsync(s, false);
        factory.SessionRunner.LaunchAttempts.ShouldBeEmpty("no runner");
    }

    private static AgentTaskEvent Audit(Image before, Image after, C2531Subject s, string reason)
    {
        var added = after.Events.ExceptBy(before.Events.Select(e => e.Id), e => e.Id).Single();
        Json(after.Events.Where(e => e.Id != added.Id)).ShouldBe(Json(before.Events), "settlement history");
        added.Type.ShouldBe(AgentTaskEventType.Warning, "audit type");
        added.At.ShouldBe(after.Debt!.UpdatedAt, "same UTC timestamp");
        var info = JsonSerializer.Deserialize<JsonElement>(added.Detail);
        info.GetProperty("actor").GetString().ShouldBe("operator", "actor");
        info.GetProperty("taskId").GetGuid().ShouldBe(s.Task.Id, "task link");
        info.GetProperty("debtId").GetGuid().ShouldBe(s.Debt.Id, "debt link");
        info.GetProperty("settlementEventId").GetGuid().ShouldBe(s.Debt.SettlementEventId, "settlement link");
        info.GetProperty("attempt").GetInt32().ShouldBe(s.Debt.Attempt, "audit-attempt");
        info.GetProperty("sourceSha").GetString().ShouldBe(s.Debt.SourceSha, "source");
        info.GetProperty("previousReasonCode").GetString().ShouldBe(s.Debt.ReasonCode, "previous reason");
        info.GetProperty("disposition").GetString().ShouldBe("Abandoned", "audit disposition");
        info.GetProperty("reason").GetString().ShouldBe(reason.Trim(), "operator reason");
        var timestamp = info.GetProperty("at").GetDateTime();
        timestamp.Kind.ShouldBe(DateTimeKind.Utc, "audit UTC");
        timestamp.AddTicks(-(timestamp.Ticks % 10)).ShouldBe(added.At, "audit microseconds");
        return added;
    }

    private static async Task ReceiptAsync(HttpResponseMessage response, AgentTaskEvent audit, C2531Subject s, CancellationToken ct)
    {
        var receipt = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        receipt.GetProperty("debtId").GetGuid().ShouldBe(s.Debt.Id, "receipt debt");
        receipt.GetProperty("state").GetString().ShouldBe("Abandoned", "receipt state");
        audit.Id.ShouldNotBe(Guid.Empty, "audit id");
        receipt.GetProperty("auditEventId").GetGuid().ShouldBe(audit.Id, "receipt link");
    }

    private async Task ViewsAsync(C2531Subject s, bool before, DateTime? time = null)
    {
        using var span = TestTiming.BeginPhase(TestPhaseKind.DbSnapshot, "source-snapshot");
        var now = time ?? Cutoff.AddDays(3);
        var id = s.Task.Id;
        var when = before ? "before" : "after";
        await using var db = factory.Db();
        var expected = new List<AgentTaskSyncDebt>();
        if (before) expected.Add(s.Debt);
        if (s.Sibling != null) expected.Add(s.Sibling);
        var ids = expected.Select(d => d.Id).Order().ToArray();
        var due = await new SettlementSyncRecoveryStore(db).ListDueAsync(now, Ct);
        due.Count.ShouldBeLessThan(32, "complete due set");
        due.Select(row => row.Debt.Id).Where(d => d == s.Debt.Id || d == s.Sibling?.Id).Order().ToArray().ShouldBe(ids, "due-" + when);
        var open = (await new AttentionStore(db).ListOpenSyncDebtsAsync(Ct)).Where(d => d.TaskId == id).ToList();
        open.Select(d => d.Id).Order().ToArray().ShouldBe(ids, "open-" + when);
        var warnings = SettlementSyncDebtAttention.Build(open, [s.Task], now, new DelegationSettings())
            .ToDictionary(i => i.ConditionKey!);
        warnings.Count.ShouldBe(ids.Length, "warnings");
        foreach (var held in expected)
        {
            var warning = warnings[$"settlement-sync-debt:{held.Id:D}"];
            warning.TaskId.ShouldBe(id, "warning owner");
            warning.Evidence.ShouldContain($"task={id:D}; attempt={held.Attempt}; source={held.SourceSha};");
        }
        var protectedIds = await new RefProtectionReader(db).ProtectedTaskIdsAsync([id], Ct);
        var retained = ids.Length != 0;
        protectedIds.Contains(id).ShouldBe(retained, "ref-" + when);
        var runner = await new RunnerWorktreeRetentionStore(db).HasUnpaidSyncDebtAsync(id, Ct);
        var desktop = await new DesktopLegacyReleaseStore(db).ListUnpaidSyncDebtTaskIdsAsync(id, Ct);
        (runner, desktop.Contains(id)).ShouldBe((retained, retained), "retention-" + when);
        var sources = await new CardSiblingInventoryStore(db).ListUnpaidSyncDebtsAsync([id], Ct);
        sources.Any(d => d.Id == s.Debt.Id && d.SourceSha == s.Debt.SourceSha).ShouldBeTrue("sibling-source");
    }

    [Test]
    public async Task OperatorRequired()
    {
        using var s = await SeedAsync();
        using var unknown = await SeedAsync(orphan: true);
        var project = new Project { Id = Guid.NewGuid(), Name = "credential", LocalRepositoryPath = s.Task.RepoPath };
        await using (var db = factory.Db())
        {
            var id = Guid.NewGuid();
            db.Add(project);
            db.Add(new AgentTask
            {
                Id = id, RootTaskId = id, Kind = AgentTaskKind.Orchestrator, Status = AgentTaskStatus.Working,
                Title = "caller", Goal = "caller", WorkingDirectory = s.Task.WorkingDirectory,
                RepoPath = s.Task.RepoPath, ProjectId = project.Id, TokenHash = AgentTaskService.HashToken(factory.TaskCredential),
            });
            await db.SaveChangesAsync(Ct);
        }
        var before = await ImageAsync(s);
        var orphanBefore = await ImageAsync(unknown);
        foreach (var label in new[] { "task-only", "missing", "wrong", "task-plus-wrong", "unknown-invalid" })
        {
            var target = label == "unknown-invalid" ? unknown : s;
            using var response = await PostAsync(target, Ct, target == unknown ? "" : "valid", auth: label);
            await ErrorAsync(response, HttpStatusCode.Forbidden, "operator_token_required", label);
            target.Accesses.Count.ShouldBe(0, "no recovery lookup");
            await UnchangedAsync(target, target == unknown ? orphanBefore : before, label);
        }
        factory.Log.Leaked.ShouldBeFalse("credential in log");
    }

    [Test]
    public async Task InvalidRequest()
    {
        using var s = await SeedAsync();
        var before = await ImageAsync(s);
        var sha = s.Debt.SourceSha!;
        async Task Invalid(string label, string field, object body, Guid? taskId = null)
        {
            using var response = await PostAsync(s, Ct, body: body, taskId: taskId);
            await ErrorAsync(response, HttpStatusCode.UnprocessableEntity, "validation_failed", label, field);
            await UnchangedAsync(s, before, label);
        }
        await Invalid("no-attempt", "expectedAttempt", new { expectedSourceSha = sha, reason = "ok" });
        await Invalid("no-source", "expectedSourceSha", new { expectedAttempt = 1, reason = "ok" });
        await Invalid("no-reason", "reason", new { expectedAttempt = 1, expectedSourceSha = sha });
        foreach (var attempt in new[] { 0, -1 })
            await Invalid("attempt range", "expectedAttempt", Body(s, attempt: attempt));
        await Invalid("short-source", "expectedSourceSha", Body(s, source: sha[..39]));
        await Invalid("non-hex", "expectedSourceSha", Body(s, source: sha[..39] + "z"));
        factory.Services.GetRequiredService<ILogger<C2531Factory>>().LogWarning("C2531 log control");
        factory.Log.Control.ShouldBeTrue("connected log sink");
        await Invalid("long", "reason", Body(s, factory.Log.Marker.PadRight(201, 'x')));
        factory.Log.BodyHits.ShouldBe(0, "body-in-log");
        foreach (var (label, reason) in new[]
        {
            ("blank", "   "), ("control", "a\tb"), ("format", "a\u202eb"), ("tag", "a\U000e0041b"),
            ("line-separator", "a\u2028b"), ("paragraph", "a\u2029b"),
        })
            await Invalid(label, "reason", Body(s, reason));
        var unknown = Guid.NewGuid();
        await Invalid("credential", "reason", Body(s, "x" + factory.Credential + "y"), unknown);
        await Invalid("upper-credential", "reason", Body(s, "x" + factory.Credential.ToUpperInvariant() + "y"), unknown);
        factory.Log.Leaked.ShouldBeFalse("credential in log");

        using var orphan = await SeedAsync(orphan: true);
        using var foreign = await SeedAsync();
        var foreignBefore = await ImageAsync(foreign);
        var orphanBefore = await ImageAsync(orphan);
        foreach (var (target, debtId, label) in new[]
        {
            (orphan, orphan.Debt.Id, "missing-task"), (s, Guid.NewGuid(), "missing-debt"), (s, foreign.Debt.Id, "foreign-debt"),
        })
        {
            using var response = await PostAsync(target, Ct, debtId: debtId);
            await ErrorAsync(response, HttpStatusCode.NotFound, "not_found", label);
            await UnchangedAsync(s, before, label);
            await UnchangedAsync(target == orphan ? orphan : foreign, target == orphan ? orphanBefore : foreignBefore, label);
        }
    }

    [Test]
    public async Task ObservedSettlementStillRefuses()
    {
        using var s = await SeedAsync();
        Image before;
        await using (var hold = factory.Db())
        {
            await using var tx = await hold.Database.BeginTransactionAsync(Ct);
            await hold.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT pg_advisory_xact_lock(hashtext({"host-load:events"}))", Ct);
            var ids = await hold.AgentTaskEvents.Where(e => e.AgentTaskId == s.Task.Id).Select(e => e.Id).ToListAsync(Ct);
            ids.ShouldNotBeEmpty("settlement event");
            await hold.HostLoadObservedEvents.Where(o => ids.Contains(o.EventId)).ExecuteDeleteAsync(Ct);
            (await hold.AgentTaskEvents.Where(e => ids.Contains(e.Id))
                .ExecuteUpdateAsync(u => u.SetProperty(e => e.LoadObservationPending, true), Ct))
                .ShouldBe(ids.Count, "reopened");
            before = await ReadImageAsync(hold, s);
            before.Events.ShouldAllBe(e => e.LoadAttempt != null && e.LoadObservationPending, "held the flag");
            await tx.CommitAsync(Ct);
        }

        using (var response = await PostAsync(s, Ct, body: new { expectedAttempt = s.Debt.Attempt, expectedSourceSha = s.Debt.SourceSha }))
            await ErrorAsync(response, HttpStatusCode.UnprocessableEntity, "validation_failed", "observed", "reason");

        await using var scope = factory.Services.CreateAsyncScope();
        var observer = scope.ServiceProvider.GetRequiredService<HostLoadTaskWindowObserver>();
        for (var pass = 0; pass < 6; pass++)
        {
            await observer.ReconcileAsync(Ct);
            await using var seen = factory.Db();
            if (await seen.AgentTaskEvents.Where(e => e.AgentTaskId == s.Task.Id).AllAsync(e => !e.LoadObservationPending, Ct))
                break;
        }
        await using (var db = factory.Db())
            (await db.AgentTaskEvents.Where(e => e.AgentTaskId == s.Task.Id).Select(e => e.LoadObservationPending).ToListAsync(Ct))
                .ShouldAllBe(p => !p, "observer cleared the flag");
        await UnchangedAsync(s, before, "observed");
    }

    [Test]
    public async Task IneligibleDebt()
    {
        async Task Refused(string label, Action<AgentTask, AgentTaskSyncDebt> configure, int? attempt = null, string? source = null)
        {
            using var s = await SeedAsync(configure);
            var before = await ImageAsync(s);
            using var response = await PostAsync(s, Ct, body: Body(s, attempt: attempt, source: source));
            await ErrorAsync(response, HttpStatusCode.Conflict, "sync_debt_changed", label);
            await UnchangedAsync(s, before, label);
        }
        foreach (var live in new[] { AgentTaskStatus.Queued, AgentTaskStatus.Dispatched, AgentTaskStatus.Working, AgentTaskStatus.Blocked })
            await Refused(live.ToString().ToLowerInvariant(), (t, _) => t.Status = live);
        foreach (var state in new[] { AgentTaskSyncDebtState.Pending, AgentTaskSyncDebtState.Ready, AgentTaskSyncDebtState.Superseded })
            await Refused(state.ToString().ToLowerInvariant(), (_, d) => d.State = state);
        await Refused("confirmed-sha", (_, d) => d.ConfirmedSha = d.SourceSha);
        await Refused("ready-time", (_, d) => d.SourceReadyAt = Cutoff);
        await Refused("missing-source", (_, d) => d.SourceSha = null, source: new string('b', 40));
        await Refused("wrong-attempt", (t, _) => t.Attempt = 3, attempt: 3);
        await Refused("stale-source", (_, _) => { }, source: new string('b', 39) + "a");
        await Refused("future", (t, d) => { t.Attempt = 2; d.Attempt = 3; });
    }

    [Test, NotInParallel("c2531-due")]
    public async Task RacingWriters()
    {
        await CompetingOperatorsAsync();
        await WinningSweepAsync();
        await ReopenedAsync();

        // Probe the revision predicate independently of writers serialized by the task lock.
        using var s = await SeedAsync();
        var before = await ImageAsync(s);
        s.Restamp = Cutoff.AddDays(8);
        using var response = await PostAsync(s, Ct);
        s.Restamped.ShouldBe(1, "competing revision");
        s.TerminalRows.Single().ShouldBe(0, "restamp");
        await ErrorAsync(response, HttpStatusCode.Conflict, "sync_debt_changed", "lost-write");
        before.Debt!.Revision++;
        before.Debt.NextAttemptAt = s.Restamp;
        before.Debt.UpdatedAt = s.Restamp.Value.AddHours(-1);
        await UnchangedAsync(s, before, "restamp survives");
    }

    private async Task CompetingOperatorsAsync()
    {
        using var s = await SeedAsync();
        var before = await ImageAsync(s);
        using var limit = Deadline();
        var ct = limit.Token;
        var gate = new Gate();
        s.AfterUpdate = gate.PauseAsync;
        var a = PostAsync(s, ct, "A");
        Task<HttpResponseMessage>? b = null;
        try
        {
            if (await Task.WhenAny(a, gate.Entered.Task).WaitAsync(ct) == a)
                (await a).StatusCode.ShouldBe(HttpStatusCode.OK, "A");
            var holder = await gate.Entered.Task.WaitAsync(ct);
            s.AfterUpdate = null;
            b = Waiter(s, ct);
            await BlockedAsync(s, holder, b, ct);
        }
        finally
        {
            gate.Release.TrySetResult();
            s.AfterUpdate = null;
            await a;
            if (b != null) await b;
        }
        using var winner = await a;
        using var loser = await b!;
        winner.StatusCode.ShouldBe(HttpStatusCode.OK, "A");
        await ErrorAsync(loser, HttpStatusCode.Conflict, "sync_debt_changed", "B");
        var after = await ImageAsync(s);
        after.Debt!.State.ToString().ShouldBe("Abandoned", "committed winner");
        after.Debt.Revision.ShouldBe(before.Debt!.Revision + 1, "one update");
        await ReceiptAsync(winner, Audit(before, after, s, "A"), s, ct);
        using var repeat = await PostAsync(s, ct, "A");
        await ErrorAsync(repeat, HttpStatusCode.Conflict, "sync_debt_changed", "repeat");
        await UnchangedAsync(s, after, "winner retained", 1);
        s.TerminalRows.ToArray().ShouldBe(new[] { 1 }, "one write");
    }

    private async Task WinningSweepAsync()
    {
        using var git = new ControlledLandingGit();
        var due = Cutoff.AddHours(-1);
        using var s = await SeedAsync((_, debt) =>
        {
            debt.ReasonCode = RemoteSettlementSyncReasons.SettlementSyncAttemptsExhausted;
            debt.Attempts = 48;
            debt.SourceSha = git.SourceHead;
            debt.NextAttemptAt = due;
        }, path: git.Source);
        var before = await ImageAsync(s);
        await using var db = factory.Db();
        (await new SettlementSyncRecoveryStore(db).ListDueAsync(due, Ct)).Select(row => row.Debt.Id).ToArray().ShouldBe(new[] { s.Debt.Id }, "exhausted due");
        var events = new MockEventBus();
        var sweep = C2531Seed.Sweep(db, new FakeTimeProvider(due), events, git);
        var gate = new Gate();
        using var limit = Deadline();
        var ct = limit.Token;
        git.BeforeCommand = async (path, _) =>
        {
            path.ShouldBe(git.Source, "desktop HEAD");
            await gate.PauseAsync(C2531Subject.Pid(db), ct);
            return null;
        };
        var run = sweep.SweepAsync(ct);
        Task<HttpResponseMessage>? request = null;
        try
        {
            (await Task.WhenAny(run, gate.Entered.Task).WaitAsync(ct) == run).ShouldBeFalse("HEAD barrier");
            request = Waiter(s, ct);
            await BlockedAsync(s, await gate.Entered.Task, request, ct);
        }
        finally
        {
            gate.Release.TrySetResult();
            git.BeforeCommand = null;
            await run;
            if (request != null) await request;
        }
        using var response = await request!;
        await ErrorAsync(response, HttpStatusCode.Conflict, "sync_debt_changed", "sweep wins");
        (await run).ShouldBe(0, "no Pending claim");
        var expected = before.Debt!;
        expected.State = AgentTaskSyncDebtState.Ready;
        expected.ConfirmedSha = git.SourceHead;
        expected.SourceReadyAt = expected.UpdatedAt = due;
        expected.NextAttemptAt = null;
        expected.Revision++;
        expected.ReasonCode = RemoteSettlementSyncReasons.SettlementSyncReady;
        await UnchangedAsync(s, before, "only Ready");
        var published = events.PublishedEvents.Single();
        // CARD-2940: to every client; no client joins a "dashboard" group, so the event reached nobody.
        published.Group.ShouldBeNull("sweep sent to every client");
        published.EventName.ShouldBe("AgentTaskChanged", "sweep notification");
        JsonSerializer.SerializeToElement(published.Payload).GetProperty("taskId").GetGuid().ShouldBe(s.Task.Id, "sweep owner");
    }

    private async Task ReopenedAsync()
    {
        using var s = await SeedAsync();
        var before = await ImageAsync(s);
        using var limit = Deadline();
        var ct = limit.Token;
        await using var db = factory.Db();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        (await new EfRowLocks(db).LockAsync<AgentTask>(s.Task.Id, ct)).ShouldBeTrue("task owner");
        (await db.AgentTasks.Where(t => t.Id == s.Task.Id)
            .ExecuteUpdateAsync(u => u.SetProperty(t => t.Status, AgentTaskStatus.Working), ct)).ShouldBe(1, "reopen");
        var request = Waiter(s, ct);
        try
        {
            await BlockedAsync(s, C2531Subject.Pid(db), request, ct);
            await tx.CommitAsync(ct);
        }
        finally
        {
            await tx.DisposeAsync();
            await request;
        }
        using var response = await request;
        await ErrorAsync(response, HttpStatusCode.Conflict, "sync_debt_changed", "reopened");
        var after = await ImageAsync(s);
        Json(after.Debt).ShouldBe(Json(before.Debt), "unchanged debt");
        Json(after.Events).ShouldBe(Json(before.Events), "no audit");
        s.Observations.ShouldBeEmpty("no publish");
        (await db.AgentTasks.Where(t => t.Id == s.Task.Id).Select(t => t.Status).SingleAsync(ct))
            .ShouldBe(AgentTaskStatus.Working, "writer committed");
    }

    private Task<HttpResponseMessage> Waiter(C2531Subject s, CancellationToken ct)
    {
        s.Waiter = new(TaskCreationOptions.RunContinuationsAsynchronously);
        return PostAsync(s, ct, "B");
    }

    private async Task BlockedAsync(C2531Subject s, int holder, Task<HttpResponseMessage> request, CancellationToken ct)
    {
        using var span = TestTiming.BeginPhase(TestPhaseKind.DbSnapshot, "wait");
        var entered = s.Waiter!.Task;
        await Task.WhenAny(entered, request).WaitAsync(ct);
        entered.IsCompleted.ShouldBeTrue("access before completion");
        var (access, waiter) = await entered;
        access.ShouldBe("lock", "first-access");
        await using var observer = factory.Db();
        while (!request.IsCompleted)
        {
            var blocked = await observer.Database.SqlQuery<bool>(
                $"SELECT {holder} = ANY(pg_blocking_pids({waiter})) AS \"Value\"").SingleAsync(ct);
            if (blocked) return;
        }
        throw new InvalidOperationException("The waiting POST finished without the expected PostgreSQL blocker.");
    }

    [Test]
    public async Task AuditFailure()
    {
        using var s = await SeedAsync();
        var before = await ImageAsync(s);
        s.FailAudit = true;
        using var response = await PostAsync(s, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.InternalServerError, "audit cut");
        s.TerminalRows.Single().ShouldBe(1, "conditional update");
        s.AuditFailures.ShouldBe(1, "audit fault");
        var after = await ImageAsync(s);
        after.Debt!.State.ShouldBe(AgentTaskSyncDebtState.Held, "rollback");
        Json(after).ShouldBe(Json(before), "original image");
        s.Observations.ShouldBeEmpty("failed transaction silent");
        await ViewsAsync(s, true);
        using var retry = await PostAsync(s, Ct);
        retry.StatusCode.ShouldBe(HttpStatusCode.OK, "retry");
        var committed = await ImageAsync(s);
        await ReceiptAsync(retry, Audit(before, committed, s, "preserved"), s, Ct);
        committed.Debt!.State.ToString().ShouldBe("Abandoned", "retry persisted");
    }

    private static CancellationTokenSource Deadline()
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        source.CancelAfter(TimeSpan.FromSeconds(15));
        return source;
    }

    private sealed class Gate
    {
        public TaskCompletionSource<int> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task PauseAsync(int pid, CancellationToken ct)
        {
            Entered.TrySetResult(pid);
            return Release.Task.WaitAsync(ct);
        }
    }

    private static object Body(C2531Subject s, string reason = "preserved", int? attempt = null, string? source = null) =>
        new { expectedAttempt = attempt ?? s.Debt.Attempt, expectedSourceSha = source ?? s.Debt.SourceSha, reason };

    private async Task<HttpResponseMessage> PostAsync(C2531Subject s, CancellationToken ct, string reason = "preserved",
        object? body = null, Guid? taskId = null, Guid? debtId = null, string auth = "operator")
    {
        using var span = TestTiming.BeginPhase(TestPhaseKind.NetworkLoopback, "run");
        using var client = factory.CreateClient();
        if (auth is "task-only" or "task-plus-wrong")
            client.DefaultRequestHeaders.Add(AgentTaskEndpoints.TokenHeader, factory.TaskCredential);
        if (auth is not ("missing" or "task-only"))
            client.DefaultRequestHeaders.Add(OperatorTokenFile.Header, auth == "operator" ? factory.Credential : factory.Wrong);
        return await client.PostAsJsonAsync(
            $"/api/agent-tasks/{taskId ?? s.Task.Id}/sync-debts/{debtId ?? s.Debt.Id}/abandon",
            body ?? Body(s, reason), ct);
    }

    private async Task ErrorAsync(HttpResponseMessage response, HttpStatusCode status, string code, string label, string? field = null)
    {
        response.StatusCode.ShouldBe(status, label);
        var text = await response.Content.ReadAsStringAsync(Ct);
        factory.Log.Sensitive(text).ShouldBeFalse(label);
        var problem = JsonSerializer.Deserialize<JsonElement>(text);
        problem.GetProperty("code").GetString().ShouldBe(code, label + " code");
        if (field != null)
            problem.GetProperty("errors").GetProperty(field).GetArrayLength().ShouldBeGreaterThan(0, label + " field");
    }

    private async Task<C2531Subject> SeedAsync(Action<AgentTask, AgentTaskSyncDebt>? configure = null,
        bool evidence = false, bool sibling = false, bool orphan = false, string? path = null)
    {
        await using var db = factory.Db();
        using var span = TestTiming.BeginPhase(TestPhaseKind.FixtureSetup, "seed");
        var (task, debt) = C2531Seed.Pair(Cutoff, path ?? Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
        task.RootTaskId = Guid.NewGuid();
        debt.Attempts = 3;
        debt.State = AgentTaskSyncDebtState.Held;
        debt.ReasonCode = RemoteSettlementSyncReasons.Dirty;
        debt.NextAttemptAt = Cutoff.AddDays(2);
        configure?.Invoke(task, debt);
        db.Add(debt);
        if (!orphan)
        {
            db.Add(task);
            db.Add(new AgentTaskEvent
            {
                Id = debt.SettlementEventId, AgentTaskId = task.Id, Type = AgentTaskEventType.Completed,
                Detail = "settled", At = debt.CreatedAt,
            });
        }
        AgentTaskSyncDebt? other = null;
        if (sibling)
        {
            other = JsonSerializer.Deserialize<AgentTaskSyncDebt>(Json(debt))!;
            other.Id = Guid.NewGuid();
            other.Attempt = 1;
            other.SourceSha = new string('d', 40);
            other.SettlementEventId = Guid.NewGuid();
            db.Add(other);
            db.Add(new AgentTaskEvent
            {
                Id = other.SettlementEventId, AgentTaskId = task.Id, Type = AgentTaskEventType.Completed,
                Detail = "previous", At = debt.CreatedAt.AddHours(-1),
            });
        }
        if (evidence)
        {
            db.Add(new StageOutcome
            {
                Id = Guid.NewGuid(), Stage = OrchestrationStage.Review, Outcome = StageOutcomeKind.Clean,
                Source = StageOutcomeSource.Delegate, SubjectTaskId = task.Id, StageTaskId = task.Id,
                Detail = "bound", ReviewedSourceSha = debt.SourceSha, RecordedAt = Cutoff,
            });
            db.Add(new AgentTaskLandNotification
            {
                Id = Guid.NewGuid(), TaskId = task.Id, SourceEventId = debt.SettlementEventId,
                Kind = LandNotificationKind.TaskCompletion, ReplyTo = AgentTaskReplyTo.Session,
                Body = "completion", ContentDigest = "digest", CreatedAt = Cutoff, NextAttemptAt = Cutoff,
                State = LandNotificationState.Confirmed,
            });
        }
        await db.SaveChangesAsync(Ct);
        return new C2531Subject(factory, task, debt, other);
    }

    private sealed record Image(AgentTaskSyncDebt? Debt, AgentTaskSyncDebt? Sibling, AgentTaskEvent[] Events, string History);

    private async Task<Image> ImageAsync(C2531Subject s)
    {
        using var span = TestTiming.BeginPhase(TestPhaseKind.DbSnapshot, "span");
        await using var db = factory.Db();
        return await ReadImageAsync(db, s);
    }

    private async Task<Image> ReadImageAsync(AppDbContext db, C2531Subject s)
    {
        var id = s.Task.Id;
        var debts = await db.AgentTaskSyncDebts.Where(d => d.TaskId == id).ToListAsync(Ct);
        var events = await db.AgentTaskEvents.Where(e => e.AgentTaskId == id).OrderBy(e => e.Id).ToArrayAsync(Ct);
        events.Any(e => factory.Log.Sensitive(e.Detail)).ShouldBeFalse("credential in event");
        var task = await db.AgentTasks.SingleOrDefaultAsync(t => t.Id == id, Ct);
        var outcomes = await db.StageOutcomes.Where(o => o.SubjectTaskId == id).OrderBy(o => o.Id).ToArrayAsync(Ct);
        var notes = await db.AgentTaskLandNotifications.Where(n => n.TaskId == id).OrderBy(n => n.Id).ToArrayAsync(Ct);
        return new(debts.Single(d => d.Id == s.Debt.Id), debts.SingleOrDefault(d => d.Id != s.Debt.Id),
            events, Json(new { task, outcomes, notes }));
    }

    private async Task UnchangedAsync(C2531Subject s, Image before, string label, int publishes = 0)
    {
        Json(await ImageAsync(s)).ShouldBe(Json(before), label + " image");
        s.Observations.Count.ShouldBe(publishes, label + " publications");
    }

    private sealed class Dashboard(WebSocket socket, AgentTask task, CancellationToken ct)
    {
        private readonly Queue<JsonElement> _frames = [];
        private int _matches;

        public async Task ListenAsync()
        {
            await SendAsync(new { protocol = "json", version = 1 });
            (await ReadAsync()).EnumerateObject().ShouldBeEmpty("handshake");
            await JoinAsync("listen");
        }

        public async Task<int> DrainAsync()
        {
            await JoinAsync("barrier");
            return _matches;
        }

        private async Task JoinAsync(string invocationId)
        {
            using var span = TestTiming.BeginPhase(TestPhaseKind.NetworkLoopback, "wait");
            await SendAsync(new { type = 1, invocationId, target = "JoinGroup", arguments = new[] { "dashboard" } });
            while (true)
            {
                var frame = await ReadAsync();
                if (frame.TryGetProperty("invocationId", out var id) && id.GetString() == invocationId)
                {
                    frame.GetProperty("type").GetInt32().ShouldBe(3, "completion");
                    frame.TryGetProperty("error", out _).ShouldBeFalse("join");
                    return;
                }
                if (!frame.TryGetProperty("target", out var target) || target.GetString() != "AgentTaskChanged") continue;
                var payload = frame.GetProperty("arguments")[0];
                if (payload.GetProperty("taskId").GetGuid() == task.Id && payload.GetProperty("rootId").GetGuid() == task.RootTaskId)
                    _matches++;
            }
        }

        private async Task SendAsync(object message) =>
            await socket.SendAsync(Encoding.UTF8.GetBytes(Json(message) + "\u001e").AsMemory(), WebSocketMessageType.Text, true, ct);

        private async Task<JsonElement> ReadAsync()
        {
            if (_frames.Count != 0) return _frames.Dequeue();
            using var data = new MemoryStream();
            var buffer = new byte[4096];
            while (true)
            {
                var received = await socket.ReceiveAsync(buffer.AsMemory(), ct);
                received.MessageType.ShouldBe(WebSocketMessageType.Text, "hub frame");
                data.Write(buffer, 0, received.Count);
                if (received.EndOfMessage) break;
            }
            foreach (var record in Encoding.UTF8.GetString(data.ToArray()).Split('\u001e', StringSplitOptions.RemoveEmptyEntries))
                _frames.Enqueue(JsonSerializer.Deserialize<JsonElement>(record));
            return _frames.Dequeue();
        }
    }
}

internal sealed class C2531Subject : IDisposable
{
    private readonly C2531Factory _factory;
    public AgentTask Task { get; }
    public AgentTaskSyncDebt Debt { get; }
    public AgentTaskSyncDebt? Sibling { get; }
    public ConcurrentQueue<string> Accesses { get; } = new();
    public ConcurrentQueue<int> TerminalRows { get; } = new();
    public ConcurrentQueue<(string State, int Audits)> Observations { get; } = new();
    public TaskCompletionSource<(string Access, int Pid)>? Waiter;
    public Func<int, CancellationToken, Task>? AfterUpdate;
    public DateTime? Restamp;
    public int Restamped;
    public bool FailPublish;
    public int PublishFailures;
    public bool FailAudit;
    public int AuditFailures;

    public C2531Subject(C2531Factory factory, AgentTask task, AgentTaskSyncDebt debt, AgentTaskSyncDebt? sibling)
    {
        _factory = factory;
        Task = task;
        Debt = debt;
        Sibling = sibling;
        factory.Subjects[task.Id] = factory.Subjects[debt.Id] = this;
    }

    public static int Pid(AppDbContext db) => ((NpgsqlConnection)db.Database.GetDbConnection()).ProcessID;

    public void Dispose()
    {
        _factory.Subjects.TryRemove(Task.Id, out _);
        _factory.Subjects.TryRemove(Debt.Id, out _);
    }
}

public sealed class C2531Factory : AntiphonWebAppFactory
{
    // Every case seeds first. Serialize first use of WebApplicationFactory so the
    // dashboard socket and all concurrent HTTP requests share one hub lifetime.
    private readonly Lazy<DbContextOptions<AppDbContext>> _options;

    public C2531Factory() => _options = new(() =>
    {
        _ = Services;
        return TestDbFixture.CreateDbContextOptions(ConnectionString);
    });

    internal ConcurrentDictionary<Guid, C2531Subject> Subjects { get; } = new();
    internal string Credential { get; private set; } = "";
    internal string TaskCredential { get; } = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
    internal string Wrong { get; } = Guid.NewGuid().ToString("N");
    internal Capture Log { get; private set; } = null!;

    internal AppDbContext Db()
    {
        var db = new AppDbContext(_options.Value);
        db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;
        return db;
    }

    protected override void ApplyTestOverrides(IServiceCollection services)
    {
        foreach (var descriptor in services.Where(d => d.ServiceType == typeof(IHostedService)
                     && (d.ImplementationType == typeof(AgentTaskDispatcherHostedService)
                         || d.ImplementationType == typeof(AgentTaskLandNotificationHostedService))).ToList())
            services.Remove(descriptor);
        Credential = OperatorTokenFile.ReadOrCreate(OperatorTokenPath);
        Credential.Any(char.IsLetter).ShouldBeTrue("fixture credential has case");
        Log = new Capture(this);
        services.AddSingleton<ILogEventSink>(Log);
        services.ConfigureDbContext<AppDbContext>(o => o.AddInterceptors(new AuditCut(this)));
        services.AddScoped<IRowLocks>(sp => new Locks(this, sp.GetRequiredService<AppDbContext>()));
        services.AddScoped<ISettlementSyncRecoveryStore>(sp => new Store(this, sp.GetRequiredService<AppDbContext>()));
        services.AddSingleton<EventBus>();
        services.AddSingleton<IEventBus>(sp => new Bus(this, sp.GetRequiredService<EventBus>()));
    }

    internal sealed class Capture(C2531Factory factory) : ILogEventSink
    {
        public readonly string Marker = Guid.NewGuid().ToString("N");
        public volatile bool Control;
        public volatile bool Leaked;
        public int BodyHits;

        public bool Sensitive(string text) => text.Contains(factory.Credential, StringComparison.OrdinalIgnoreCase)
            || text.Contains(factory.TaskCredential, StringComparison.OrdinalIgnoreCase)
            || text.Contains(factory.Wrong, StringComparison.OrdinalIgnoreCase);

        public void Emit(LogEvent entry)
        {
            var text = entry.RenderMessage() + string.Join(" ", entry.Properties.Values);
            if (text.Contains("C2531 log control", StringComparison.Ordinal)) Control = true;
            if (text.Contains(Marker, StringComparison.Ordinal)) Interlocked.Increment(ref BodyHits);
            if (Sensitive(text)) Leaked = true;
        }
    }

    private sealed class AuditCut(C2531Factory factory) : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            foreach (var entry in eventData.Context!.ChangeTracker.Entries<AgentTaskEvent>())
            {
                if (entry.State != EntityState.Added || entry.Entity.Type != AgentTaskEventType.Warning
                    || !factory.Subjects.TryGetValue(entry.Entity.AgentTaskId, out var s) || !s.FailAudit) continue;
                s.FailAudit = false;
                if (s.TerminalRows.TryPeek(out var rows) && rows == 1) s.AuditFailures++;
                throw new InvalidOperationException("synthetic audit failure");
            }
            return ValueTask.FromResult(result);
        }
    }

    private sealed class Bus(C2531Factory factory, EventBus inner) : IEventBus
    {
        // CARD-2940: the sweep tells every client, so only a broadcast is observed; a "dashboard"
        // group send reaches no real client and leaves Observations empty.
        public async Task PublishToAllAsync(string eventName, object payload, CancellationToken ct = default)
        {
            await ObserveAsync(eventName, payload, ct);
            await inner.PublishToAllAsync(eventName, payload, ct);
        }

        public Task PublishToGroupAsync(string group, string eventName, object payload, CancellationToken ct = default) =>
            inner.PublishToGroupAsync(group, eventName, payload, ct);

        private async Task ObserveAsync(string eventName, object payload, CancellationToken ct)
        {
            if (eventName == "AgentTaskChanged" && JsonSerializer.SerializeToElement(payload).TryGetProperty("taskId", out var key)
                && factory.Subjects.TryGetValue(key.GetGuid(), out var s))
            {
                await using var reader = factory.Db();
                var seen = await reader.AgentTaskSyncDebts.Where(d => d.Id == s.Debt.Id)
                    .Select(d => new { d.State, Audits = reader.AgentTaskEvents.Count(e => e.AgentTaskId == d.TaskId
                        && e.Type == AgentTaskEventType.Warning) }).SingleAsync(ct);
                s.Observations.Enqueue((seen.State.ToString(), seen.Audits));
                if (s.FailPublish)
                {
                    s.FailPublish = false;
                    s.PublishFailures++;
                    throw new InvalidOperationException("synthetic missed publish");
                }
            }
        }
    }

    private void Access(Guid id, AppDbContext db, string kind)
    {
        if (!Subjects.TryGetValue(id, out var s)) return;
        s.Accesses.Enqueue(kind);
        s.Waiter?.TrySetResult((kind, C2531Subject.Pid(db)));
    }

    private sealed class Locks(C2531Factory factory, AppDbContext db) : IRowLocks
    {
        public Task<bool> LockAsync<TEntity>(object key, CancellationToken ct) where TEntity : class
        {
            if (typeof(TEntity) == typeof(AgentTask) && key is Guid id) factory.Access(id, db, "lock");
            return new EfRowLocks(db).LockAsync<TEntity>(key, ct);
        }
    }

    private sealed class Store(C2531Factory factory, AppDbContext db) : ISettlementSyncRecoveryStore
    {
        private readonly SettlementSyncRecoveryStore _inner = new(db);
        public bool HasPendingChanges => _inner.HasPendingChanges;
        public Task<List<DueSettlementSyncDebt>> ListDueAsync(DateTime now, CancellationToken ct) => _inner.ListDueAsync(now, ct);
        public Task<AgentTaskSyncDebt?> FindDebtAsync(Guid id, CancellationToken ct)
        {
            factory.Access(id, db, "read");
            return _inner.FindDebtAsync(id, ct);
        }
        public Task<AgentTaskSyncDebt> GetDebtAsync(Guid id, CancellationToken ct)
        {
            factory.Access(id, db, "read");
            return _inner.GetDebtAsync(id, ct);
        }
        public Task<AgentTask?> FindTaskAsync(Guid taskId, CancellationToken ct)
        {
            factory.Access(taskId, db, "read");
            return _inner.FindTaskAsync(taskId, ct);
        }
        public Task<bool> HasRetirementAsync(Guid taskId, int attempt, CancellationToken ct) =>
            _inner.HasRetirementAsync(taskId, attempt, ct);
        public Task<int> PaceClaimAsync(AgentTaskSyncDebt debt, DateTime next, DateTime due, CancellationToken ct) =>
            _inner.PaceClaimAsync(debt, next, due, ct);
        public Task<int> BeginAttemptAsync(AgentTaskSyncDebt debt, DateTime next, DateTime now, CancellationToken ct) =>
            _inner.BeginAttemptAsync(debt, next, now, ct);
        public Task<int> SaveResultAsync(AgentTaskSyncDebt debt, AgentTaskSyncDebtState state, string reason,
            DateTime? next, DateTime? readyAt, string? confirmed, DateTime now, CancellationToken ct) =>
            _inner.SaveResultAsync(debt, state, reason, next, readyAt, confirmed, now, ct);
        public Task<int> RescheduleHeldAsync(Guid id, long revision, DateTime recheck, DateTime due, CancellationToken ct) =>
            _inner.RescheduleHeldAsync(id, revision, recheck, due, ct);
        public Task<int> MarkExhaustedReadyAsync(Guid id, long revision, string sourceSha, DateTime due, CancellationToken ct) =>
            _inner.MarkExhaustedReadyAsync(id, revision, sourceSha, due, ct);

        public async Task<int> MarkTerminalAsync(AgentTaskSyncDebt debt, AgentTaskSyncDebtState state, string reason,
            DateTime? next, DateTime now, CancellationToken ct)
        {
            factory.Subjects.TryGetValue(debt.TaskId, out var s);
            if (s?.Restamp is DateTime recheck)
            {
                await using var other = factory.Db();
                s.Restamped = await new SettlementSyncRecoveryStore(other)
                    .RescheduleHeldAsync(debt.Id, debt.Revision, recheck, recheck.AddHours(-1), ct);
            }
            var rows = await _inner.MarkTerminalAsync(debt, state, reason, next, now, ct);
            s?.TerminalRows.Enqueue(rows);
            if (rows == 1 && s?.AfterUpdate is { } pause) await pause(C2531Subject.Pid(db), ct);
            return rows;
        }
    }
}
