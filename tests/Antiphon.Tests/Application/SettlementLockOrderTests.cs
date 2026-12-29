using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.Agents;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
[NotInParallel("card-1593-capacity")]
public sealed class SettlementLockOrderTests
{
    private const string Runner = "reset-fixture";

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Check_start_rechecks_in_flight_tasks(bool settlementVictim, CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new WallRerouteFixture.TempWorkspace();
        await using var harness = AgentControlServiceFixture.BuildHarness(workspace.Path, [new FakeAgentProtocolAdapter()],
            defaultKind: "ClaudeCode", connectionString: schema.ConnectionString);
        var agent = await harness.AgentService.CreateAsync(
            new CreateAgentRequest("antiphon-check-interpreter", workspace.Path, AlwaysOn: true), ct);
        await using var db = WallRerouteFixture.CreateContext(schema);
        var (task, session) = Seed(db);
        task.AgentId = agent.Id;
        task.Role = AgentTaskRole.Check;
        task.Ephemeral = false;
        session.Status = SessionStatus.Stopped;
        session.EndedAt = session.StartedAt.AddHours(1);
        session.Cwd = task.WorkingDirectory = workspace.Path;
        (await db.Agents.SingleAsync(a => a.Id == agent.Id, ct)).PersistentSessionId = session.Id.ToString();
        await db.SaveChangesAsync(ct);

        await using var scope = harness.Provider.CreateAsyncScope();
        var control = scope.ServiceProvider.GetRequiredService<AgentControlService>();
        await OverlapAsync(schema, db, task, session, settlementVictim,
            () => control.StartAsync(agent.Id, new StartAgentRequest(Fresh: true), ct), ct);
        await harness.LaunchQueue.WaitForIdleAsync(TimeSpan.FromSeconds(10), ct);
        var next = Guid.Parse((await db.Agents.AsNoTracking().SingleAsync(a => a.Id == agent.Id, ct)).PersistentSessionId!);
        next.ShouldNotBe(session.Id);
        var saved = await db.AgentTasks.AsNoTracking().SingleAsync(ct);
        saved.AgentSessionId.ShouldBe(settlementVictim ? next : session.Id);
        saved.Status.ShouldBe(settlementVictim ? AgentTaskStatus.Working : AgentTaskStatus.Succeeded);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Reset_fails_only_still_open_work(bool settlementVictim, CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = WallRerouteFixture.CreateContext(schema);
        var (task, session) = SeedReset(db);
        await db.SaveChangesAsync(ct);
        await using var applying = WallRerouteFixture.CreateContext(schema);
        var directory = new RunnerRetireServiceUnitTests.PhoneHomeDirectory();
        var service = Reset(applying, directory, new());
        var preview = await PreviewAsync(service, ct);

        await OverlapAsync(schema, db, task, session, settlementVictim,
            () => service.ApplyAsync(Runner, preview.OperationId, false, ct), ct);
        directory.Retires.ShouldBe([true]);
        (await db.AgentTasks.AsNoTracking().SingleAsync(ct)).Status
            .ShouldBe(settlementVictim ? AgentTaskStatus.Failed : AgentTaskStatus.Succeeded);
        (await db.AgentSessions.AsNoTracking().SingleAsync(ct)).Status.ShouldBe(SessionStatus.Failed);
        (await db.SessionRunnerStates.AsNoTracking().SingleAsync(ct)).RetiredAt.ShouldNotBeNull();
        (await db.AgentIncidents.CountAsync(ct)).ShouldBe(1);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Reset_preserves_the_child_completion_note(bool resetVictim, CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = WallRerouteFixture.CreateContext(schema);
        var (task, child) = SeedReset(db);
        // The child must sort first so we can pause reset before it reaches the parent.
        var parent = new AgentSession
        {
            Id = Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff"), Status = SessionStatus.Running,
            DefinitionName = "parent", AgentKind = child.AgentKind, CreatedAt = child.CreatedAt,
            StartedAt = child.StartedAt, LastSeenAt = child.LastSeenAt, RunnerId = Runner,
            RunnerStoreId = child.RunnerStoreId, RunnerCwd = child.RunnerCwd
        };
        task.ParentSessionId = parent.Id;
        task.ReplyTo = AgentTaskReplyTo.Session;
        db.Add(parent);
        await db.SaveChangesAsync(ct);
        await using var harness = await BridgeQueueHarness.CreateAsync(new()
        {
            ConnectionString = schema.ConnectionString, PreserveDatabaseOnDispose = true,
            AttachSessionId = parent.Id, AttachAgentId = Guid.NewGuid()
        });
        await using var applying = WallRerouteFixture.CreateContext(schema);
        var directory = new RunnerRetireServiceUnitTests.PhoneHomeDirectory();
        var service = Reset(applying, directory, new());
        var preview = await PreviewAsync(service, ct);
        await applying.Database.OpenConnectionAsync(ct);
        await applying.Database.ExecuteSqlRawAsync(resetVictim
            ? "SET deadlock_timeout = '10ms'" : "SET deadlock_timeout = '5s'", ct);

        await using var holder = await CapacityLockProbe.OpenAsync(schema.ConnectionString, ct);
        await using var held = await holder.BeginTransactionAsync(ct);
        await CapacityLockProbe.HoldRowAsync(holder, held, "AgentSessions", child.Id, ct);
        var digest = DelegationNoteDigest.Compute("child finished");
        var reset = service.ApplyAsync(Runner, preview.OperationId, false, ct);
        Task note = Task.CompletedTask;
        try
        {
            var resetPid = await CapacityLockProbe.PollBlockedByAsync(schema.ConnectionString, holder.ProcessID,
                reset, CapacityLockProbe.Deadline, ct);
            note = harness.Queue.EnqueueAsync(parent.Id, "child finished", MessageSendMode.WhenIdle, ct,
                QueuedMessageOrigin.Delegation, $"task:{task.Id:D}", task.Id, digest, deliverIfIdle: false);
            // The insert holds KEY SHARE on the parent. The completion stamp now waits on reset's task.
            await CapacityLockProbe.PollBlockedByAsync(schema.ConnectionString, resetPid, note,
                CapacityLockProbe.Deadline, ct);
        }
        finally
        {
            await held.RollbackAsync(CancellationToken.None);
            await Task.WhenAll(reset, note);
        }

        directory.Retires.ShouldBe([true]);
        (await reset).FailedTasks.ShouldBe([task.Id]);
        var queued = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(ct);
        queued.AgentSessionId.ShouldBe(parent.Id);
        queued.SourceTaskId.ShouldBe(task.Id);
        queued.ContentDigest.ShouldBe(digest);
        var saved = await db.AgentTasks.AsNoTracking().SingleAsync(ct);
        saved.CompletionNoteQueuedAt.ShouldBe(queued.CreatedAt);
        saved.CompletionNoteDigest.ShouldBe(digest);
        saved.Status.ShouldBe(AgentTaskStatus.Failed);
        (await db.AgentSessions.CountAsync(s => s.Status == SessionStatus.Failed, ct)).ShouldBe(2);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Pickup_finish_respects_the_winning_settlement(bool settlementVictim, CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var fixture = new PickupFixture(schema.ConnectionString);
        await using var harness = await fixture.Start(services => services.AddScoped<IAgentTaskStore, AgentTaskStore>());
        await using var db = fixture.Db();
        var (task, session) = Seed(db);
        session.DefinitionName = GitHubReviewWorker.Definition;
        session.StartedAt = fixture.Now.AddHours(-1);
        db.GitHubReviewPickups.Add(new GitHubReviewPickup
        {
            Repository = "local/example", IssueNumber = 1, EventId = 1, TaskId = task.Id,
            Disposition = ReviewPickupDisposition.Admitted, BoardId = Guid.NewGuid(),
            EnabledAtUtc = session.StartedAt, EventAtUtc = session.StartedAt
        });
        db.SessionQueuedMessages.Add(new SessionQueuedMessage
        {
            Id = Guid.NewGuid(), AgentSessionId = session.Id, ExecutionTaskId = task.Id, Body = "review",
            Sequence = 1, Origin = QueuedMessageOrigin.Delegation, Status = QueuedMessageStatus.Sent,
            DeliveryAttempts = 1, CreatedAt = session.StartedAt, LastDeliveryStartedAt = session.StartedAt,
            LastDeliveryGeneration = session.StartedAt, SentAt = session.StartedAt
        });
        await db.SaveChangesAsync(ct);

        await OverlapAsync(schema, db, task, session, settlementVictim, () => harness.Queue.FlushSessionAsync(session.Id, ct), ct);
        (await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == task.Id, ct)).Status
            .ShouldBe(settlementVictim ? AgentTaskStatus.Failed : AgentTaskStatus.Succeeded);
        (await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == session.Id, ct)).Status
            .ShouldBe(settlementVictim ? SessionStatus.Failed : SessionStatus.Running);
        (await db.AgentTaskEvents.CountAsync(e => e.AgentTaskId == task.Id, ct)).ShouldBe(settlementVictim ? 1 : 0);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Wall_adoption_waits_before_taking_provider(bool settlementVictim, CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new WallRerouteFixture.TempWorkspace();
        using var harness = new WallRerouteFixture.WallRerouteHarness(schema.ConnectionString, workspace.Path);
        using var scope = harness.CreateScope();
        var adoption = scope.ServiceProvider.GetRequiredService<ApiErrorRecoveryService>();
        var (task, sessionId, _) = await WallRerouteFixture.SeedWorkingChainTaskAsync(schema, workspace.Path);
        const string error = "API error (status 503): capacity exhausted";
        await WallRerouteFixture.SeedApiErrorStubTurnAsync(schema, sessionId, task.Id, error);
        await using var db = WallRerouteFixture.CreateContext(schema);
        var session = await db.AgentSessions.SingleAsync(ct);
        var tracked = await db.AgentTasks.SingleAsync(ct);
        await OverlapAsync(schema, db, tracked, session, settlementVictim,
            () => adoption.EnsureAdoptedAsync(sessionId, 3, null, "rate_limit", 429, error, ct, raiseIncident: false),
            ct, provider: true);
        var recovery = await db.ApiErrorRecoveries.SingleAsync(ct);
        recovery.CapacityWaitId.ShouldBe((await db.CapacityRecoveryWaits.SingleAsync(ct)).Id);
        (await db.CapacityRecoveryProviderStates.SingleAsync(ct)).WaveRevision.ShouldBeGreaterThan(0);
    }

    // Hold the first row of the real reply-store fence. PostgreSQL chooses the backend
    // that detects the cycle. Vary only the settlement's transaction-local detector.
    // On green, a rollback leaves the other writer eligible, a commit tests its recheck.
    private static async Task OverlapAsync(IsolatedTestSchema schema, AppDbContext db, AgentTask task, AgentSession session,
        bool settlementVictim, Func<Task> compete, CancellationToken ct, bool provider = false)
    {
        var reply = new AgentTaskReplyStore(db);
        reply.SetRuntimeActionFence(task.Id, task.Attempt, session.Id, session.StartedAt);
        await using var tx = await reply.BeginAsync(ct);
        await db.Database.ExecuteSqlRawAsync(settlementVictim
            ? "SET LOCAL deadlock_timeout = '10ms'" : "SET LOCAL deadlock_timeout = '5s'", ct);
        await reply.LockTaskForUpdateAsync(task.Id, ct);
        if (provider) (await reply.RowLocks.LockAsync<AgentSession>(session.Id, ct)).ShouldBeTrue();
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        var other = compete();
        try
        {
            var waiter = await CapacityLockProbe.PollBlockedByAsync(schema.ConnectionString, connection.ProcessID,
                other, CapacityLockProbe.Deadline, ct);
            // Inspect the actual waiter, including implicit locks from EF batches and foreign keys.
            // Close the cycle before asserting so an inversion also exposes the PostgreSQL victim.
            var inverted = provider
                ? await CapacityLockProbe.HoldsAdvisoryAsync(schema.ConnectionString, waiter, "antiphon.capacity.kind.ClaudeCode", ct)
                : !await CapacityLockProbe.TryNowaitAsync(schema.ConnectionString, "AgentSessions", session.Id, ct);
            if (provider)
                await reply.CapacityRecovery.TakeProviderLockAsync(AgentKind.ClaudeCode, ct);
            else
            {
                task.Status = AgentTaskStatus.Succeeded;
                task.CompletedAt = DateTime.UtcNow;
                task.ConcurrencyToken = Guid.NewGuid();
                await reply.SaveAsync(ct);
            }
            if (settlementVictim) await tx.RollbackAsync(ct);
            else await tx.CommitAsync(ct);
            inverted.ShouldBeFalse($"Backend {waiter} already held the later lock");
        }
        finally
        {
            if (db.Database.CurrentTransaction is not null) await tx.RollbackAsync(CancellationToken.None);
            await other;
        }
    }

    [Test]
    public async Task Supersede_locks_both_task_ids_in_order(CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = WallRerouteFixture.CreateContext(schema);
        var pair = new[] { Seed(db), Seed(db) }.OrderBy(p => p.Item1.Id).ToArray();
        await db.SaveChangesAsync(ct);
        var (first, session) = pair[0];
        var last = pair[1].Item1;
        var reply = new AgentTaskReplyStore(db);
        reply.SetRuntimeActionFence(first.Id, first.Attempt, session.Id, session.StartedAt);
        await using var tx = await reply.BeginAsync(ct);
        await using var holder = await CapacityLockProbe.OpenAsync(schema.ConnectionString, ct);
        await using var held = await holder.BeginTransactionAsync(ct);
        await CapacityLockProbe.HoldRowAsync(holder, held, "AgentTasks", first.Id, ct);
        var locking = reply.CapacityRecovery.LockSupersedeRowsAsync(last.Id, ct);
        try
        {
            await CapacityLockProbe.PollBlockedByAsync(schema.ConnectionString, holder.ProcessID, locking,
                CapacityLockProbe.Deadline, ct);
            (await CapacityLockProbe.TryNowaitAsync(schema.ConnectionString, "AgentTasks", last.Id, ct)).ShouldBeTrue();
        }
        finally
        {
            await held.RollbackAsync(CancellationToken.None);
            await locking;
        }
        foreach (var id in new[] { first.Id, last.Id })
            (await CapacityLockProbe.TryNowaitAsync(schema.ConnectionString, "AgentTasks", id, ct)).ShouldBeFalse();
        // Both task reservations and the generation fence must still admit FK checks.
        await using var check = new NpgsqlCommand("""
            SELECT "Id" FROM "AgentTasks" WHERE "Id" IN (@first, @last) FOR KEY SHARE NOWAIT;
            SELECT "Id" FROM "AgentSessions" WHERE "Id" = @session FOR KEY SHARE NOWAIT
            """, holder);
        check.Parameters.AddWithValue("first", first.Id);
        check.Parameters.AddWithValue("last", last.Id);
        check.Parameters.AddWithValue("session", session.Id);
        await check.ExecuteNonQueryAsync(ct);
    }

    [Test]
    public async Task Failed_reset_read_leaves_the_preview_usable(CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = WallRerouteFixture.CreateContext(schema);
        SeedReset(db);
        await db.SaveChangesAsync(ct);
        var directory = new RunnerRetireServiceUnitTests.PhoneHomeDirectory();
        var tickets = new RunnerResetPreviewStore();
        var service = Reset(db, directory, tickets);
        var preview = await PreviewAsync(service, ct);
        await FailStateReadAsync(db, service, preview, ct);
        directory.Retires.ShouldBeEmpty();
        await using var retry = WallRerouteFixture.CreateContext(schema);
        await Reset(retry, directory, tickets).ApplyAsync(Runner, preview.OperationId, false, ct);
        directory.Retires.ShouldBe([true]);
    }

    private static async Task FailStateReadAsync(AppDbContext db, RunnerRetireService service,
        RunnerResetPreview preview, CancellationToken ct)
    {
        await db.Database.ExecuteSqlRawAsync("""ALTER TABLE "SessionRunnerStates" RENAME TO unavailable""", ct);
        var read = await Should.ThrowAsync<PostgresException>(() => service.ApplyAsync(Runner, preview.OperationId, false, ct));
        read.SqlState.ShouldBe(PostgresErrorCodes.UndefinedTable);
        await db.Database.ExecuteSqlRawAsync("""ALTER TABLE unavailable RENAME TO "SessionRunnerStates" """, ct);
    }

    [Test]
    public async Task Acknowledged_reset_retries_only_the_database_work(CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = WallRerouteFixture.CreateContext(schema);
        var (task, session) = SeedReset(db);
        await db.SaveChangesAsync(ct);
        var tickets = new RunnerResetPreviewStore();
        var directory = new RunnerRetireServiceUnitTests.PhoneHomeDirectory();
        directory.Inventory(Runner).Add(new(session.Id, 42, session.StartedAt, "Running", null, AgentExitReason.Unknown, 0));
        await using var first = WallRerouteFixture.CreateContext(schema);
        var service = Reset(first, directory, tickets);
        var preview = await PreviewAsync(service, ct);
        await db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE "AgentIncidents" ADD CONSTRAINT fail_save CHECK (false)
            """, ct);
        var error = await Should.ThrowAsync<ServiceUnavailableException>(
            () => service.ApplyAsync(Runner, preview.OperationId, false, ct));
        error.InnerException.ShouldBeOfType<DbUpdateException>().InnerException.ShouldBeOfType<PostgresException>()
            .ConstraintName.ShouldBe("fail_save");
        error.Code.ShouldBe("runner_reset_save_failed");
        error.Message.ShouldContain("The runner accepted the retirement");
        error.Message.ShouldContain($"Repeat apply with the same operation ID {preview.OperationId}");
        error.Message.ShouldContain($"until {preview.ExpiresAtUtc:O}");
        directory.Retires.ShouldBe([true]);
        (await db.AgentTasks.AsNoTracking().SingleAsync(ct)).Status.ShouldBe(AgentTaskStatus.Working);
        (await db.AgentSessions.AsNoTracking().SingleAsync(ct)).Status.ShouldBe(SessionStatus.Running);
        (await db.SessionRunnerStates.AsNoTracking().SingleAsync(ct)).RetiredAt.ShouldBeNull();
        await db.Database.ExecuteSqlRawAsync("""ALTER TABLE "AgentIncidents" DROP CONSTRAINT fail_save""", ct);

        directory.InventoryAvailable = directory.PhoneHomeAvailable = false;
        await FailStateReadAsync(db, service, preview, ct);
        await using var second = WallRerouteFixture.CreateContext(schema);
        var retry = Reset(second, directory, tickets);
        var applied = await retry.ApplyAsync(Runner, preview.OperationId, false, ct);
        applied.Killed.ShouldBe([session.Id]);
        applied.FailedTasks.ShouldBe([task.Id]);
        directory.Retires.ShouldBe([true]);
        (await db.AgentTasks.AsNoTracking().SingleAsync(ct)).Status.ShouldBe(AgentTaskStatus.Failed);
        (await db.AgentSessions.AsNoTracking().SingleAsync(ct)).Status.ShouldBe(SessionStatus.Failed);
        (await db.SessionRunnerStates.AsNoTracking().SingleAsync(ct)).RetiredAt.ShouldNotBeNull();
        (await db.AgentIncidents.SingleAsync(ct)).Message.ShouldContain("reset-fixture");
        (await Should.ThrowAsync<ConflictException>(() => retry.ApplyAsync(Runner, preview.OperationId, false, ct)))
            .Code.ShouldBe(RunnerRetireService.OperationUnknown);
    }

    private static RunnerRetireService Reset(AppDbContext db, RunnerRetireServiceUnitTests.PhoneHomeDirectory directory,
        RunnerResetPreviewStore tickets) =>
        new(new RunnerRetireStore(db), new EfUnitOfWork(db), directory, new PhoneHomeRunnerSettings(),
            TimeProvider.System, NullLogger.Instance, previews: tickets);

    private static Task<RunnerResetPreview> PreviewAsync(RunnerRetireService service, CancellationToken ct) =>
        service.PreviewAsync(Runner, RunnerResetAdmission.Expendable, false, "test reset", "operator", ct);

    private static (AgentTask, AgentSession) SeedReset(AppDbContext db)
    {
        var (task, session) = Seed(db);
        session.RunnerId = task.RunnerId = Runner;
        session.RunnerStoreId = Guid.NewGuid();
        session.RunnerCwd = "/fixture";
        db.SessionRunnerStates.Add(new SessionRunnerState
            { RunnerId = Runner, Draining = true, DrainedAt = session.StartedAt, UpdatedAt = session.StartedAt });
        return (task, session);
    }

    private static (AgentTask, AgentSession) Seed(AppDbContext db)
    {
        var started = DateTime.UtcNow.Date.AddDays(-2);
        var session = new AgentSession
        {
            Id = Guid.NewGuid(), Status = SessionStatus.Running, DefinitionName = "fake",
            AgentKind = AgentKind.ClaudeCode, CreatedAt = started, StartedAt = started, LastSeenAt = started
        };
        var id = Guid.NewGuid();
        var task = new AgentTask
        {
            Id = id, RootTaskId = id, AgentSessionId = session.Id, Status = AgentTaskStatus.Working,
            AgentKind = session.AgentKind, Title = "overlap", Goal = "settle", CreatedAt = started,
            DispatchedAt = started, ReplyTo = AgentTaskReplyTo.None
        };
        db.AddRange(session, task);
        return (task, session);
    }
}
