using System.Data.Common;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Orchestration;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.Agents;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;
using static Antiphon.Tests.Application.AgentTaskReplyIntegrationTests;

namespace Antiphon.Tests.Application;

[Category("Integration")]
public sealed class TaskCompletionRestartTests
{
    [Test]
    [Arguments(AgentTaskStatus.Blocked, false)]
    [Arguments(AgentTaskStatus.Blocked, true)]
    [Arguments(AgentTaskStatus.Failed, false)]
    [Arguments(AgentTaskStatus.Failed, true)]
    [Arguments(AgentTaskStatus.Succeeded, false)]
    [Arguments(AgentTaskStatus.Canceled, false)]
    [ParallelLimiter<ProcessSpawnLimit>]
    public async Task Hard_stop_after_commit_recovers_one_prompt(AgentTaskStatus status, bool profiled)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var connection = schema.ConnectionString;
        var request = await SeedAsync(connection, workspace.Path, status, profiled, mirror: status != AgentTaskStatus.Succeeded);
        var prepared = CrashWorkerProcess.Prepare(new(TaskCompletionCrashWorker.Marker,
            JsonSerializer.Serialize(request), TaskCompletionCrashWorker.Database, connection,
            "/*/*/TaskCompletionRestartTests/Ordinary_restart_keeps_one_prompt", request.Ready, status.ToString()),
            typeof(TaskCompletionRestartTests).Assembly, TestWorkerModes.Modes);
        await using (var child = CrashWorkerProcess.Start(prepared))
        {
            using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var ready = await CrashWorkerProcess.ObserveAsync(child.Process, request.Ready, status.ToString(), guard.Token);
            ready.Outcome.ShouldBe("accepted", ready.ExitCode is null ? ready.Error : await child.Stderr);
            ready.Error.ShouldBeNull();
            await using var db = CreateContext(connection);
            (await db.AgentTasks.SingleAsync(t => t.Id == request.Id)).Status.ShouldBe(status);
            (await db.SessionQueuedMessages.AnyAsync(m => m.SourceTaskId == request.Id)).ShouldBeFalse();
            child.Process.Kill(entireProcessTree: false);
            await child.Process.WaitForExitAsync(guard.Token);
        }

        await AssertRecoveredAsync(request, connection);
    }

    [Test]
    [Arguments(AgentTaskStatus.Blocked)]
    [Arguments(AgentTaskStatus.Failed)]
    [Arguments(AgentTaskStatus.Succeeded)]
    [Arguments(AgentTaskStatus.Canceled)]
    public async Task Ordinary_restart_keeps_one_prompt(AgentTaskStatus status)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var request = await SeedAsync(schema.ConnectionString, workspace.Path, status, false);
        var counter = new FullCommandCounter();
        await TaskCompletionCrashWorker.SettleAsync(request, schema.ConnectionString, counter);
        Console.WriteLine($"CARD-2865 {status} statements={counter.Total}");
        await AssertRecoveredAsync(request, schema.ConnectionString);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Stopped_caller_keeps_the_obligation_without_a_submission(bool resumesImmediately)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var connection = schema.ConnectionString;
        var request = await SeedAsync(connection, workspace.Path, AgentTaskStatus.Blocked, false);
        await using var db = CreateContext(connection);
        await db.AgentSessions.Where(s => s.Id == request.Caller)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, SessionStatus.Stopped));
        await TaskCompletionCrashWorker.SettleAsync(request, connection);
        await ScanAsync(connection);
        var note = await db.AgentTaskLandNotifications.SingleAsync(n => n.TaskId == request.Id);
        var pending = await db.SessionQueuedMessages.SingleOrDefaultAsync(m => m.SourceTaskId == request.Id);
        pending.ShouldNotBeNull("a stopped caller needs a movable row");
        pending.SourceLandNotificationId.ShouldBe(note.Id);
        pending.Status.ShouldBe(QueuedMessageStatus.Pending);
        pending.DeliveryAttempts.ShouldBe(0);
        note.ConfirmedAt.ShouldBeNull();

        if (!resumesImmediately)
            await AssertPendingAfterEightDaysAsync(connection, pending);
        await db.AgentSessions.Where(s => s.Id == request.Caller)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, SessionStatus.Running));
        await AssertRecoveredAsync(request, connection);
    }

    [Test]
    public async Task Deaf_caller_gets_the_question_once_when_its_turn_finally_ends()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var connection = schema.ConnectionString;
        var request = await SeedAsync(connection, workspace.Path, AgentTaskStatus.Blocked, false);
        await EntryAsync(request.Caller, TranscriptKinds.UserPrompt, "Busy", connection);
        await TaskCompletionCrashWorker.SettleAsync(request, connection);
        await ScanAsync(connection, request.Caller);
        await using var db = CreateContext(connection);
        var pending = await db.SessionQueuedMessages.SingleAsync(m => m.SourceTaskId == request.Id);
        await AssertPendingAfterEightDaysAsync(connection, pending);
        await EntryAsync(request.Caller, TranscriptKinds.TurnEnd, null, connection);
        await AssertRecoveredAsync(request, connection);
    }

    private static async Task AssertPendingAfterEightDaysAsync(string connection, SessionQueuedMessage pending)
    {
        await ScanAsync(connection, clock: new FakeTimeProvider(new DateTimeOffset(pending.CreatedAt.AddDays(8))));
        await using var db = CreateContext(connection);
        var note = await db.AgentTaskLandNotifications.SingleAsync(n => n.Id == pending.SourceLandNotificationId);
        var row = await db.SessionQueuedMessages.SingleAsync(m => m.Id == pending.Id);
        note.State.ShouldBe(LandNotificationState.AwaitingReceipt);
        note.ConfirmedAt.ShouldBeNull();
        row.Status.ShouldBe(QueuedMessageStatus.Pending);
        row.DeliveryAttempts.ShouldBe(0);
    }

    [Test]
    [Arguments(AgentTaskStatus.Succeeded)]
    [Arguments(AgentTaskStatus.Failed)]
    [Arguments(AgentTaskStatus.Canceled)]
    public async Task Finished_task_unsent_note_expires_after_seven_days(AgentTaskStatus status)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var connection = schema.ConnectionString;
        var request = await SeedAsync(connection, workspace.Path, status, false);
        await using var db = CreateContext(connection);
        await db.AgentSessions.Where(s => s.Id == request.Caller)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, SessionStatus.Stopped));
        await TaskCompletionCrashWorker.SettleAsync(request, connection);
        var note = await db.AgentTaskLandNotifications.SingleAsync(n => n.TaskId == request.Id);
        var pending = await db.SessionQueuedMessages.SingleAsync(m => m.SourceLandNotificationId == note.Id);
        var deadline = new DateTimeOffset(note.CreatedAt.AddDays(7));
        await ScanAsync(connection, clock: new FakeTimeProvider(deadline.AddSeconds(-1)));
        await db.Entry(pending).ReloadAsync();
        pending.Status.ShouldBe(QueuedMessageStatus.Pending);
        await ScanAsync(connection, clock: new FakeTimeProvider(deadline));
        await db.Entry(note).ReloadAsync();
        await db.Entry(pending).ReloadAsync();
        note.State.ShouldBe(LandNotificationState.LegacyUnverified);
        note.LastErrorCode.ShouldBe(AgentTaskLandNotificationService.ReceiptExpiredCode);
        note.ConfirmedAt.ShouldBeNull();
        pending.Status.ShouldBe(QueuedMessageStatus.Canceled);
        pending.DeliveryAttempts.ShouldBe(0);
        await db.AgentSessions.Where(s => s.Id == request.Caller)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, SessionStatus.Running));
        await ScanAsync(connection, request.Caller);
        (await db.TranscriptEntries.AnyAsync(e => e.AgentSessionId == request.Caller
            && e.Kind == TranscriptKinds.UserPrompt && e.Text!.Contains(request.Report))).ShouldBeFalse();
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    public async Task Fresh_start_carries_the_stopped_callers_note_to_one_confirmed_prompt(bool missedInsert, bool heldInsert)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var connection = schema.ConnectionString;
        await using var caller = await SystemPromptLaunchWorld.CreateHarnessAsync(true, new()
        {
            ConnectionString = connection, PreserveDatabaseOnDispose = true,
        });
        await using var db = CreateContext(connection);
        var request = await SeedAsync(connection, caller.TempRoot, AgentTaskStatus.Blocked, false, parent: caller.SessionId);
        await db.AgentSessions.Where(s => s.Id == caller.SessionId)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, SessionStatus.Stopped)
                .SetProperty(s => s.StandingAgentId, caller.AgentId));
        SystemPromptLaunchWorld.Factory(caller).ConfigureNext.Enqueue(adapter =>
            adapter.OnSubmitted = async body =>
            {
                var id = adapter.StartedSessionId!.Value;
                await EntryAsync(id, TranscriptKinds.UserPrompt, body, connection);
                await EntryAsync(id, TranscriptKinds.TurnEnd, null, connection);
            });
        var successor = Guid.Empty;
        async Task StartFreshAsync()
        {
            var fresh = await SystemPromptLaunchWorld.StartAsync(caller, fresh: true);
            successor = Guid.Parse(fresh.PersistentSessionId!);
        }
        await TaskCompletionCrashWorker.SettleAsync(request, connection,
            heldInsert ? new BeforeInsert(StartFreshAsync) : missedInsert ? new RejectQueueInsert() : null);
        if (!heldInsert) await StartFreshAsync();
        successor.ShouldNotBe(Guid.Empty);
        successor.ShouldNotBe(caller.SessionId);
        if (missedInsert || heldInsert)
        {
            if (heldInsert)
                (await db.SessionQueuedMessages.SingleAsync(m => m.SourceTaskId == request.Id)).AgentSessionId
                    .ShouldBe(caller.SessionId, "the old insert finished after Fresh committed");
            // Without pending work Fresh owes a boot probe first. Finish that separate turn.
            await caller.Queue.FlushSessionAsync(successor, default);
            SystemPromptLaunchWorld.Factory(caller).Created.Single().SubmittedBodies
                .ShouldContain(new AgentSessionSettings().BootProbeBody.Trim());
            await ScanAsync(connection, clock: new FakeTimeProvider(DateTimeOffset.UtcNow.AddMinutes(6)));
        }
        await ScanAsync(connection, successor);
        await ScanAsync(connection);
        var note = await db.AgentTaskLandNotifications.SingleAsync(n => n.TaskId == request.Id);
        var row = (await db.SessionQueuedMessages.AsNoTracking().Where(m => m.SourceTaskId == request.Id).ToListAsync())
            .ShouldHaveSingleItem("Fresh must carry the pending completion");
        row.AgentSessionId.ShouldBe(successor);
        row.SourceLandNotificationId.ShouldBe(note.Id);
        row.DeliveryAttempts.ShouldBe(1);
        var prompt = await db.TranscriptEntries.SingleAsync(e => e.Kind == TranscriptKinds.UserPrompt
            && e.Text!.Contains(request.Report));
        prompt.AgentSessionId.ShouldBe(successor);
        note.ConfirmingPromptSequence.ShouldBe(prompt.Sequence);
        note.State.ShouldBe(LandNotificationState.Confirmed);
    }

    private sealed class BeforeInsert(Func<Task> startFresh) : SaveChangesInterceptor
    {
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData data, InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (data.Context!.ChangeTracker.Entries<SessionQueuedMessage>().Any(e => e.State == EntityState.Added))
                await startFresh();
            return result;
        }
    }

    [Test]
    public async Task Post_dispatch_failure_recovers_after_queue_insert_is_lost()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var connection = schema.ConnectionString;
        using var workspace = new TempWorkspace();
        var caller = await SeedSessionAsync(workspace.Path, connection);
        var (task, session) = await SeedDispatchedTaskAsync(workspace.Path, caller, connectionString: connection);
        var fault = new RejectQueueInsert();
        await using (var host = RolePolicyToolBundleDispatchTests.BuildProvider(connection, new(), "unused", fault: fault))
        await using (var scope = host.CreateAsyncScope())
            (await scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>()
                .FailAutoRefusedUnsafeDeleteAsync(task.Id, session, default)).ShouldBeTrue();
        fault.Hits.ShouldBe(1);
        await using var db = CreateContext(connection);
        (await db.AgentTasks.SingleAsync(t => t.Id == task.Id)).Status.ShouldBe(AgentTaskStatus.Failed);
        (await db.SessionQueuedMessages.AnyAsync(m => m.SourceTaskId == task.Id)).ShouldBeFalse();
        var failed = await db.AgentTaskEvents.SingleAsync(e => e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.Failed);
        var note = (await db.AgentTaskLandNotifications.AsNoTracking().Where(n => n.TaskId == task.Id).ToListAsync())
            .ShouldHaveSingleItem("the Failed save must own the caller note after dispatch");
        note.SourceEventId.ShouldBe(failed.Id);
        note.Kind.ShouldBe(LandNotificationKind.DeliveryFailure);
        note.Body.ShouldContain("Unsafe cleanup approval");
        await ScanAsync(connection, caller);
        await ScanAsync(connection);
        (await db.SessionQueuedMessages.SingleAsync(m => m.SourceTaskId == task.Id)).SourceLandNotificationId.ShouldBe(note.Id);
        (await db.AgentTaskLandNotifications.SingleAsync(n => n.Id == note.Id)).State.ShouldBe(LandNotificationState.Confirmed);
    }

    private sealed class RejectQueueInsert : SaveChangesInterceptor
    {
        public int Hits { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData data, InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (data.Context!.ChangeTracker.Entries<SessionQueuedMessage>().Any(e => e.State == EntityState.Added))
            {
                Hits++;
                throw new IOException("Lost caller queue insert");
            }
            return ValueTask.FromResult(result);
        }
    }

    [Test]
    [Arguments(AgentTaskStatus.Canceled)]
    [Arguments(AgentTaskStatus.Succeeded)]
    public async Task Two_servers_commit_one_end(AgentTaskStatus status)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var connection = schema.ConnectionString;
        var request = await SeedAsync(connection, workspace.Path, status, false);
        await using var db = CreateContext(connection);
        var pause = new PauseBeforeSave();
        var first = TaskCompletionCrashWorker.SettleAsync(request, connection, pause);
        await Task.WhenAny(first, pause.Ready.Task);
        if (first.IsCompleted)
        {
            await first;
            throw new InvalidOperationException("First server never reached its end save.");
        }
        var second = TaskCompletionCrashWorker.SettleAsync(request, connection);
        try
        {
            // The other server either commits its own end or waits for the first task lock.
            using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var pid = await pause.Ready.Task.WaitAsync(guard.Token);
            while (!second.IsCompleted && pid != 0 && !await db.Database.SqlQuery<bool>(
                $"SELECT EXISTS(SELECT 1 FROM pg_stat_activity WHERE {pid} = ANY(pg_blocking_pids(pid))) AS \"Value\"")
                .SingleAsync(guard.Token)) await Task.Yield();
            if (pid == 0) await Task.WhenAny(second, Task.Delay(Timeout.Infinite, guard.Token));
            guard.Token.ThrowIfCancellationRequested();
        }
        finally
        {
            pause.Release.TrySetResult();
            try { await Task.WhenAll(first, second); }
            catch (AgentTaskService.AlreadyFinishedException) when (status == AgentTaskStatus.Canceled && first.IsCompletedSuccessfully) { }
        }
        (await db.AgentTasks.SingleAsync(t => t.Id == request.Id)).Status.ShouldBe(status);
        var type = status == AgentTaskStatus.Canceled ? AgentTaskEventType.Canceled : AgentTaskEventType.Completed;
        (await db.AgentTaskEvents.CountAsync(e => e.AgentTaskId == request.Id && e.Type == type)).ShouldBe(1);
        (await db.AgentTaskLandNotifications.CountAsync(n => n.TaskId == request.Id)).ShouldBe(1);
        (await db.SessionQueuedMessages.CountAsync(m => m.SourceTaskId == request.Id)).ShouldBe(1);
    }

    private sealed class PauseBeforeSave : SaveChangesInterceptor
    {
        internal TaskCompletionSource<int> Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData data, InterceptionResult<int> result, CancellationToken ct = default)
        {
            var db = data.Context!;
            if (db.ChangeTracker.Entries<AgentTaskLandNotification>().Any(e => e.State == EntityState.Added))
            {
                Ready.TrySetResult(db.Database.CurrentTransaction is null ? 0
                    : ((Npgsql.NpgsqlConnection)db.Database.GetDbConnection()).ProcessID);
                await Release.Task.WaitAsync(ct);
            }
            return result;
        }
    }

    [Test]
    [Arguments(AgentTaskStatus.Failed, false)]
    [Arguments(AgentTaskStatus.Blocked, false)]
    [Arguments(AgentTaskStatus.Blocked, true)]
    public async Task Obsolete_end_is_closed_before_first_send(AgentTaskStatus status, bool alreadyQueued)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var connection = schema.ConnectionString;
        var request = await SeedAsync(connection, workspace.Path, status, false);
        await TaskCompletionCrashWorker.SettleAsync(request, connection, alreadyQueued ? null : new RejectQueueInsert());
        await using var db = CreateContext(connection);
        (await db.SessionQueuedMessages.AnyAsync(m => m.SourceTaskId == request.Id)).ShouldBe(alreadyQueued);
        if (status == AgentTaskStatus.Failed)
        {
            using var host = TaskCompletionCrashWorker.BuildHost(connection);
            await using var scope = host.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<AgentTaskService>().RetryAsync(request.Id, default);
            (await db.AgentTasks.SingleAsync(t => t.Id == request.Id)).Status.ShouldBe(AgentTaskStatus.Queued);
        }
        else
            await db.AgentTasks.Where(t => t.Id == request.Id).ExecuteUpdateAsync(u => u
                .SetProperty(t => t.Status, AgentTaskStatus.Working).SetProperty(t => t.CompletedAt, (DateTime?)null));

        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow.AddHours(1));
        using var logs = new CapturingLoggerProvider();
        if (!alreadyQueued) await ScanAsync(connection, clock: clock, logs: logs);
        await ScanAsync(connection, request.Caller, scan: false, logs: logs);
        await ScanAsync(connection, clock: clock);
        var closed = await db.AgentTaskLandNotifications.SingleAsync(n => n.TaskId == request.Id);
        closed.State.ShouldBe(LandNotificationState.NotRequired);
        closed.ConfirmedAt.ShouldBeNull();
        logs.Entries.Count(entry => entry.Level == LogLevel.Warning
            && Equals(entry["TaskId"], request.Id) && Equals(entry["NotificationId"], closed.Id)
            && Equals(entry["SourceEventId"], closed.SourceEventId)).ShouldBe(1);
        (await db.TranscriptEntries.AnyAsync(e => e.Kind == TranscriptKinds.UserPrompt
            && e.Text!.Contains(request.Report))).ShouldBeFalse();
        var rows = await db.SessionQueuedMessages.Where(m => m.SourceTaskId == request.Id).ToListAsync();
        rows.Count.ShouldBe(alreadyQueued ? 1 : 0);
        if (alreadyQueued)
        {
            rows[0].Status.ShouldBe(QueuedMessageStatus.Canceled);
            rows[0].DeliveryAttempts.ShouldBe(0);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Cancel_stop_allows_an_independent_task_writer(bool supersededReview)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var connection = schema.ConnectionString;
        var request = await SeedAsync(connection, workspace.Path, AgentTaskStatus.Canceled, false);
        await using var db = CreateContext(connection);
        if (supersededReview)
        {
            var task = await db.AgentTasks.SingleAsync(t => t.Id == request.Id);
            var subject = new ReviewSubject { Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = "owner/repo", PrNumber = 1 };
            var run = new ReviewRun { Id = Guid.NewGuid(), SubjectId = subject.Id, Subject = subject,
                Status = ReviewRunStatus.Running, Stage = ReviewStage.Review };
            var node = new ReviewNodeExecution { Id = Guid.NewGuid(), RunId = run.Id, NodeId = "review",
                Iteration = 1, Kind = ReviewNodeKind.Agent, ItemKey = "group", Status = ReviewNodeStatus.Superseded };
            run.Nodes.Add(node);
            db.ReviewRuns.Add(run);
            task.ReviewerRunId = run.Id;
            task.ReviewerNodeId = node.Id;
            task.Role = AgentTaskRole.Review;
            task.DispatchedAt = (await db.AgentSessions.SingleAsync(s => s.Id == request.Session)).StartedAt;
            await db.SaveChangesAsync();
        }
        var stopper = new BlockingStopper();
        using var host = TaskCompletionCrashWorker.BuildHost(connection, stopper: stopper);
        await using var scope = host.Services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<AgentTaskService>();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var cancel = supersededReview
            ? service.RetireSupersededReviewTaskAsync(request.Id, guard.Token)
            : service.CancelAsync(request.Id, guard.Token);
        try
        {
            (await Task.WhenAny(cancel, stopper.Entered.Task)).ShouldBe(stopper.Entered.Task);
            await using var writer = await db.Database.BeginTransactionAsync(guard.Token);
            await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '500ms'", guard.Token);
            (await db.AgentTasks.Where(t => t.Id == request.Id).ExecuteUpdateAsync(u => u
                .SetProperty(t => t.Title, "Edited during stop")
                .SetProperty(t => t.ConcurrencyToken, Guid.NewGuid()), guard.Token)).ShouldBe(1);
            await writer.CommitAsync(guard.Token);
        }
        finally
        {
            stopper.Release.TrySetResult();
            await cancel;
        }
        var saved = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == request.Id);
        saved.Title.ShouldBe("Edited during stop");
        saved.Status.ShouldBe(AgentTaskStatus.Canceled);
        (await db.AgentTaskLandNotifications.CountAsync(n => n.TaskId == request.Id)).ShouldBe(1);
    }

    private sealed class BlockingStopper : IDelegateSessionStopper
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task KillAsync(Guid sessionId, CancellationToken ct)
        {
            Entered.TrySetResult();
            return Release.Task.WaitAsync(ct);
        }

        public async Task<bool> KillGenerationAsync(Guid sessionId, DateTime generation, SessionTerminationSource source, CancellationToken ct)
        {
            await KillAsync(sessionId, ct);
            return true;
        }
    }

    [Test]
    public async Task Cancel_save_after_stop_uses_normal_lock_budget_and_can_be_repeated()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var connection = schema.ConnectionString;
        var request = await SeedAsync(connection, workspace.Path, AgentTaskStatus.Canceled, false);
        var fault = new RejectCancelSave();
        using var host = TaskCompletionCrashWorker.BuildHost(connection, fault,
            stopper: new RecordingSessionStopper { StopsSessionsIn = connection });
        await using var scope = host.Services.CreateAsyncScope();
        await Should.ThrowAsync<IOException>(() =>
            scope.ServiceProvider.GetRequiredService<AgentTaskService>().CancelAsync(request.Id, default, request.Report));
        await using var db = CreateContext(connection);
        (await db.AgentSessions.SingleAsync(s => s.Id == request.Session)).Status.ShouldBe(SessionStatus.Stopped);
        (await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == request.Id)).Status.ShouldBe(AgentTaskStatus.Dispatched);
        (await db.AgentTaskLandNotifications.AnyAsync(n => n.TaskId == request.Id)).ShouldBeFalse();
        await TaskCompletionCrashWorker.SettleAsync(request, connection);
        (await db.AgentTaskEvents.CountAsync(e => e.AgentTaskId == request.Id && e.Type == AgentTaskEventType.Canceled)).ShouldBe(1);
        await AssertRecoveredAsync(request, connection);
        fault.TimeoutAtSave.ShouldBe(await db.Database.SqlQueryRaw<string>("SELECT current_setting('lock_timeout') AS \"Value\"").SingleAsync());
    }

    private sealed class RejectCancelSave : SaveChangesInterceptor
    {
        public string? TimeoutAtSave { get; private set; }
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData data, InterceptionResult<int> result, CancellationToken ct = default)
        {
            var db = data.Context!;
            if (!db.ChangeTracker.Entries<AgentTaskLandNotification>().Any(e => e.State == EntityState.Added))
                return result;
            TimeoutAtSave = await db.Database.SqlQueryRaw<string>("SELECT current_setting('lock_timeout') AS \"Value\"").SingleAsync(ct);
            throw new IOException("End save failed after stop");
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Conflict_change_preserves_the_busy_callers_report(bool resolvedByHelper)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var connection = schema.ConnectionString;
        var request = await SeedAsync(connection, workspace.Path, AgentTaskStatus.Succeeded, false);
        await EntryAsync(request.Caller, TranscriptKinds.UserPrompt, "Busy", connection);
        await using var db = CreateContext(connection);
        if (resolvedByHelper)
        {
            // Seed the merge-back result without running git. The report completed, but
            // the conflict blocked the task in that very save.
            var owner = await db.AgentTasks.SingleAsync(t => t.Id == request.Id);
            owner.Workspace = WorkspaceMode.Worktree;
            owner.Status = AgentTaskStatus.Blocked;
            owner.FailureReason = "Rebase onto master conflicted in 1 file(s).";
            owner.CompletedAt = DateTime.UtcNow;
            owner.Result = request.Report;
            var completed = new AgentTaskEvent { Id = Guid.NewGuid(), AgentTaskId = owner.Id,
                Type = AgentTaskEventType.Completed, At = owner.CompletedAt.Value };
            db.AgentTaskEvents.AddRange(completed, new AgentTaskEvent { Id = Guid.NewGuid(), AgentTaskId = owner.Id,
                Type = AgentTaskEventType.Conflicted, At = completed.At, Detail = "Conflicts: file" });
            var settings = new DelegationSettings { OutputDistillerEnabled = false };
            var body = DelegationReportFormatter.BuildCompletionNote(owner, settings, request.Report, "merge conflict");
            db.AgentTaskLandNotifications.Add(TaskCompletionNotification.Create(owner, completed, request.Report,
                body, settings, DateTimeOffset.UtcNow, false));
            await db.SaveChangesAsync();
            await ScanAsync(connection);
        }
        else await TaskCompletionCrashWorker.SettleAsync(request, connection);
        var pending = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.SourceTaskId == request.Id);
        pending.Status.ShouldBe(QueuedMessageStatus.Pending);
        pending.DeliveryAttempts.ShouldBe(0);
        if (resolvedByHelper)
        {
            var (helper, session) = await SeedDispatchedTaskAsync(workspace.Path, request.Caller, t =>
            {
                t.Role = AgentTaskRole.Merge;
                t.ParentTaskId = t.RootTaskId = request.Id;
            }, connection);
            await EntryAsync(session, TranscriptKinds.UserPrompt, DelegationReportFormatter.TaskMarker(helper.Id), connection);
            await EntryAsync(session, TranscriptKinds.AssistantText,
                "Merged the file.\n" + DelegationReportFormatter.ReportToken(helper.Id, "done"), connection);
            await EntryAsync(session, TranscriptKinds.TurnEnd, null, connection);
            await TaskCompletionCrashWorker.SettleAsync(request with { Id = helper.Id, Session = session }, connection);
            (await db.AgentTaskLandNotifications.SingleAsync(n => n.TaskId == helper.Id)).Body
                .ShouldContain($"Task {DelegationReportFormatter.Short(request.Id)} succeeded. Conflict resolved by merge task");
        }
        else
        {
            // Land conflicts are later than the Completed event. Land writes its own notice.
            var owner = await db.AgentTasks.SingleAsync(t => t.Id == request.Id);
            owner.Status = AgentTaskStatus.Blocked;
            owner.FailureReason = "Landing rebase conflicted.";
            var land = new AgentTaskLandRequest { Id = Guid.NewGuid(), TaskId = owner.Id, IsPending = true,
                State = LandRequestState.NeedsResolution, ParentSessionId = request.Caller, ReplyTo = AgentTaskReplyTo.Session };
            var conflict = new AgentTaskEvent { Id = Guid.NewGuid(), AgentTaskId = owner.Id, At = DateTime.UtcNow,
                Type = AgentTaskEventType.Conflicted, Detail = owner.FailureReason, LandRequestId = land.Id };
            db.AgentTaskLandRequests.Add(land);
            db.AgentTaskEvents.Add(conflict);
            db.AgentTaskLandNotifications.Add(LandNotificationPayload.Create(land, conflict, LandNotificationKind.Conflict));
            await db.SaveChangesAsync();
        }
        (await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == request.Id)).Status.ShouldBe(
            resolvedByHelper ? AgentTaskStatus.Succeeded : AgentTaskStatus.Blocked);
        await ScanAsync(connection);
        if (!resolvedByHelper)
            await AssertPendingAfterEightDaysAsync(connection, pending);
        await EntryAsync(request.Caller, TranscriptKinds.TurnEnd, null, connection);
        // Two conversations for the separate land notice. The helper can batch with the owner.
        await ScanAsync(connection, request.Caller);
        await ScanAsync(connection, request.Caller);
        await ScanAsync(connection);
        var note = await db.AgentTaskLandNotifications.AsNoTracking().SingleAsync(n => n.Id == pending.SourceLandNotificationId);
        note.State.ShouldBe(LandNotificationState.Confirmed);
        var prompts = await db.TranscriptEntries.Where(e => e.AgentSessionId == request.Caller
            && e.Kind == TranscriptKinds.UserPrompt).ToListAsync();
        prompts.Single(e => e.Text!.Contains(request.Report)).Sequence.ShouldBe(note.ConfirmingPromptSequence!.Value);
        prompts.ShouldContain(e => e.Text!.Contains(resolvedByHelper ? "Conflict resolved by merge task" : "Landing rebase conflicted."));
    }

    [Test]
    [Arguments("two live")]
    [Arguments("only obsolete")]
    [Arguments("send now")]
    [Arguments("scan")]
    [Arguments("two servers")]
    [Arguments("busy")]
    [Arguments("spill head")]
    [Arguments("spill second")]
    [Arguments("spill head remote")]
    [Arguments("spill second remote")]
    [Arguments("spill second remote at claim")]
    public async Task Retirement_preserves_the_live_run(string scenario)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var connection = schema.ConnectionString;
        await using var db = CreateContext(connection);
        var caller = await SeedSessionAsync(workspace.Path, connection);
        var second = scenario.Contains("second");
        var spill = scenario.StartsWith("spill") || scenario == "only obsolete";
        var remote = scenario.Contains("remote");
        var late = scenario.EndsWith("at claim");
        var live = new List<TaskCompletionCrashWorker.Request>();
        Guid? root = null;

        async Task<TaskCompletionCrashWorker.Request> AddAsync(AgentTaskStatus status)
        {
            var request = await SeedAsync(connection, workspace.Path, status, false, parent: caller, root: root);
            root ??= request.Id;
            await TaskCompletionCrashWorker.SettleAsync(request, connection);
            return request;
        }

        if (second) live.Add(await AddAsync(AgentTaskStatus.Succeeded));
        var old = await AddAsync(AgentTaskStatus.Blocked);
        if (!second && scenario != "only obsolete") live.Add(await AddAsync(AgentTaskStatus.Succeeded));
        if (scenario == "two live") live.Add(await AddAsync(AgentTaskStatus.Succeeded));
        if (remote)
            await db.AgentSessions.Where(s => s.Id == caller).ExecuteUpdateAsync(u => u
                .SetProperty(s => s.RunnerId, "server2").SetProperty(s => s.RunnerStoreId, Guid.NewGuid())
                .SetProperty(s => s.RunnerCwd, "/runner"));
        if (spill)
        {
            var padding = new string('x', 1100);
            await db.SessionQueuedMessages.Where(m => m.SourceTaskId == old.Id)
                .ExecuteUpdateAsync(u => u.SetProperty(m => m.Body, m => m.Body + padding));
        }
        var rows = await db.SessionQueuedMessages.AsNoTracking().Where(m => m.AgentSessionId == caller)
            .OrderBy(m => m.Sequence).ToListAsync();
        rows.Count.ShouldBe(live.Count + 1);
        rows.Select(m => m.ConversationKey).Distinct().Single().ShouldBe(TaskCompletionNotification.ConversationKey(root!.Value));
        var obsolete = rows[second ? 1 : 0];
        obsolete.SourceTaskId.ShouldBe(old.Id);
        if (spill)
        {
            rows.Sum(m => m.Body.Length).ShouldBeLessThan(3000);
            obsolete.Body.Length.ShouldBeGreaterThan(1024);
        }

        Task ReopenAsync() => db.AgentTasks.Where(t => t.Id == old.Id).ExecuteUpdateAsync(u => u
            .SetProperty(t => t.Status, AgentTaskStatus.Working).SetProperty(t => t.CompletedAt, (DateTime?)null));
        if (!late) await ReopenAsync();
        var bothReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrivals = 0;
        async Task MeetAsync()
        {
            if (Interlocked.Increment(ref arrivals) == 2) bothReady.SetResult();
            await bothReady.Task.WaitAsync(TimeSpan.FromSeconds(15));
        }

        IInterceptor? observer = scenario switch
        {
            "busy" => new AfterRetirement(() => EntryAsync(caller, TranscriptKinds.UserPrompt, "Busy", connection)),
            "two servers" => new BeforeClaim(MeetAsync),
            _ when late => new BeforeClaim(ReopenAsync),
            _ => null,
        };
        using var host = TaskCompletionCrashWorker.BuildHost(connection, observer);
        await host.StartAsync();
        await RegisterCallerAsync(host, caller, connection);
        var queue = host.Services.GetRequiredService<SessionMessageQueueService>();
        if (scenario is "send now" or "scan")
        {
            if (scenario == "send now") await queue.SendNowAsync(caller, obsolete.Id, default);
            else
            {
                await using var scope = host.Services.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<AgentTaskLandNotificationService>()
                    .ReconcileAsync(obsolete.SourceLandNotificationId!.Value, default);
            }
            var wake = host.Services.GetRequiredService<CompletionNoteFlushQueue>().ShouldBeOfType<ObservedWakes>();
            wake.Session.ShouldBe(caller);
            await queue.FlushSessionAsync(wake.Session!.Value, default);
        }
        else if (scenario == "two servers")
        {
            using var other = TaskCompletionCrashWorker.BuildHost(connection, new BeforeClaim(MeetAsync));
            await other.StartAsync();
            await RegisterCallerAsync(other, caller, connection);
            var peer = other.Services.GetRequiredService<SessionMessageQueueService>();
            await Task.WhenAll(queue.FlushSessionAsync(caller, default), peer.FlushSessionAsync(caller, default));
            await other.StopAsync();
            arrivals.ShouldBe(2);
        }
        else await queue.FlushSessionAsync(caller, default);
        if (scenario == "busy")
        {
            var waiting = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.SourceTaskId == live[0].Id);
            waiting.Status.ShouldBe(QueuedMessageStatus.Pending);
            waiting.DeliveryAttempts.ShouldBe(0);
            (await db.TranscriptEntries.AnyAsync(e => e.AgentSessionId == caller && e.Text == "Busy")).ShouldBeTrue();
            await EntryAsync(caller, TranscriptKinds.TurnEnd, null, connection);
            await queue.OnTurnEndAsync(caller, default);
        }
        host.Services.GetRequiredService<RemoteSpillCourier>().IsStaged(caller).ShouldBeFalse();
        await host.StopAsync();

        var saved = await db.SessionQueuedMessages.Where(m => m.AgentSessionId == caller).ToListAsync();
        foreach (var row in saved)
        {
            row.RemoteSpillBody.ShouldBeNull();
            row.RemoteSpillRelativePath.ShouldBeNull();
            File.Exists(TypedBodySpill.InboxAbsolutePath(workspace.Path, row.Id.ToString("D"))).ShouldBeFalse();
            if (row.Id == obsolete.Id)
            {
                row.Status.ShouldBe(QueuedMessageStatus.Canceled);
                row.DeliveryAttempts.ShouldBe(0);
            }
            else row.DeliveryAttempts.ShouldBe(1);
        }
        var prompts = await db.TranscriptEntries.Where(e => e.AgentSessionId == caller
            && e.Kind == TranscriptKinds.UserPrompt && e.Text != "Start the delegate." && e.Text != "Busy").ToListAsync();
        prompts.Count.ShouldBe(live.Count == 0 ? 0 : 1);
        if (live.Count == 0) return;
        var prompt = prompts.Single();
        prompt.Text!.ShouldNotContain(old.Report);
        await ScanAsync(connection);
        foreach (var current in live)
        {
            prompt.Text!.ShouldContain(current.Report);
            if (live.Count == 1) prompt.Text.ShouldBe(rows.Single(m => m.SourceTaskId == current.Id).Body);
            var note = await db.AgentTaskLandNotifications.SingleAsync(n => n.TaskId == current.Id);
            note.State.ShouldBe(LandNotificationState.Confirmed);
            note.ConfirmingPromptSequence.ShouldBe(prompt.Sequence);
        }
    }

    internal sealed class ObservedWakes : CompletionNoteFlushQueue
    {
        public Guid? Session { get; private set; }
        public override bool TryEnqueue(Guid sessionId)
        {
            Session = sessionId;
            return base.TryEnqueue(sessionId);
        }
    }

    private sealed class BeforeClaim(Func<Task> before) : DbCommandInterceptor
    {
        private int _entered;
        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData data, InterceptionResult<DbDataReader> result, CancellationToken ct = default)
        {
            if (command.CommandText.Contains("AgentTasks") && command.CommandText.Contains("FOR UPDATE")
                && Interlocked.Exchange(ref _entered, 1) == 0)
                await before();
            return result;
        }
    }

    private sealed class AfterRetirement(Func<Task> after) : DbTransactionInterceptor
    {
        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData data,
            CancellationToken ct = default) =>
            data.Context!.ChangeTracker.Entries<SessionQueuedMessage>().Any(m => m.Entity.Status == QueuedMessageStatus.Canceled)
                ? after() : Task.CompletedTask;
    }

    private static async Task<TaskCompletionCrashWorker.Request> SeedAsync(
        string connection, string cwd, AgentTaskStatus status, bool profiled, bool mirror = false, Guid? parent = null, Guid? root = null)
    {
        var caller = parent ?? await SeedSessionAsync(cwd, connection);
        var (task, session) = await SeedDispatchedTaskAsync(cwd, caller, t =>
        {
            if (root.HasValue) t.RootTaskId = root.Value;
            if (mirror)
            {
                t.Workspace = WorkspaceMode.Worktree;
                t.RunnerId = "fixture";
                t.RemoteWorktreePath = cwd;
            }
            if (!profiled) return;
            t.VerificationProfileVersion = 1;
            t.VerificationRound = VerificationRound.Final;
        }, connection);
        await EntryAsync(caller, TranscriptKinds.UserPrompt, "Start the delegate.", connection);
        await EntryAsync(caller, TranscriptKinds.TurnEnd, null, connection);
        var report = $"Outcome for {task.Id:D}";
        if (status != AgentTaskStatus.Canceled)
        {
            var verdict = status == AgentTaskStatus.Succeeded ? "done" : status.ToString().ToLowerInvariant();
            await EntryAsync(session, TranscriptKinds.UserPrompt, DelegationReportFormatter.TaskMarker(task.Id), connection);
            await EntryAsync(session, TranscriptKinds.AssistantText,
                report + "\n" + DelegationReportFormatter.ReportToken(task.Id, verdict), connection);
            await EntryAsync(session, TranscriptKinds.TurnEnd, null, connection);
        }
        return new(task.Id, session, caller, status, report, Path.Combine(cwd, "committed"));
    }

    private static Task EntryAsync(Guid session, string kind, string? text, string connection) =>
        BridgeQueueHarness.InsertEntryAsync(session, kind, text, stopReason: kind == TranscriptKinds.TurnEnd ? "end_turn" : null,
            timestamp: DateTime.UtcNow, connectionString: connection);

    private static async Task AssertRecoveredAsync(TaskCompletionCrashWorker.Request request, string connection)
    {
        await using var db = CreateContext(connection);
        var task = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == request.Id);
        task.Status.ShouldBe(request.Status);
        var committed = (await db.AgentTaskLandNotifications.AsNoTracking()
            .Where(n => n.TaskId == request.Id).ToListAsync()).ShouldHaveSingleItem("the end must commit its own caller note");
        var source = await db.AgentTaskEvents.SingleAsync(e => e.Id == committed.SourceEventId);
        source.AgentTaskId.ShouldBe(task.Id);
        source.Type.ShouldBe(request.Status switch
        {
            AgentTaskStatus.Canceled => AgentTaskEventType.Canceled,
            AgentTaskStatus.Blocked => AgentTaskEventType.Blocked,
            AgentTaskStatus.Failed => AgentTaskEventType.Failed,
            _ => AgentTaskEventType.Completed,
        });
        source.At.ShouldBe(task.CompletedAt.ShouldNotBeNull());
        committed.Body.ShouldContain(request.Report);
        if (task.RunnerId is not null)
        {
            // A dead producer cannot finish inspection. The backstop becomes eligible on its saved deadline.
            committed.NextAttemptAt.ShouldBeGreaterThan(committed.CreatedAt);
            await ScanAsync(connection, clock: new FakeTimeProvider(new DateTimeOffset(committed.NextAttemptAt)));
        }
        else await ScanAsync(connection);
        (await db.SessionQueuedMessages.CountAsync(m => m.SourceLandNotificationId == committed.Id)).ShouldBe(1);
        await ScanAsync(connection, request.Caller);
        var unmarked = await db.AgentTaskLandNotifications.AsNoTracking().SingleAsync(n => n.Id == committed.Id);
        unmarked.ConfirmedAt.ShouldBeNull();
        unmarked.CompletionDeliveryJson.ShouldNotBeNull();
        var prompt = await db.TranscriptEntries.SingleAsync(e => e.AgentSessionId == request.Caller
            && e.Kind == TranscriptKinds.UserPrompt && e.Text!.Contains(request.Report));

        // Lost acknowledgement. Fresh hosts must use the saved wire text and caller transcript.
        await ScanAsync(connection, request.Caller);
        var confirmed = await db.AgentTaskLandNotifications.SingleAsync(n => n.TaskId == request.Id);
        confirmed.State.ShouldBe(LandNotificationState.Confirmed);
        confirmed.ConfirmingPromptSequence.ShouldBe(prompt.Sequence);
        var queued = await db.SessionQueuedMessages.SingleAsync(m => m.SourceTaskId == request.Id);
        queued.SourceLandNotificationId.ShouldBe(confirmed.Id);
        queued.DeliveryAttempts.ShouldBe(1);
        prompt.Text.ShouldBe(queued.Body);
        (await db.TranscriptEntries.CountAsync(e => e.AgentSessionId == request.Caller
            && e.Kind == TranscriptKinds.UserPrompt && e.Text!.Contains(request.Report))).ShouldBe(1);
    }

    internal static async Task ScanAsync(string connection, Guid? flush = null, TimeProvider? clock = null, bool scan = true,
        CapturingLoggerProvider? logs = null)
    {
        using var host = TaskCompletionCrashWorker.BuildHost(connection, clock: clock);
        if (logs is not null) host.Services.GetRequiredService<ILoggerFactory>().AddProvider(logs);
        await host.StartAsync();
        if (flush is Guid caller) await RegisterCallerAsync(host, caller, connection);
        using var scanner = new AgentTaskLandNotificationHostedService(
            host.Services.GetRequiredService<IServiceScopeFactory>(), NullLogger<AgentTaskLandNotificationHostedService>.Instance);
        if (scan) await scanner.ScanLandNotificationsOnceAsync(default);
        if (flush is Guid id)
            await host.Services.GetRequiredService<SessionMessageQueueService>().FlushSessionAsync(id, default);
        await host.StopAsync();
    }

    private static async Task RegisterCallerAsync(IHost host, Guid caller, string connection)
    {
        var adapter = new FakeAgentProtocolAdapter
        {
            OnSubmitted = async body =>
            {
                await EntryAsync(caller, TranscriptKinds.UserPrompt, body, connection);
                await EntryAsync(caller, TranscriptKinds.TurnEnd, null, connection);
            },
        };
        await adapter.EnableClaudeDialogObservationAsync(connection, caller);
        host.Services.GetRequiredService<AgentSessionRuntime>().Register(caller, adapter);
    }
}

// Same isolated server graph on both sides of a real process death. The parent owns PostgreSQL.
internal static class TaskCompletionCrashWorker
{
    internal const string Marker = "ANTIPHON_C2865_CRASH_WORKER";
    internal const string Database = "ANTIPHON_C2865_TEST_CONNECTION";
    internal sealed record Request(Guid Id, Guid Session, Guid Caller, AgentTaskStatus Status, string Report, string Ready);

    internal static Task RunAsync(string payload)
    {
        var request = JsonSerializer.Deserialize<Request>(payload)!;
        var root = Directory.GetParent(request.Ready)!;
        if (root.Parent?.FullName != Path.TrimEndingDirectorySeparator(Path.GetTempPath())
            || !root.Name.StartsWith("antiphon-reply-test", StringComparison.Ordinal)
            || Path.GetFileName(request.Ready) != "committed")
            throw new InvalidOperationException("Unowned settlement marker.");
        return SettleAsync(request, Environment.GetEnvironmentVariable(Database)!, new Cut(request));
    }

    private sealed class Cut(Request request) : SaveChangesInterceptor, IDbTransactionInterceptor
    {
        public override async ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.Database.CurrentTransaction is null) await ObserveAsync(eventData.Context, cancellationToken);
            return result;
        }

        public Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData data, CancellationToken ct = default) =>
            ObserveAsync(data.Context!, ct);

        private async Task ObserveAsync(DbContext context, CancellationToken cancellationToken)
        {
            if (context.ChangeTracker.Entries<AgentTask>()
                .Any(t => t.Entity.Id == request.Id && t.Entity.Status == request.Status))
            {
                await File.WriteAllTextAsync(request.Ready, JsonSerializer.Serialize(
                    new { cut = request.Status.ToString(), worker = Environment.ProcessId }), cancellationToken);
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
        }
    }

    internal static async Task SettleAsync(Request request, string connection, IInterceptor? observer = null)
    {
        using var host = BuildHost(connection, observer);
        await host.StartAsync();
        await using var scope = host.Services.CreateAsyncScope();
        if (request.Status == AgentTaskStatus.Canceled)
            await scope.ServiceProvider.GetRequiredService<AgentTaskService>().CancelAsync(request.Id, default, request.Report);
        else
            await scope.ServiceProvider.GetRequiredService<AgentTaskReplyService>().OnTurnEndAsync(request.Session, default);
        await host.StopAsync();
    }

    internal static IHost BuildHost(string connection, IInterceptor? observer = null, TimeProvider? clock = null,
        IDelegateSessionStopper? stopper = null) =>
        new HostBuilder().ConfigureServices(services =>
        {
            services.AddDbContext<AppDbContext>(o =>
            {
                o.UseNpgsql(connection);
                if (observer != null) o.AddInterceptors(observer);
            });
            services.AddSingleton(clock ?? TimeProvider.System);
            services.AddSingleton<IEventBus, MockEventBus>();
            services.AddSingleton(Options.Create(new DelegationSettings { CommitOnSettle = false, OutputDistillerEnabled = false }));
            services.AddSingleton(Options.Create(new AgentSessionSettings()));
            services.AddSingleton(Options.Create(new ChannelBridgeSettings()));
            services.AddSingleton(Options.Create(new SupervisionSettings()));
            services.AddSingleton<IDelegateSessionStopper>(stopper ?? new RecordingSessionStopper());
            services.AddSingleton<DelegationWorkspaceResolver>();
            services.AddScoped<IAgentSessionRuntimeStore, AgentSessionRuntimeStore>();
            services.AddSingleton<AgentSessionRuntime>();
            services.AddScoped<ISessionMessageQueueStore, SessionMessageQueueStore>();
            services.AddSingleton<RemoteSpillCourier>();
            services.AddSingleton<CompletionNoteFlushQueue, TaskCompletionRestartTests.ObservedWakes>();
            services.AddSingleton<SessionMessageQueueService>();
            services.AddScoped<IAgentTaskStore, AgentTaskStore>();
            services.AddScoped<AgentTaskService>();
            services.AddScoped<IAgentTaskReplyStore, AgentTaskReplyStore>();
            services.AddSingleton<AgentTaskReplyService>();
            services.AddGitWorkspaceService();
        }).Build();
}
