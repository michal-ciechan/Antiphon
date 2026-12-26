using System.Data.Common;
using Antiphon.Messaging.Client.Testing;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
public sealed class C1081BlockedProjectionTests
{
    private static readonly DateTime At = new(2026, 12, 14, 12, 0, 0, DateTimeKind.Utc);
    private const string Done = "Delegate reported 1,234 characters (final message; 5 678 characters of mid-turn narration not included) (verdict: done).";
    private const string Lease = "runner_sync_lease_busy";
    private const string Dirty = "runner_sync_dirty";
    private const string Warning = "Runner sync unavailable: runner_sync_progress_unverified. Inspect the checkout.";
    private const string Tip = "abcdef1234567890abcdef1234567890abcdef12";
    private const string Base = "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee";
    private const string Unknown = "pushed SHA unknown";
    private const string Ask = "Which release should I use?";

    private static AgentTask Seed(AppDbContext db, string title, bool live = false)
    {
        var id = Guid.NewGuid();
        var task = new AgentTask
        {
            Id = id, RootTaskId = id, Title = title, Goal = "review change", Role = AgentTaskRole.Code,
            Status = AgentTaskStatus.Blocked, CreatedAt = At.AddHours(-3), DispatchedAt = At.AddHours(-2),
            WorkingDirectory = Path.GetTempPath(), RunnerId = "test-runner", Attempt = 2, CostUsd = 3.25m,
            WorktreeBranch = $"feat/card-task-{id:N}"[..23], StandingAuthority = "Use my authority",
            ReportEvidence = AgentTaskReportEvidence.Marked,
            Result = "Retained body\n\n" + DelegationReportFormatter.ReportToken(id, "done"),
        };
        if (live)
        {
            var session = new AgentSession { Id = Guid.NewGuid(), Status = SessionStatus.Running,
                Cwd = task.WorkingDirectory, StartedAt = task.DispatchedAt.Value, LastSeenAt = At };
            db.AgentSessions.Add(session);
            task.AgentSessionId = session.Id;
        }
        db.AgentTasks.Add(task);
        return task;
    }

    private static AgentTaskEvent Event(AppDbContext db, AgentTask task, string detail = Done,
        AgentTaskEventType type = AgentTaskEventType.Blocked, DateTime? at = null, Guid? id = null)
    {
        var ev = new AgentTaskEvent { Id = id ?? Guid.NewGuid(), AgentTaskId = task.Id,
            Type = type, At = at ?? At, Detail = detail };
        db.AgentTaskEvents.Add(ev);
        return ev;
    }

    private static CompletionProgressEvidence Evidence(AgentTask task, AgentTaskEvent ev, string reason = Dirty)
    {
        var fullRef = "refs/heads/" + task.WorktreeBranch;
        task.ProgressBaselineJson = TaskProgressJson.SerializeBaseline(new(1, At, At,
            new("repo", "common", task.Id, null, fullRef, Base, new(ProgressRemoteState.Present, Base)), null));
        return new(1, CompletionProgressAssessment.Indeterminate, reason, new string('a', 40),
            RemoteSync: new(task.Attempt, reason == Lease ? RemoteSettlementSyncState.Unavailable : RemoteSettlementSyncState.Refused,
                fullRef, Tip, new string('b', 40), reason, new string('c', 40)))
        {
            ReportSettlement = new(task.Attempt, ev.Id, null, null, task.ReportEvidence),
        };
    }

    private static SeatObservation Occupant(AgentTask task) =>
        new(task.RunnerId!, task.AgentSessionId!.Value, "Running", 42, At, true, false, false, "Running",
            task.Id, task.Status, task.Attempt, task.Role, null, null, null, SeatClass.IdleBlocked, At.AddHours(-1), "unknown");

    private static SeatOccupancyState Sample(DateTime now, SeatObservation seat, string inventory = "listed",
        SeatObservation? other = null)
    {
        var state = new SeatOccupancyState();
        var host = new HostOccupancyObservation("test-runner", "runner", inventory, null, 1, 0, 1, 0, 0, 1, 0, 0,
            null, null, At, other is null ? [seat] : [seat, other]);
        state.Publish(new(now, [host]));
        return state;
    }

    internal static AttentionService Attention(AppDbContext db, TimeProvider clock, DelegationSettings? settings = null,
        SeatOccupancyState? seats = null, bool enabled = true) =>
        new(new AttentionStore(db), new AttentionServiceFixture.FakeRunnerClient(), Options.Create(new SupervisionSettings()),
            Options.Create(settings ?? new()), clock, NullLogger<AttentionService>.Instance, seats: seats,
            attention: Options.Create(new AttentionSettings { SeatWatchEnabled = enabled }));

    private static async Task<AttentionDto> Feed(IsolatedTestSchema schema, DateTime now,
        SeatOccupancyState? seats = null, bool enabled = true, DelegationSettings? settings = null, AlertSeverity? floor = null)
    {
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        return await Attention(db, new FakeTimeProvider(now), settings, seats, enabled).GetAsync(default, false, floor);
    }

    internal static async Task<AgentTaskDetailDto> Detail(string connection, Guid id, TimeProvider clock)
    {
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(connection));
        var service = new AgentTaskService(new AgentTaskStore(db),
            new DelegationWorkspaceResolver(NullLogger<DelegationWorkspaceResolver>.Instance),
            Options.Create(new DelegationSettings()), new MockEventBus(), new RecordingSessionStopper(),
            clock, NullLogger<AgentTaskService>.Instance);
        return await service.GetAsync(id, default);
    }

    private static IEnumerable<AttentionItemDto> Rows(AttentionDto feed, AgentTask task, string kind) =>
        feed.Items.Where(i => i.TaskId == task.Id && i.Kind.ToString() == kind);

    private static AttentionItemDto Primary(AttentionDto feed, AgentTask task) =>
        feed.Items.Where(i => i.TaskId == task.Id && i.Kind.ToString() is
            "BlockedQuestion" or "BlockedRunnerSync" or "BlockedReportCompleted").ShouldHaveSingleItem(task.Title);

    private static async Task DeniesContinue(IsolatedTestSchema schema, AgentTask task)
    {
        var clock = new FakeTimeProvider(At.AddMinutes(2));
        var before = await Detail(schema.ConnectionString, task.Id, clock);
        await using var services = OverdueSweepHarness.Create(clock: clock, connectionString: schema.ConnectionString).Provider;
        string? code = null;
        try { await services.GetRequiredService<AgentTaskReplyService>().ContinueWithAuthorityAsync(task.Id, AnswerOrigin.Web, default); }
        catch (ConflictException e) { code = e.Code; }
        code.ShouldBe("not_a_question", "authorized Continue " + task.Title);
        var after = await Detail(schema.ConnectionString, task.Id, clock);
        after.Events.ShouldBe(before.Events);
        after.Blocked!.Round.ShouldBe(before.Blocked!.Round);
        after.Result.ShouldBe(task.Result);
        after.SyncDebt.ShouldBe(before.SyncDebt);
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var current = await db.AgentTasks.SingleAsync(t => t.Id == task.Id);
        current.Status.ShouldBe(AgentTaskStatus.Blocked);
        current.ConcurrencyToken.ShouldBe(task.ConcurrencyToken);
        (await db.SessionQueuedMessages.CountAsync()).ShouldBe(0);
    }

    [Test]
    public async Task SyncReport()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var old = Seed(db, "Historical", true);
        var first = Event(db, old, "Delegate reported 34 characters (verdict: done).");
        old.CompletionProgressEvidenceJson = TaskProgressJson.SerializeEvidence(Evidence(old, first, Lease) with { ReportSettlement = null });
        var dirty = Seed(db, "Dirty " + new string('x', 180), true);
        var last = Event(db, dirty);
        dirty.CompletionProgressEvidenceJson = TaskProgressJson.SerializeEvidence(Evidence(dirty, last));
        var question = Seed(db, "Question", true);
        Event(db, question, "Delegate asked: " + Ask, at: At.AddHours(-1));
        await db.SaveChangesAsync();

        var now = At.AddMinutes(2);
        var seat = Occupant(dirty);
        var sample = Sample(At, seat);
        var feed = await Feed(schema, now, sample);
        Primary(feed, old).Kind.ToString().ShouldBe("BlockedRunnerSync", "historical lease");
        Rows(feed, dirty, "BlockedQuestion").Count().ShouldBe(0, "dirty task question candidates");
        foreach (var (task, ev, reason) in new[] { (old, first, Lease), (dirty, last, Dirty) })
        {
            var row = Primary(feed, task);
            row.Kind.ToString().ShouldBe("BlockedRunnerSync");
            row.Severity.ShouldBe(task == old ? AlertSeverity.Info : AlertSeverity.Warning);
            row.ConditionKey.ShouldBe($"blocked-sync:{task.Id:N}:{ev.Id:N}");
            row.SessionId.ShouldBe(task.AgentSessionId);
            row.Title.ShouldBe(task.Title);
            row.SubtreeCostUsd.ShouldBe(3.25m);
            row.Actions.ShouldBe([AttentionAction.OpenDrawer]);
            row.SinceUtc.ShouldBe(At);
            row.Headline.ShouldContain(task.Title[..5]);
            row.Headline.ShouldContain("report completed", Case.Insensitive);
            row.Headline.ShouldContain(reason);
            row.Headline.ShouldContain(Tip);
            row.Headline.ShouldContain(task == old ? "seat unknown" : $"test-runner/{seat.SessionId:D}");
            row.Evidence.ShouldContain(reason);
            row.Evidence.ShouldContain(At.ToString("O"));
            var detail = await Detail(schema.ConnectionString, task.Id, new FakeTimeProvider(now));
            detail.Blocked!.Kind.ToString().ShouldBe("RunnerSync");
            detail.Blocked.Question.ShouldContain(reason);
            detail.Blocked.Reason.ShouldBeNull();
            detail.Blocked.CanContinue.ShouldBeFalse();
            detail.Blocked.CanAnswer.ShouldBeFalse();
            await DeniesContinue(schema, task);
        }
        Rows(feed, dirty, "SeatIdle").ShouldHaveSingleItem();
        var exited = seat with { Occupies = false, RunnerStatus = "Exited", Class = SeatClass.Exited };
        foreach (var (label, snapshot) in new (string, SeatOccupancyState?)[]
        {
            ("wrong attempt", Sample(now, seat with { Attempt = 1 })),
            ("wrong runner", Sample(now, seat with { RunnerId = "other" })),
            ("wrong session", Sample(now, seat with { SessionId = Guid.NewGuid() })),
            ("wrong task", Sample(now, seat with { TaskId = Guid.NewGuid() })),
            ("wrong class", Sample(now, seat with { Class = SeatClass.Active })),
            ("unavailable", Sample(now, seat, "unavailable")), ("absent", null), ("disabled", sample),
            ("future", Sample(now.AddTicks(1), seat)), ("stale", Sample(At.AddSeconds(1), seat)),
            ("pre-block", Sample(At.AddSeconds(-1), seat)), ("conflicting", Sample(now, seat, other: exited)),
            ("exited", Sample(now, exited)),
        })
        {
            var observed = label switch { "pre-block" => At, "stale" => now.AddSeconds(1).AddTicks(1), _ => now };
            var row = Primary(await Feed(schema, observed, snapshot, label != "disabled"), dirty);
            row.Severity.ShouldBe(AlertSeverity.Info, label);
            row.Headline.ShouldContain(label == "exited" ? "seat not occupied" : "seat unknown", customMessage: label);
        }
        db.ChatChannels.Add(new ChatChannel { Id = Guid.NewGuid(), Provider = "telegram", ExternalId = "-test",
            Kind = ChatChannelKind.Direct, Title = "Test", Enabled = true, DigestEnabled = true, CreatedAt = At, UpdatedAt = At });
        await db.SaveChangesAsync();
        var clock = new FakeTimeProvider(now);
        var messaging = new FakeAntiphonMessagingClient();
        var notifier = new BlockedTaskNotifier(new BlockedTaskNotifierStore(db), new EfUnitOfWork(db),
            Attention(db, clock, seats: sample), new ChatChannelService(new ChatChannelStore(db), clock, messaging),
            Options.Create(new DigestSettings { WakeOnBlocked = true }), clock, NullLogger<BlockedTaskNotifier>.Instance);
        await notifier.SweepAsync(default);
        await notifier.SweepAsync(default);
        messaging.SentReplies.ShouldHaveSingleItem().Text!.ShouldContain($"task {question.Id:N}"[..13]);
        (await db.AgentTaskEvents.SingleAsync(e => e.Type == AgentTaskEventType.HumanNotified)).AgentTaskId.ShouldBe(question.Id);
        await ContinueRace(schema, clock, question);
    }

    // The reader has the question's snapshot. Commit the other answer and next block
    // before Continue acquires the recipient gate and reloads the task.
    private sealed class AfterTimelineRead(Func<Task> replace) : DbCommandInterceptor
    {
        public bool Fired { get; private set; }
        public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command,
            CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (!Fired && command.CommandText.Contains("AgentTaskEvents", StringComparison.Ordinal))
            {
                Fired = true;
                await replace();
            }
            return result;
        }
    }

    private static async Task ContinueRace(IsolatedTestSchema schema, FakeTimeProvider clock, AgentTask question)
    {
        var id = question.Id;
        var before = await Detail(schema.ConnectionString, id, clock);
        before.Blocked!.CanContinue.ShouldBeTrue();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        await using var writer = OverdueSweepHarness.Create(clock: clock, connectionString: schema.ConnectionString).Provider;
        var cut = new AfterTimelineRead(async () =>
        {
            await writer.GetRequiredService<AgentTaskReplyService>().AnswerAsync(id, "Use stable", AnswerOrigin.Web, 1, default);
            var next = await db.AgentTasks.SingleAsync(t => t.Id == id);
            next.Status.ShouldBe(AgentTaskStatus.Working);
            next.Status = AgentTaskStatus.Blocked;
            next.ConcurrencyToken = Guid.NewGuid();
            next.Result = "Finished the release";
            Event(db, next, Done, at: clock.GetUtcNow().UtcDateTime.AddSeconds(1));
            await db.SaveChangesAsync();
        });
        await using var caller = OverdueSweepHarness.Create(clock: clock, connectionString: schema.ConnectionString, counter: cut).Provider;
        string? refusal = null;
        try { await caller.GetRequiredService<AgentTaskReplyService>().ContinueWithAuthorityAsync(id, AnswerOrigin.Web, default); }
        catch (ConflictException ex) { refusal = ex.Code; }
        cut.Fired.ShouldBeTrue();
        refusal.ShouldBe("answer_revision_changed", "authority cannot answer the replacement block");
        var after = await Detail(schema.ConnectionString, id, clock);
        after.Blocked!.Kind.ShouldBe(BlockedKind.ReportCompleted);
        after.Blocked.Round.ShouldBe(2);
        after.Events.Count(e => e.Type == AgentTaskEventType.Replied).ShouldBe(1);
        (await db.SessionQueuedMessages.SingleAsync()).Body.ShouldContain("Use stable");
    }

    [Test]
    public async Task ReportEvidence()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var cases = new List<(AgentTask Task, string Kind, string? Reason, string Origin, bool Answer)>();
        AgentTask CaseOf(string label, string kind = "ReportCompleted", string? reason = null, string origin = Unknown,
            bool answer = false, string detail = Done, Func<CompletionProgressEvidence, CompletionProgressEvidence>? change = null,
            string? warning = null)
        {
            var task = Seed(db, label, true);
            var block = Event(db, task, detail);
            if (change != null)
                task.CompletionProgressEvidenceJson = TaskProgressJson.SerializeEvidence(change(Evidence(task, block)));
            if (warning != null) Event(db, task, warning, AgentTaskEventType.Warning);
            cases.Add((task, kind, reason, origin, answer || kind == "Question"));
            return task;
        }

        var done = CaseOf("generic done");
        CaseOf("blocked verdict", "Question", detail: "Delegate reported 15 characters (verdict: blocked).");
        foreach (var detail in new[] { "Quoted " + Done, "Delegate reported some characters (verdict: done).",
            "Turn ended with a token only (verdict: done).", "Turn ended unmarked. Retained report stands.",
            BlockedQuestion.LegacyAskedDetail })
            CaseOf(detail[..10], "Question", detail: detail, change: e => e);
        foreach (var evidence in new[] { AgentTaskReportEvidence.QuestionHeuristic, AgentTaskReportEvidence.UnmarkedWaiting })
            CaseOf(evidence.ToString(), "Question", warning: Warning).ReportEvidence = evidence;

        var old = CaseOf("old dispatch", "Question");
        old.DispatchedAt = At.AddSeconds(1);
        var requeued = CaseOf("old round", "Question");
        requeued.DispatchedAt = null;
        Event(db, requeued, "try again", AgentTaskEventType.Retried, At.AddSeconds(1));
        var retained = CaseOf("retained ask", "Question", change: e => e);
        Event(db, retained, "Delegate asked: " + Ask, at: At.AddMinutes(1), id: Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff"));
        Event(db, retained, Done, at: At.AddMinutes(1), id: Guid.Parse("00000000-0000-0000-0000-000000000001"));
        Event(db, retained, BlockedQuestion.RepliedEventDetail(AnswerOrigin.Web, 1, "go"), AgentTaskEventType.Replied, At.AddSeconds(1));
        retained.RepliedAt = At.AddSeconds(1);
        var stale = CaseOf("stale warning");
        Event(db, stale, Warning, AgentTaskEventType.Warning, At.AddSeconds(-1));
        CaseOf("invalid state", warning: Warning.Replace("unavailable", "strange"));
        CaseOf("quoted warning", warning: "Note: " + Warning);
        var conflicting = CaseOf("conflicting", warning: Warning);
        Event(db, conflicting, "Runner sync refused: runner_sync_dirty. Repair.", AgentTaskEventType.Warning);
        const string progress = "runner_sync_progress_unverified";
        CaseOf("malformed", "RunnerSync", progress, warning: Warning).CompletionProgressEvidenceJson = "{";
        CaseOf("zero", "RunnerSync", progress, change: e => e with { SchemaVersion = 0, RemoteSync = null }, warning: Warning);
        CaseOf("effective warning", "RunnerSync", progress, Tip, change: e => e with
            { RemoteSync = e.RemoteSync! with { State = RemoteSettlementSyncState.Unavailable, Reason = Lease } }, warning: Warning);
        CaseOf("wrong event", change: e => e with { ReportSettlement = e.ReportSettlement! with { EventId = Guid.NewGuid() } });
        CaseOf("wrong settlement attempt", change: e => e with { ReportSettlement = e.ReportSettlement! with { Attempt = 1 } });
        CaseOf("wrong remote attempt", change: e => e with { RemoteSync = e.RemoteSync! with { Attempt = 1 } });
        CaseOf("stale tip", "RunnerSync", progress, change: e => e with
            { RemoteSync = e.RemoteSync! with { Attempt = 1 } }, warning: Warning);

        static CompletionProgressEvidence Pending(CompletionProgressEvidence e) => e with
            { Reason = Lease, RemoteSync = e.RemoteSync! with { State = RemoteSettlementSyncState.Pending, Reason = Lease } };
        CaseOf("effective reason", "RunnerSync", progress, Tip, change: Pending);
        CaseOf("unfetched", origin: Tip, change: e => Pending(e) with { Reason = RemoteSettlementSyncReasons.SourceUnfetched });
        CaseOf("not Code", origin: Tip, change: Pending).Role = AgentTaskRole.Docs;
        foreach (var (label, reference, tip) in new[] { ("foreign origin", "refs/heads/foreign", Tip),
            ("missing ref", null, Tip), ("partial", "own", Tip[..8]), ("baseline", "own", Base) })
            CaseOf(label, "RunnerSync", Dirty, change: e => e with
                { RemoteSync = e.RemoteSync! with { FullRef = reference == "own" ? e.RemoteSync!.FullRef : reference, ObservedSha = tip } });
        CaseOf("no push", change: e => e with { Assessment = CompletionProgressAssessment.NoAttributedProgress,
            RemoteSync = e.RemoteSync! with { State = RemoteSettlementSyncState.NoPushedProgress } });
        foreach (var (evidence, suffix) in new[]
        {
            (AgentTaskReportEvidence.UnmarkedAfterNudge, " (no closing line; settled after one nudge)."),
            (AgentTaskReportEvidence.FinalMessageMissing, "."),
        })
        {
            var detail = "Delegate reported 33 characters" + suffix;
            CaseOf("unmarked " + evidence, "RunnerSync", Dirty, Tip, detail: detail, change: e => e).ReportEvidence = evidence;
            CaseOf("wrong class", "Question", detail: detail, change: e => e);
        }

        AgentTask Bind(string label, string code, string origin = Tip)
        {
            var bind = CaseOf("bind " + label, "RunnerSync", code == Lease ? code : "reason unknown",
                origin, true,
                $"Blocked: bind refusal recovery cannot confirm the runner's pushed commit ({code}; work may be at origin); no correlated completion report settled it and the desktop checkout was not confirmed.",
                e => e with { ReportSettlement = null });
            bind.RecoveredAt = At;
            return bind;
        }
        foreach (var code in new[] { Lease, "the recovered evidence names no full commit SHA" })
            Bind(code, code);
        Bind("wrong observation time", Lease, Unknown).RecoveredAt = At.AddSeconds(-1);
        var retries = new List<AgentTask>();
        foreach (var flag in new[] { AgentTaskReportEvidence.QuestionHeuristic, AgentTaskReportEvidence.UnmarkedWaiting })
        {
            var retry = Bind("retry after " + flag, Lease);
            retry.ReportEvidence = flag;
            Event(db, retry, "Delegate asked: " + Ask, at: At.AddMinutes(-150));
            Event(db, retry, "Retry", AgentTaskEventType.Retried, At.AddMinutes(-140));
            retries.Add(retry);
        }
        foreach (var label in new[] { "lease", "repair", "mismatch", "other stage", "admission" })
        {
            var reason = label switch { "lease" => Lease, "admission" => "workspace_admission_busy", _ => Dirty };
            var task = CaseOf(label, "RunnerSync", reason, Tip, label is "repair" or "admission",
                change: e => e with { RemoteSync = e.RemoteSync! with { Reason = reason } });
            task.NextStage = label == "other stage" ? PipelineHandoffKind.Review : PipelineHandoffKind.Decide;
            task.NextHandoff = $"Runner sync blocked ({(label == "mismatch" ? Lease : reason)}): "
                + (label == "admission" ? "wait for workspace admission to clear" : "repair the desktop checkout or the task branch on origin")
                + ", then reply to this task for a fresh completion report.";
        }
        await db.SaveChangesAsync();

        var now = At.AddMinutes(2);
        var clock = new FakeTimeProvider(now);
        var feed = await Feed(schema, now, Sample(now, Occupant(done)));
        retries.Select(t => Primary(feed, t).Kind).ShouldBe(
            new[] { AttentionKind.BlockedRunnerSync, AttentionKind.BlockedRunnerSync }, "retry after QuestionHeuristic and UnmarkedWaiting");
        foreach (var (task, kind, reason, origin, answer) in cases)
        {
            var detail = await Detail(schema.ConnectionString, task.Id, clock);
            var block = detail.Blocked.ShouldNotBeNull();
            block.Kind.ToString().ShouldBe(kind, task.Title + " detail kind");
            var row = Primary(feed, task);
            row.Kind.ToString().ShouldBe("Blocked" + kind, task.Title);
            detail.Result.ShouldBe(task.Result);
            if (kind == "Question")
            {
                row.Severity.ShouldBe(AlertSeverity.Critical);
                block.CanAnswer.ShouldBeTrue();
                block.CanContinue.ShouldBeTrue();
                if (task == retained)
                {
                    row.Evidence.ShouldContain(Ask);
                    block.Question.ShouldContain(Ask);
                    block.Round.ShouldBe(3);
                    block.PriorRounds.First().Answer.ShouldBe("go");
                    block.Reason.ShouldBe("question-after-reply");
                }
                continue;
            }
            row.Severity.ShouldBe(AlertSeverity.Info);
            row.Actions.ShouldBe([AttentionAction.OpenDrawer]);
            row.Headline.ShouldContain(reason ?? "settlement blocked", Case.Insensitive, task.Title);
            row.Headline.ShouldContain(origin, customMessage: task.Title);
            var state = task.Title.StartsWith("bind ") ? "correlated report missing"
                : task.Title.StartsWith("unmarked ") ? "unmarked report retained" : "report completed";
            row.Headline.ShouldContain(state, Case.Insensitive, task.Title);
            block.Question.ShouldContain(state, Case.Insensitive);
            block.CanAnswer.ShouldBe(answer, task.Title + " CanAnswer");
            block.CanContinue.ShouldBeFalse();
            block.Reason.ShouldBeNull();
            if (!answer) block.CannotAnswerReason.ShouldNotBeNullOrWhiteSpace();
            else block.Context!.ShouldContain("fresh", Case.Insensitive);
            if (retries.Contains(task))
            {
                block.Context!.ShouldContain("fresh full completion report");
                block.Round.ShouldBe(2);
                await DeniesContinue(schema, task);
            }
            if (task.Title == "admission") block.Context!.ShouldContain("admission");
            if (task == done)
                row.ConditionKey.ShouldBe($"blocked-report:{done.Id:N}:{db.AgentTaskEvents.Local.Single(e => e.AgentTaskId == done.Id).Id:N}");
            var session = task.AgentSessionId;
            task.AgentSessionId = null;
            foreach (var parked in new[] { false, true })
                (await BlockedContextBuilder.BuildAsync(task, [], detail.Events, null, default, parked))!.CanAnswer
                    .ShouldBe(answer && parked, task.Title + " without live session");
            task.AgentSessionId = session;
        }
        await DeniesContinue(schema, done);
        await DeniesContinue(schema, cases.Single(c => c.Task.Title == "repair").Task);

        var debts = new List<(AgentTask Task, AgentTaskSyncDebt Debt)>();
        foreach (var status in new[] { AgentTaskStatus.Succeeded, AgentTaskStatus.Failed })
        {
            var task = Seed(db, "terminal");
            task.Status = status;
            task.CompletedAt = At;
            var ev = Event(db, task, Done, status == AgentTaskStatus.Succeeded ? AgentTaskEventType.Completed : AgentTaskEventType.Failed);
            task.CompletionProgressEvidenceJson = TaskProgressJson.SerializeEvidence(Pending(Evidence(task, ev)));
            var debt = new AgentTaskSyncDebt { Id = Guid.NewGuid(), TaskId = task.Id, Attempt = task.Attempt,
                SettlementEventId = ev.Id, CreatedAt = At, UpdatedAt = At, SourceSha = Tip };
            db.AgentTaskSyncDebts.Add(debt);
            debts.Add((task, debt));
        }
        foreach (var state in new[] { AgentTaskSyncDebtState.Pending, AgentTaskSyncDebtState.Ready })
        {
            foreach (var (_, debt) in debts) debt.State = state;
            await db.SaveChangesAsync();
            var terminal = await Feed(schema, now);
            foreach (var (task, debt) in debts)
            {
                terminal.Items.ShouldNotContain(i => i.TaskId == task.Id && i.Kind.ToString().StartsWith("Blocked"));
                var detail = await Detail(schema.ConnectionString, task.Id, clock);
                detail.Blocked.ShouldBeNull();
                detail.SyncDebt!.Id.ShouldBe(debt.Id);
                detail.SyncDebt.State.ShouldBe(state.ToString());
                detail.Events.Count.ShouldBe(1);
                var saved = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == task.Id);
                saved.Status.ShouldBe(task.Status);
                saved.CompletionProgressEvidenceJson.ShouldBe(task.CompletionProgressEvidenceJson);
            }
        }
    }

    [Test]
    public async Task AgeThresholds()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var baseline = AttentionSummaryDto.From(await Feed(schema, At));
        var task = Seed(db, "No seat");
        var first = Event(db, task, "Delegate asked: " + Ask);
        Event(db, task, Warning, AgentTaskEventType.Warning, At.AddMinutes(-20));
        Event(db, task, "check", AgentTaskEventType.Check, At.AddMinutes(10));
        await db.SaveChangesAsync();
        async Task Unchanged(AgentTask subject)
        {
            await using var read = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
            var saved = await read.AgentTasks.SingleAsync(t => t.Id == subject.Id);
            saved.ConcurrencyToken.ShouldBe(subject.ConcurrencyToken);
            saved.Status.ShouldBe(AgentTaskStatus.Blocked);
            saved.AgentSessionId.ShouldBe(subject.AgentSessionId);
            saved.RemoteWorkspaceSlotReleasedAt.ShouldBeNull();
            (await read.RunnerSeatReleases.AnyAsync()).ShouldBeFalse();
            (await read.AgentTaskParks.AnyAsync()).ShouldBeFalse();
            (await read.TaskSupervisionNotices.AnyAsync()).ShouldBeFalse();
        }
        var hour = At.AddMinutes(60);
        var six = At.AddMinutes(360);
        Rows(await Feed(schema, hour.AddTicks(-1)), task, "BlockedAged").ShouldBeEmpty();
        var feed = await Feed(schema, hour);
        Rows(feed, task, "BlockedAged").Count().ShouldBe(1, "hour age-row count");
        var key = $"blocked-aged:{task.Id:N}:{first.Id:N}";
        void CheckAge(AttentionDto result, AlertSeverity severity, int minutes, int threshold)
        {
            var age = Rows(result, task, "BlockedAged").ShouldHaveSingleItem();
            age.Severity.ShouldBe(severity, $"{minutes} minutes severity");
            age.ConditionKey.ShouldBe(key);
            age.SinceUtc.ShouldBe(At);
            age.Actions.ShouldBe([AttentionAction.OpenDrawer]);
            var facts = age.Headline + " " + age.Evidence;
            facts.ShouldContain("Question");
            facts.ShouldContain($"{minutes} min");
            facts.ShouldContain($"{threshold} min");
            facts.ShouldContain("role ceiling paused while Blocked");
            var question = Primary(result, task);
            question.Severity.ShouldBe(AlertSeverity.Critical);
            question.Actions.ShouldContain(AttentionAction.Reply);
        }
        CheckAge(feed, AlertSeverity.Warning, 60, 60);
        await Unchanged(task);
        var critical = await Feed(schema, hour, floor: AlertSeverity.Critical);
        critical.KindCounts.ShouldBe(feed.KindCounts);
        Rows(critical, task, "BlockedAged").ShouldBeEmpty();
        Primary(critical, task).Severity.ShouldBe(AlertSeverity.Critical);
        var summary = AttentionSummaryDto.From(critical);
        summary.Open.ShouldBe(baseline.Open + 2);
        summary.Decisions.ShouldBe(baseline.Decisions);
        CheckAge(await Feed(schema, six.AddTicks(-1)), AlertSeverity.Warning, 359, 60);

        var held = Seed(db, "occupied", true);
        Event(db, held, "Delegate asked: " + Ask);
        var sync = Seed(db, "sync");
        Event(db, sync);
        Event(db, sync, Warning, AgentTaskEventType.Warning);
        var done = Seed(db, "report");
        Event(db, done);
        var conflict = Seed(db, "conflict");
        Event(db, conflict, "merge", AgentTaskEventType.Conflicted, At.AddMinutes(-10));
        Event(db, conflict, "still conflicted", AgentTaskEventType.Conflicted);
        var child = Seed(db, "merge child");
        child.ParentTaskId = child.RootTaskId = conflict.Id;
        child.Role = AgentTaskRole.Merge;
        var pre = Seed(db, "pre-dispatch");
        pre.DispatchedAt = null;
        Event(db, pre, "again", AgentTaskEventType.Retried, At.AddMinutes(-1));
        Event(db, pre, "inspection");
        var routes = new[] { Seed(db, "route 1"), Seed(db, "route 2") };
        foreach (var route in routes)
        {
            route.Complexity = TaskComplexity.Hard;
            route.FailureReason = ComplexityRoutingService.RoutingExhaustedPrefix + " no candidates";
            Event(db, route, route.FailureReason);
        }
        var missing = Seed(db, "missing");
        var previous = Seed(db, "previous");
        Event(db, previous, at: At.AddHours(-3));
        var future = Seed(db, "future");
        Event(db, future, at: six.AddMinutes(1));
        var specialist = Seed(db, "specialist");
        specialist.Role = AgentTaskRole.Check;
        Event(db, specialist);
        await db.SaveChangesAsync();
        var error = await Feed(schema, six, Sample(six, Occupant(held)));
        CheckAge(error, AlertSeverity.Error, 360, 360);
        (await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == held.AgentSessionId)).Status
            .ShouldBe(SessionStatus.Running, "six-hour linked session status");
        await Unchanged(held);
        await Unchanged(task);
        foreach (var peer in new[] { held, done, sync, conflict, pre }.Concat(routes))
            Rows(error, peer, "BlockedAged").ShouldHaveSingleItem(peer.Title).SinceUtc.ShouldBe(At);
        foreach (var peer in new[] { missing, previous, future, specialist })
            Rows(error, peer, "BlockedAged").ShouldBeEmpty(peer.Title);
        Rows(error, sync, "BlockedRunnerSync").ShouldHaveSingleItem();
        Rows(error, done, "BlockedReportCompleted").ShouldHaveSingleItem();
        error.Items.Where(i => i.Kind == AttentionKind.RoutingExhausted).ShouldHaveSingleItem();
        Primary(error, conflict).Headline.ShouldContain(DelegationReportFormatter.Short(child.Id));
        CheckAge(await Feed(schema, At.AddHours(25)), AlertSeverity.Error, 1500, 360);
        task.Status = AgentTaskStatus.Working;
        task.RepliedAt = At.AddHours(25);
        Event(db, task, BlockedQuestion.LegacyRepliedDetail, AgentTaskEventType.Replied, task.RepliedAt);
        await db.SaveChangesAsync();
        (await Feed(schema, task.RepliedAt.Value)).Items
            .ShouldNotContain(i => i.TaskId == task.Id && i.Kind.ToString().StartsWith("Blocked"));
        task.Status = AgentTaskStatus.Blocked;
        var next = Event(db, task, "Delegate asked: Again?", at: At.AddHours(26));
        await db.SaveChangesAsync();
        Rows(await Feed(schema, next.At), task, "BlockedAged").ShouldBeEmpty();
        Rows(await Feed(schema, next.At.AddHours(1)), task, "BlockedAged").ShouldHaveSingleItem()
            .ConditionKey.ShouldBe($"blocked-aged:{task.Id:N}:{next.Id:N}");
    }

    [Test]
    public async Task ConfiguredAge()
    {
        static DelegationSettings Bind(int warn, int error)
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Delegation:BlockedWarningMinutes"] = warn.ToString(),
                ["Delegation:BlockedErrorMinutes"] = error.ToString(),
            }).Build();
            using var provider = new ServiceCollection().AddDelegationSettings(config).BuildServiceProvider();
            return provider.GetRequiredService<IOptions<DelegationSettings>>().Value;
        }
        var settings = Bind(2, 5);
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var quota = Seed(db, "quota");
        quota.FailureCode = AgentTaskFailureCode.SubscriptionQuotaExceeded;
        Event(db, quota, "conflict", AgentTaskEventType.Conflicted);
        db.ModelAvailabilityHolds.Add(new ModelAvailabilityHold { Id = Guid.NewGuid(), ModelAlias = "test-model",
            SourceTaskId = quota.Id, HitAt = At, ClearedAt = At });
        var cost = Seed(db, "cost");
        cost.FailureReason = "Run cost ceiling reached";
        Event(db, cost);
        var conflict = Seed(db, "conflict");
        conflict.FailureReason = cost.FailureReason;
        Event(db, conflict, "conflict", AgentTaskEventType.Conflicted);
        var inspection = Seed(db, "inspection");
        inspection.DispatchedAt = null;
        inspection.FailureReason = "inspection_timeout: try again";
        Event(db, inspection, inspection.FailureReason);
        var route = Seed(db, "route");
        route.FailureReason = ComplexityRoutingService.RoutingExhaustedPrefix + " exhausted";
        Event(db, route);
        await db.SaveChangesAsync();
        var two = At.AddMinutes(2);
        var five = At.AddMinutes(5);
        Rows(await Feed(schema, two.AddTicks(-1), settings: settings), cost, "BlockedAged").ShouldBeEmpty();
        var feed = await Feed(schema, two, settings: settings);
        var later = await Feed(schema, five, settings: settings);
        foreach (var (task, kind) in new[] { (cost, "CostCeiling"), (quota, "SubscriptionQuota"), (conflict, "MergeConflict"),
            (inspection, "Question"), (route, "RoutingExhausted") })
        {
            Rows(feed, task, "BlockedAged").ShouldHaveSingleItem("configured two minutes").Severity.ShouldBe(AlertSeverity.Warning);
            Rows(later, task, "BlockedAged").ShouldHaveSingleItem().Severity.ShouldBe(AlertSeverity.Error);
            (await Detail(schema.ConnectionString, task.Id, new FakeTimeProvider(two))).Blocked!.Kind.ToString().ShouldBe(kind);
        }
        Rows(await Feed(schema, five.AddTicks(-1), settings: settings), cost, "BlockedAged")
            .ShouldHaveSingleItem().Severity.ShouldBe(AlertSeverity.Warning);
        Primary(feed, quota).ModelAlias.ShouldBe("test-model");
        Primary(feed, quota).ConditionKey.ShouldBe($"quota-blocked:{quota.Id:N}");
        Primary(feed, cost).Actions.ShouldBe([AttentionAction.Cancel, AttentionAction.Escalate]);
        Primary(feed, inspection).ConditionKey.ShouldBe($"dispatch-base-inspection:{inspection.Id:N}");
        Primary(feed, inspection).Headline.ShouldContain("base inspection");
        Primary(feed, inspection).Actions.ShouldBe([AttentionAction.OpenDrawer, AttentionAction.Cancel]);
        foreach (var (warn, error) in new[] { (0, 5), (-1, 5), (2, 0), (2, 2), (5, 2) })
            Should.Throw<OptionsValidationException>(() => Bind(warn, error)).Message
                .ShouldContain(warn <= 0 ? "BlockedWarningMinutes" : "BlockedErrorMinutes");
        new AttentionSettings().SeatIdleWarningMinutes.ShouldBe(30);
        new AttentionSettings().SeatIdleErrorMinutes.ShouldBe(180);
    }
}
