using Antiphon.Server.Application.Dtos;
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
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0478 post-land delivery. These tests only start git, so they share the 2–4 wide git lane;
/// the two land-crash cuts that start a <see cref="PostLandMutationDeliveryWorker"/> child are in
/// <see cref="PostLandMutationDeliveryWorkerTests"/> on the 1-wide process lane. (One at a time,
/// this class took 1,484 s of the rc-2026-11-04 run as all-group-11.)
/// </summary>
[Category("Integration")]
[ParallelLimiter<GitProcessSpawnLimit>]
public sealed partial class PostLandMutationDeliveryTests
{
    [Test]
    public async Task C478_V09a_LandProducerToCaller()
    {
        await using var land = new LandingSafetyHarness();
        await land.InitializeAsync();
        await using var bridge = await CreateBridgeAsync(new()
        {
            AlwaysOn = false, ConnectionString = land.Schema.ConnectionString,
        });
        land.Messages = bridge.Queue;
        await using (var db = land.CreateContext())
        {
            var task = await db.AgentTasks.SingleAsync(t => t.Id == land.Fixture.TaskId);
            task.ParentSessionId = bridge.SessionId;
            task.ReplyTo = AgentTaskReplyTo.Session;
            await db.SaveChangesAsync();
        }
        await land.AddSourceAsync();
        await land.RunAsync();
        await using var observer = land.CreateContext();
        var note = await observer.AgentTaskLandNotifications.SingleAsync(n =>
            n.TaskId == land.Fixture.TaskId && n.Kind == LandNotificationKind.Outcome);
        note.Body.ShouldContain("publication=");
        note.Body.ShouldContain(land.Fixture.TaskId.ToString("N"));
        note.LandingOperationId.ShouldNotBeNull();
        (await observer.AgentTaskLandings.SingleAsync(o => o.Id == note.LandingOperationId)).VerifiedSourceSha.ShouldNotBeNull();
        await ConfirmLandReceiptAsync(land.Schema.ConnectionString, bridge, note, busy: false);
    }

    [Test]
    public async Task C478_V09b_AcceptedTaskToWorker()
    {
        await using var world = await PostLandMutationWorld.CreateAsync();
        var capture = new MutationDispatchTestsCapture();
        await using var bridge = await CreateBridgeAsync(DispatchOptions(world, capture));
        await using (var db = world.Host.CreateContext())
        {
            var task = await db.AgentTasks.SingleAsync(t => t.Id == world.TaskId);
            task.Status = AgentTaskStatus.Queued;
            task.AgentId = null;
            task.AgentSessionId = null;
            task.AgentKind = AgentKind.Raw;
            await db.SaveChangesAsync();
        }
        var (sessionId, queued, adapter) = await DispatchWorkerBriefAsync(world, bridge, capture);
        await ConfirmQueuedReceiptAsync(world.Host.Schema.ConnectionString, bridge, queued, sessionId, busy: false,
            adapter: adapter);
    }

    [Test]
    public async Task C478_V09c_SettledMutationToCaller()
    {
        await using var world = await PostLandMutationWorld.CreateAsync();
        await using var bridge = await CreateBridgeAsync(new()
        {
            AlwaysOn = false, ConnectionString = world.Host.Schema.ConnectionString,
            ConfigureServices = services =>
            {
                services.AddSingleton<IDelegateSessionStopper, RecordingSessionStopper>();
                services.AddDelegationWorktreeGraph(new GitSettings { WorktreeBasePath = Path.Combine(world.Host.Fixture.Root, "trees") });
                services.AddSingleton<ILandingGit>(world.Host.Fixture.Git);
            },
        });
        var worker = Guid.NewGuid();
        var report = "Mutation complete.\n--- next stage ---\nnext: none\n"
            + DelegationReportFormatter.ReportToken(world.TaskId, "done");
        await using (var db = world.Host.CreateContext())
        {
            var task = await db.AgentTasks.SingleAsync(t => t.Id == world.TaskId);
            db.AgentSessions.Add(new AgentSession
            {
                Id = worker, Status = SessionStatus.Running, Cwd = task.WorktreePath!,
                AgentKind = AgentKind.Raw, StartedAt = DateTime.UtcNow, CreatedAt = DateTime.UtcNow,
            });
            task.AgentSessionId = worker;
            task.Status = AgentTaskStatus.Working;
            task.ParentSessionId = bridge.SessionId;
            task.ReplyTo = AgentTaskReplyTo.Session;
            var seq = 1L;
            db.TranscriptEntries.Add(new TranscriptEntry
            {
                Id = Guid.NewGuid(), AgentSessionId = worker, Sequence = seq++,
                Kind = TranscriptKinds.UserPrompt, Text = DelegationReportFormatter.TaskMarker(world.TaskId),
                CreatedAt = DateTime.UtcNow, Timestamp = DateTime.UtcNow,
            });
            db.TranscriptEntries.Add(new TranscriptEntry
            {
                Id = Guid.NewGuid(), AgentSessionId = worker, Sequence = seq++,
                Kind = TranscriptKinds.AssistantText, Text = report,
                CreatedAt = DateTime.UtcNow, Timestamp = DateTime.UtcNow,
            });
            db.TranscriptEntries.Add(new TranscriptEntry
            {
                Id = Guid.NewGuid(), AgentSessionId = worker, Sequence = seq,
                Kind = TranscriptKinds.TurnEnd, Text = null, StopReason = TranscriptKinds.StopReasons.EndTurn,
                CreatedAt = DateTime.UtcNow, Timestamp = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }
        var replies = new AgentTaskReplyService(
            bridge.Provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new DelegationSettings()),
            bridge.EventBus, TimeProvider.System, NullLogger<AgentTaskReplyService>.Instance);
        await replies.OnTurnEndAsync(worker, default);
        await using var observer = world.Host.CreateContext();
        var settled = await observer.AgentTasks.SingleAsync(t => t.Id == world.TaskId);
        settled.Status.ShouldBe(AgentTaskStatus.Succeeded, settled.FailureReason);
        settled.Result.ShouldNotBeNull();
        var queued = await observer.SessionQueuedMessages.SingleAsync(m =>
            m.AgentSessionId == bridge.SessionId && m.SourceTaskId == world.TaskId);
        queued.Body.ShouldContain("[task " + DelegationReportFormatter.Short(world.TaskId) + " done]");
        settled.Result.ShouldContain("Mutation complete");
        await ConfirmQueuedReceiptAsync(world.Host.Schema.ConnectionString, bridge, queued, bridge.SessionId, busy: false);
    }

    [Test]
    [Arguments("before-enqueue", true)]
    [Arguments("before-enqueue", false)]
    [Arguments("queue-inserted", true)]
    [Arguments("queue-inserted", false)]
    [Arguments("lost-wakeup", true)]
    [Arguments("lost-wakeup", false)]
    [Arguments("receipt-before-save", true)]
    [Arguments("receipt-before-save", false)]
    [Arguments("after-receipt", true)]
    [Arguments("after-receipt", false)]
    // publication-commit and post-submit-process start a worker child: PostLandMutationDeliveryWorkerTests.
    public async Task C478_V09a_LandCrashMatrix(string cut, bool busy) =>
        await LandCrashAsync(cut, busy);

    [Test]
    [Arguments("before-submit", true)]
    [Arguments("before-submit", false)]
    [Arguments("after-prompt", true)]
    [Arguments("after-prompt", false)]
    [Arguments("after-receipt", true)]
    [Arguments("after-receipt", false)]
    public async Task C478_V09b_WorkerCrashMatrix(string cut, bool busy) =>
        await WorkerCrashAsync(cut, busy);

    [Test]
    [Arguments("before-submit", true)]
    [Arguments("before-submit", false)]
    [Arguments("after-prompt", true)]
    [Arguments("after-prompt", false)]
    [Arguments("after-receipt", true)]
    [Arguments("after-receipt", false)]
    public async Task C478_V09c_SettlementCrashMatrix(string cut, bool busy) =>
        await SettlementCrashAsync(cut, busy);

    // The CARD-0478 plan's mutation guards PC-134..PC-139, PC-144 and PC-145..PC-148 named separate
    // tests that ran exactly the matrix rows above, twice over. They are those rows now:
    //   PC-134 LandAtomic       = C478_V09a_LandCrashMatrix(queue-inserted, False)
    //   PC-135 LandEnqueue      = C478_V09a_LandCrashMatrix(before-enqueue, False)
    //   PC-136 LandQueueKey     = C478_V09a_LandCrashMatrix(queue-inserted, True)
    //   PC-137 LandWakeup       = C478_V09a_LandCrashMatrix(lost-wakeup, False)
    //   PC-138 LandBusy         = C478_V09a_LandCrashMatrix(lost-wakeup, True)
    //   PC-139 LandReceipt      = C478_V09a_LandCrashMatrix(after-receipt, False)
    //   PC-144 LandReceiptSave  = C478_V09a_LandCrashMatrix(receipt-before-save, False)
    //   PC-145 LaunchPersist    = C478_V09b_WorkerCrashMatrix(before-submit, False)
    //   PC-146 LaunchRecovery   = C478_V09b_WorkerCrashMatrix(before-submit, True)
    //   PC-147 LaunchReceipt    = C478_V09b_WorkerCrashMatrix(after-prompt, False)
    //   PC-148 LaunchGeneration = C478_V09b_WorkerCrashMatrix(after-receipt, True)
    [Test] public Task C478_G140_LandDestination() => LandWrongSessionAsync();
    [Test] public Task C478_G141_LandIdentity() => LandWrongIdentityAsync();
    [Test] public Task C478_G142_LandCompleteness() => LandPartialPromptAsync();
    [Test] public Task C478_G143_LandFreshness() => LandStalePromptAsync();
    [Test] public Task C478_G155_CompletionIdentity() => CompletionWrongIdentityAsync();
    [Test] public Task C478_G157_LandNotReport() => LandDoesNotSatisfyCompletionNoteAsync();
    [Test] public Task C478_G160_CompletionSession() => CompletionWrongSessionAsync();

    [Test]
    public async Task C478_G149_CompletionPersist()
    {
        var fault = new QueueInsertFault();
        await using var settled = await SettleMutationAsync(
            new() { ConfigureDbContext = o => o.AddInterceptors(fault) }, fault: fault);
        await using var observer = settled.World.Host.CreateContext();
        var task = await observer.AgentTasks.SingleAsync(t => t.Id == settled.World.TaskId);
        task.Status.ShouldBe(AgentTaskStatus.Succeeded, task.FailureReason);
        task.Result.ShouldContain("Mutation complete");
        task.Result.ShouldContain("--- next stage ---");
        task.SourceLandingOperationId.ShouldBe(settled.World.Operation);
        task.SourceLandingSha.ShouldBe(settled.World.Host.Fixture.SeedSha);
        task.NextStage.ShouldBe(PipelineHandoffKind.None);
        (await observer.SessionQueuedMessages.CountAsync(m => m.SourceTaskId == settled.World.TaskId)).ShouldBe(0);
        fault.Triggered.ShouldBeTrue();
    }

    [Test]
    public async Task C478_CompletionReplayAfterRetention()
    {
        await using var settled = await SettleMutationAsync();
        await using (var pending = settled.World.Host.CreateContext())
            await ConfirmQueuedReceiptAsync(settled.World.Host.Schema.ConnectionString, settled.Bridge,
                await pending.SessionQueuedMessages.SingleAsync(m => m.SourceTaskId == settled.World.TaskId),
                settled.Bridge.SessionId, busy: false);
        (await ScanCompletionAsync(settled)).State.ShouldBe(LandNotificationState.Confirmed);
        settled.Bridge.Adapter.SubmittedBodies.ShouldHaveSingleItem();
        await settled.Bridge.Provider.GetRequiredService<SessionRuntimeActionCoordinator>()
            .DrainPageAsync(settled.Bridge.SessionId, CancellationToken.None);
        await using (var db = settled.World.Host.CreateContext())
        {
            var queued = await db.SessionQueuedMessages.SingleAsync(m => m.SourceTaskId == settled.World.TaskId);
            queued.Status.ShouldBe(QueuedMessageStatus.Sent);
            queued.SentAt = DateTime.UtcNow.AddDays(-40);
            queued.CreatedAt = DateTime.UtcNow.AddDays(-40);
            queued.DeliveryAttempts.ShouldBe(1);
            await db.SaveChangesAsync();
            queued.Origin.ShouldBe(QueuedMessageOrigin.Delegation);
            queued.ChannelOutboundDeliveryId.ShouldBeNull();
            queued.ChannelReplySettledAt.ShouldBeNull();
            queued.ChannelReplyDiscoveryClosedAt.ShouldBeNull();
            var audit = Options.Create(new AuditSettings());
            var retention = new DataRetentionService(new DataRetentionStore(db, new EfUnitOfWork(db)), new EfUnitOfWork(db), Options.Create(new RetentionSettings()), audit, TimeProvider.System,
                NullLogger<DataRetentionService>.Instance, new AuditService(new AuditStore(db), new EfUnitOfWork(db), new EfSetBasedWriter(db), audit));
            await retention.PruneQueuedMessagesAsync(CancellationToken.None);
            (await db.SessionQueuedMessages.CountAsync(m => m.SourceTaskId == settled.World.TaskId)).ShouldBe(1);
            await StampDiscoveryClosedAsync(db, queued.Id);
            db.ChangeTracker.Clear();
            await retention.PruneQueuedMessagesAsync(CancellationToken.None);
        }

        await using (var observer = settled.World.Host.CreateContext())
        {
            (await observer.SessionQueuedMessages.CountAsync(m => m.SourceTaskId == settled.World.TaskId)).ShouldBe(0);
            (await AgentTaskCheckService.HasCompletionNoteAsync(new AgentTaskCheckStore(observer), settled.Bridge.SessionId,
                settled.World.TaskId, CancellationToken.None)).ShouldBeTrue();
            var task = await observer.AgentTasks.SingleAsync(t => t.Id == settled.World.TaskId);
            task.CompletionNoteQueuedAt.ShouldNotBeNull();
            task.CompletionNoteDigest.ShouldBe(DelegationNoteDigest.Compute(task.Result!));
        }

        var typed = settled.Bridge.Adapter.Inputs.Count;
        using var hosted = await StartCompletionRecoveryAsync(settled.Bridge);
        try
        {
            await UntilAsync(async () =>
            {
                await using var db = settled.World.Host.CreateContext();
                return (await db.AgentTasks.SingleAsync(t => t.Id == settled.World.TaskId))
                    .CompletionNoteQueuedAt is not null;
            }, "completion stamp should already exist before the scanner runs");
            (await ScanCompletionAsync(settled)).State.ShouldBe(LandNotificationState.Confirmed);
            await using var recovered = settled.World.Host.CreateContext();
            (await recovered.SessionQueuedMessages.CountAsync(m => m.SourceTaskId == settled.World.TaskId)).ShouldBe(0);
            (await AgentTaskCheckService.HasCompletionNoteAsync(new AgentTaskCheckStore(recovered), settled.Bridge.SessionId,
                settled.World.TaskId, CancellationToken.None)).ShouldBeTrue();
            settled.Bridge.Adapter.Inputs.Count.ShouldBe(typed);
        }
        finally
        {
            await hosted.StopAsync(CancellationToken.None);
            hosted.Dispose();
        }
    }

    [Test]
    public async Task C478_CompletionReplayAfterPartialEnqueueRetention()
    {
        var fault = new QueueWriteAfterInsertFault();
        await using var settled = await SettleMutationAsync(new() { ConfigureDbContext = o => o.AddInterceptors(fault) });
        fault.Triggered.ShouldBeTrue();
        SessionQueuedMessage pending;
        await using (var db = settled.World.Host.CreateContext())
        {
            pending = await db.SessionQueuedMessages.SingleAsync(m => m.SourceTaskId == settled.World.TaskId);
            var task = await db.AgentTasks.SingleAsync(t => t.Id == settled.World.TaskId);
            task.CompletionNoteQueuedAt.ShouldBeNull();
            task.CompletionNoteDigest.ShouldBeNull();
            pending.Status.ShouldBe(QueuedMessageStatus.Pending);
        }

        await ConfirmQueuedReceiptAsync(
            settled.World.Host.Schema.ConnectionString, settled.Bridge, pending,
            settled.Bridge.SessionId, busy: false, cut: "after-receipt");
        var note = await ScanCompletionAsync(settled);
        note.QueueMessageId.ShouldBe(pending.Id);
        note.State.ShouldBe(LandNotificationState.Confirmed);
        settled.Bridge.Adapter.SubmittedBodies.ShouldHaveSingleItem();

        await using (var db = settled.World.Host.CreateContext())
        {
            var sent = await db.SessionQueuedMessages.SingleAsync(m => m.SourceTaskId == settled.World.TaskId);
            sent.Status.ShouldBe(QueuedMessageStatus.Sent);
            sent.DeliveryVerdict.ShouldBeOneOf(DeliveryVerdict.Delivered, DeliveryVerdict.LateConfirmed);
            sent.SentAt = DateTime.UtcNow.AddDays(-40);
            sent.CreatedAt = DateTime.UtcNow.AddDays(-40);
            sent.DeliveryAttempts.ShouldBe(1);
            await db.SaveChangesAsync();
            sent.Origin.ShouldBe(QueuedMessageOrigin.Delegation);
            sent.ChannelOutboundDeliveryId.ShouldBeNull();
            sent.ChannelReplySettledAt.ShouldBeNull();
            sent.ChannelReplyDiscoveryClosedAt.ShouldBeNull();
            var audit = Options.Create(new AuditSettings());
            var retention = new DataRetentionService(new DataRetentionStore(db, new EfUnitOfWork(db)), new EfUnitOfWork(db), Options.Create(new RetentionSettings()), audit, TimeProvider.System,
                NullLogger<DataRetentionService>.Instance, new AuditService(new AuditStore(db), new EfUnitOfWork(db), new EfSetBasedWriter(db), audit));
            await retention.PruneQueuedMessagesAsync(CancellationToken.None);
            db.ChangeTracker.Clear();
            (await db.SessionQueuedMessages.AsNoTracking().CountAsync(m => m.SourceTaskId == settled.World.TaskId)).ShouldBe(1);
            var repaired = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == settled.World.TaskId);
            repaired.CompletionNoteQueuedAt.ShouldNotBeNull();
            repaired.CompletionNoteDigest.ShouldBe(DelegationNoteDigest.Compute(repaired.Result!));
            await StampDiscoveryClosedAsync(db, sent.Id);
            // Receipt catch-up leaves durable routing work. Retention must keep its evidence
            // until the fixture pumps that work, just as the production hosted driver does.
            var routingDebt = await db.SessionRuntimeActions.CountAsync(a =>
                a.AgentSessionId == settled.Bridge.SessionId);
            await settled.Bridge.Provider.GetRequiredService<SessionRuntimeActionCoordinator>()
                .DrainPageAsync(settled.Bridge.SessionId, CancellationToken.None);
            (await db.SessionRuntimeActions.CountAsync(a => a.AgentSessionId == settled.Bridge.SessionId))
                .ShouldBe(0, "complete receipt routing before pruning its queue evidence");
            Console.WriteLine($"C592_RETENTION routingDebtBefore={routingDebt}; routingDebtAfter=0");
            db.ChangeTracker.Clear();
            await retention.PruneQueuedMessagesAsync(CancellationToken.None);
        }

        await using (var observer = settled.World.Host.CreateContext())
        {
            (await observer.SessionQueuedMessages.CountAsync(m => m.SourceTaskId == settled.World.TaskId)).ShouldBe(0);
            var task = await observer.AgentTasks.SingleAsync(t => t.Id == settled.World.TaskId);
            task.CompletionNoteQueuedAt.ShouldNotBeNull();
            task.CompletionNoteDigest.ShouldBe(DelegationNoteDigest.Compute(task.Result!));
            (await AgentTaskCheckService.HasCompletionNoteAsync(new AgentTaskCheckStore(observer), settled.Bridge.SessionId,
                settled.World.TaskId, CancellationToken.None)).ShouldBeTrue();
        }

        var typed = settled.Bridge.Adapter.Inputs.Count;
        using var hosted = await StartCompletionRecoveryAsync(settled.Bridge);
        try
        {
            await UntilAsync(async () =>
            {
                await using var db = settled.World.Host.CreateContext();
                return (await db.AgentTasks.SingleAsync(t => t.Id == settled.World.TaskId))
                    .CompletionNoteQueuedAt is not null
                    && await db.SessionQueuedMessages.CountAsync(m => m.SourceTaskId == settled.World.TaskId) == 0;
            }, "partial-enqueue stamp repair must survive retention without a replayed queue row");
            (await ScanCompletionAsync(settled)).State.ShouldBe(LandNotificationState.Confirmed);
            await using var recovered = settled.World.Host.CreateContext();
            (await recovered.SessionQueuedMessages.CountAsync(m => m.SourceTaskId == settled.World.TaskId)).ShouldBe(0);
            (await AgentTaskCheckService.HasCompletionNoteAsync(new AgentTaskCheckStore(recovered), settled.Bridge.SessionId,
                settled.World.TaskId, CancellationToken.None)).ShouldBeTrue();
            settled.Bridge.Adapter.Inputs.Count.ShouldBe(typed);
        }
        finally
        {
            await hosted.StopAsync(CancellationToken.None);
            hosted.Dispose();
        }
    }

    [Test]
    public async Task C478_CompletionNoteInsertStampAtomicity()
    {
        var before = new QueueInsertFault();
        var fault = new QueueWriteAfterInsertFault();
        await using var settled = await SettleMutationAsync(
            new() { ConfigureDbContext = o => o.AddInterceptors(before, fault) }, fault: before);
        before.Triggered.ShouldBeTrue();
        await using var observer = settled.World.Host.CreateContext();
        var task = await observer.AgentTasks.SingleAsync(t => t.Id == settled.World.TaskId);
        task.Status.ShouldBe(AgentTaskStatus.Succeeded, task.FailureReason);
        var note = await observer.AgentTaskLandNotifications.SingleAsync(n => n.TaskId == task.Id);
        note.State.ShouldBe(LandNotificationState.RetryPending);
        note.QueueMessageId.ShouldBeNull();
        // Historical unkeyed inserts still commit the row and stamp in one transaction.
        // Fail after SaveChanges and require both writes to roll back before keyed recovery.
        await Should.ThrowAsync<InvalidOperationException>(() => settled.Bridge.Queue.EnqueueAsync(
            settled.Bridge.SessionId, note.Body, MessageSendMode.WhenIdle, default, QueuedMessageOrigin.Delegation,
            $"task:{task.RootTaskId:N}", task.Id, note.ContentDigest, deliverIfIdle: false));
        fault.Triggered.ShouldBeTrue();
        await observer.Entry(task).ReloadAsync();
        (await observer.SessionQueuedMessages.CountAsync(m => m.SourceTaskId == settled.World.TaskId)).ShouldBe(0);
        task.CompletionNoteQueuedAt.ShouldBeNull();
        task.CompletionNoteDigest.ShouldBeNull();
        await ScanCompletionAsync(settled);
        await observer.Entry(task).ReloadAsync();
        task.CompletionNoteQueuedAt.ShouldNotBeNull();
        task.CompletionNoteDigest.ShouldBe(note.ContentDigest);
        (await observer.SessionQueuedMessages.SingleAsync(m => m.SourceTaskId == task.Id)).SourceLandNotificationId.ShouldBe(note.Id);
    }

    [Test]
    public async Task C478_CompletionNoteScannerRepairsCanceledRow()
    {
        var probe = new CompletionScanProbe();
        var fault = new QueueWriteAfterInsertFault();
        await using var settled = await SettleMutationAsync(new()
        {
            ConfigureDbContext = o => o.AddInterceptors(fault),
            ConfigureServices = services => services.AddSingleton<LandDeliveryBoundary>(probe),
        });
        fault.Triggered.ShouldBeTrue();
        await using (var db = settled.World.Host.CreateContext())
        {
            var row = await db.SessionQueuedMessages.SingleAsync(m => m.SourceTaskId == settled.World.TaskId);
            var task = await db.AgentTasks.SingleAsync(t => t.Id == settled.World.TaskId);
            task.CompletionNoteQueuedAt.ShouldBeNull();
            task.CompletionNoteDigest.ShouldBeNull();
            row.Status = QueuedMessageStatus.Canceled;
            await db.SaveChangesAsync();
        }

        using var hosted = await StartCompletionRecoveryAsync(settled.Bridge);
        try
        {
            var note = await ScanCompletionAsync(settled);
            note.State.ShouldBe(LandNotificationState.Canceled);
            note.ConfirmedAt.ShouldBeNull();
            await UntilAsync(async () =>
            {
                await using var db = settled.World.Host.CreateContext();
                var task = await db.AgentTasks.SingleAsync(t => t.Id == settled.World.TaskId);
                return task.CompletionNoteQueuedAt is not null
                    && await db.SessionQueuedMessages.CountAsync(m => m.SourceTaskId == settled.World.TaskId) == 1;
            }, "scanner repair must stamp a canceled leftover without enqueueing a duplicate");
            await using var observer = settled.World.Host.CreateContext();
            (await observer.SessionQueuedMessages.CountAsync(m => m.SourceTaskId == settled.World.TaskId)).ShouldBe(1);
            var repaired = await observer.AgentTasks.SingleAsync(t => t.Id == settled.World.TaskId);
            repaired.CompletionNoteQueuedAt.ShouldNotBeNull();
            repaired.CompletionNoteDigest.ShouldBe(note.ContentDigest);
            settled.Bridge.Adapter.Inputs.ShouldBeEmpty();
            // The stored note owns the repair. Legacy recovery must never try another insert.
            probe.HitsFor(settled.World.TaskId).ShouldBe(0);
        }
        finally
        {
            await hosted.StopAsync(CancellationToken.None);
            hosted.Dispose();
        }
    }

    [Test]
    public async Task C478_CompletionNoteDuplicateSkipRepairsStamp()
    {
        var fault = new QueueWriteAfterInsertFault();
        await using var settled = await SettleMutationAsync(new() { ConfigureDbContext = o => o.AddInterceptors(fault) });
        fault.Triggered.ShouldBeTrue();
        SessionQueuedMessage queued;
        await using (var db = settled.World.Host.CreateContext())
        {
            queued = await db.SessionQueuedMessages.SingleAsync(m => m.SourceTaskId == settled.World.TaskId);
            var task = await db.AgentTasks.SingleAsync(t => t.Id == settled.World.TaskId);
            task.CompletionNoteQueuedAt.ShouldBeNull();
            task.CompletionNoteDigest.ShouldBeNull();
        }
        var note = await ScanCompletionAsync(settled);
        note.Id.ShouldBe(queued.SourceLandNotificationId.ShouldNotBeNull());
        note.QueueMessageId.ShouldBe(queued.Id);
        (await ScanCompletionAsync(settled)).QueueMessageId.ShouldBe(queued.Id);

        await using var observer = settled.World.Host.CreateContext();
        (await observer.SessionQueuedMessages.CountAsync(m => m.SourceTaskId == settled.World.TaskId)).ShouldBe(1);
        var repaired = await observer.AgentTasks.SingleAsync(t => t.Id == settled.World.TaskId);
        repaired.CompletionNoteQueuedAt.ShouldNotBeNull();
        repaired.CompletionNoteDigest.ShouldBe(queued.ContentDigest);
    }

    [Test]
    public async Task C478_G150_CompletionEnqueue()
    {
        var fault = new QueueInsertFault();
        await using var settled = await SettleMutationAsync(
            new() { ConfigureDbContext = o => o.AddInterceptors(fault) }, fault: fault);
        fault.Triggered.ShouldBeTrue();
        await using (var observer = settled.World.Host.CreateContext())
        {
            var task = await observer.AgentTasks.SingleAsync(t => t.Id == settled.World.TaskId);
            task.Status.ShouldBe(AgentTaskStatus.Succeeded, task.FailureReason);
            task.Result.ShouldContain("Mutation complete");
            (await observer.SessionQueuedMessages.CountAsync(m => m.SourceTaskId == settled.World.TaskId)).ShouldBe(0);
        }

        SessionQueuedMessage? queued = null;
        using (var hosted = await StartCompletionRecoveryAsync(settled.Bridge))
        {
            try
            {
                await ScanCompletionAsync(settled);
                await UntilAsync(async () =>
                {
                    await using var db = settled.World.Host.CreateContext();
                    queued = await db.SessionQueuedMessages.AsNoTracking()
                        .SingleOrDefaultAsync(m => m.SourceTaskId == settled.World.TaskId);
                    return queued is not null;
                }, "missing completion note was not recovered from the durable task");
            }
            finally
            {
                await hosted.StopAsync(CancellationToken.None);
            }
        }

        await ConfirmQueuedReceiptAsync(settled.World.Host.Schema.ConnectionString, settled.Bridge, queued!,
            settled.Bridge.SessionId, busy: false, cut: "after-receipt");
        (await ScanCompletionAsync(settled)).State.ShouldBe(LandNotificationState.Confirmed);
        settled.Bridge.Adapter.SubmittedBodies.ShouldHaveSingleItem();
        await using var recovered = settled.World.Host.CreateContext();
        (await recovered.SessionQueuedMessages.CountAsync(m => m.SourceTaskId == settled.World.TaskId
            && m.Status != QueuedMessageStatus.Canceled)).ShouldBe(1);
        (await recovered.AgentTasks.SingleAsync(t => t.Id == settled.World.TaskId)).Result
            .ShouldContain("Mutation complete");
    }

    [Test]
    public async Task C478_G151_CompletionQueueKey()
    {
        await using var settled = await SettleMutationAsync();
        await using var observer = settled.World.Host.CreateContext();
        var queued = await observer.SessionQueuedMessages.SingleAsync(m => m.SourceTaskId == settled.World.TaskId);
        await settled.Bridge.Queue.EnqueueAsync(settled.Bridge.SessionId, queued.Body, MessageSendMode.WhenIdle,
            CancellationToken.None, QueuedMessageOrigin.Delegation, queued.ConversationKey, settled.World.TaskId,
            queued.ContentDigest, queued.NoteHeader, deliverIfIdle: false);
        (await observer.SessionQueuedMessages.CountAsync(m => m.SourceTaskId == settled.World.TaskId)).ShouldBe(1);
        await ConfirmQueuedReceiptAsync(settled.World.Host.Schema.ConnectionString, settled.Bridge, queued,
            settled.Bridge.SessionId, busy: false, cut: "after-prompt");
    }

    [Test]
    public async Task C478_G152_CompletionWakeup()
    {
        await using var settled = await SettleMutationAsync();
        await using var observer = settled.World.Host.CreateContext();
        var queued = await observer.SessionQueuedMessages.SingleAsync(m => m.SourceTaskId == settled.World.TaskId);
        queued.Status.ShouldBe(QueuedMessageStatus.Pending);
        settled.Bridge.Adapter.Inputs.ShouldBeEmpty();

        using var hosted = await StartCompletionRecoveryAsync(settled.Bridge);
        try
        {
            await UntilAsync(() => Task.FromResult(settled.Bridge.Adapter.SubmittedBodies.Count > 0),
                "hosted completion scan did not flush the persisted idle note");
            await ConfirmQueuedReceiptAsync(settled.World.Host.Schema.ConnectionString, settled.Bridge, queued,
                settled.Bridge.SessionId, busy: false, cut: "after-receipt");
        }
        finally
        {
            await hosted.StopAsync(CancellationToken.None);
            hosted.Dispose();
        }
    }

    [Test]
    public async Task C478_G153_CompletionBusy()
    {
        await using var settled = await SettleMutationAsync();
        await using var observer = settled.World.Host.CreateContext();
        var queued = await observer.SessionQueuedMessages.SingleAsync(m => m.SourceTaskId == settled.World.TaskId);
        await ConfirmQueuedReceiptAsync(settled.World.Host.Schema.ConnectionString, settled.Bridge, queued,
            settled.Bridge.SessionId, busy: true, cut: "before-submit");
    }

    [Test]
    public async Task C478_G154_CompletionReceipt()
    {
        await using var settled = await SettleMutationAsync();
        await using var db = settled.World.Host.CreateContext();
        var queued = await db.SessionQueuedMessages.SingleAsync(m => m.SourceTaskId == settled.World.TaskId);
        StampParkedSentAttempt(queued);
        await db.SaveChangesAsync();
        (await db.AgentTasks.SingleAsync(t => t.Id == settled.World.TaskId)).Status.ShouldBe(AgentTaskStatus.Succeeded);
        (await db.TranscriptEntries.CountAsync(e => e.AgentSessionId == settled.Bridge.SessionId
            && e.Kind == TranscriptKinds.UserPrompt)).ShouldBe(0);
        var typed = settled.Bridge.Adapter.Inputs.Count;
        await settled.Bridge.Queue.OnTurnEndAsync(settled.Bridge.SessionId, CancellationToken.None);
        settled.Bridge.Adapter.Inputs.Count.ShouldBe(typed);
        await using var recovered = settled.World.Host.CreateContext();
        (await recovered.TranscriptEntries.CountAsync(e => e.AgentSessionId == settled.Bridge.SessionId
            && e.Kind == TranscriptKinds.UserPrompt)).ShouldBe(0);
        var saved = await recovered.SessionQueuedMessages.SingleAsync(m => m.Id == queued.Id);
        saved.DeliveryVerdict.ShouldBeNull();
        saved.DeliveryVerdict.ShouldNotBe(DeliveryVerdict.LateConfirmed);
        saved.DeliveryVerdict.ShouldNotBe(DeliveryVerdict.Delivered);
    }

    [Test]
    public async Task C478_G156_CompletionRestore()
    {
        await using var settled = await SettleMutationAsync();
        await using var observer = settled.World.Host.CreateContext();
        var queued = await observer.SessionQueuedMessages.SingleAsync(m => m.SourceTaskId == settled.World.TaskId);
        var result = (await observer.AgentTasks.SingleAsync(t => t.Id == settled.World.TaskId)).Result;
        await ConfirmQueuedReceiptAsync(settled.World.Host.Schema.ConnectionString, settled.Bridge, queued,
            settled.Bridge.SessionId, busy: false, cut: "after-receipt");
        await using var recovered = settled.World.Host.CreateContext();
        (await recovered.AgentTasks.SingleAsync(t => t.Id == settled.World.TaskId)).Result.ShouldBe(result);
        var prompts = await recovered.TranscriptEntries.Where(e => e.AgentSessionId == settled.Bridge.SessionId
            && e.Kind == TranscriptKinds.UserPrompt).ToListAsync();
        AssertHarnessSubmitAndCatchUpReceipt(prompts, "c478-queued-" + queued.Id.ToString("N"), queued.Body);
    }

    [Test]
    public async Task C478_G158_CompletionCompleteness()
    {
        await using var settled = await SettleMutationAsync();
        await using var db = settled.World.Host.CreateContext();
        var queued = await db.SessionQueuedMessages.SingleAsync(m => m.SourceTaskId == settled.World.TaskId);
        StampParkedSentAttempt(queued);
        db.TranscriptEntries.Add(new TranscriptEntry
        {
            Id = Guid.NewGuid(), AgentSessionId = settled.Bridge.SessionId, Sequence = 5,
            Kind = TranscriptKinds.UserPrompt, Text = queued.Body[..Math.Min(200, queued.Body.Length)] + queued.Body[^Math.Min(100, queued.Body.Length)..],
            CreatedAt = DateTime.UtcNow, Timestamp = DateTime.UtcNow,
        });
        db.TranscriptEntries.Add(new TranscriptEntry
        {
            Id = Guid.NewGuid(), AgentSessionId = settled.Bridge.SessionId, Sequence = 6,
            Kind = TranscriptKinds.TurnEnd, StopReason = TranscriptKinds.StopReasons.EndTurn,
            CreatedAt = DateTime.UtcNow, Timestamp = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
        var typed = settled.Bridge.Adapter.Inputs.Count;
        await settled.Bridge.Queue.OnTurnEndAsync(settled.Bridge.SessionId, CancellationToken.None);
        await using var recovered = settled.World.Host.CreateContext();
        var saved = await recovered.SessionQueuedMessages.SingleAsync(m => m.Id == queued.Id);
        saved.DeliveryVerdict.ShouldNotBe(DeliveryVerdict.LateConfirmed);
        saved.DeliveryVerdict.ShouldNotBe(DeliveryVerdict.Delivered);
        PromptSubmissionMatch.IsCompleteIn(queued.Body, (await recovered.TranscriptEntries
            .SingleAsync(e => e.AgentSessionId == settled.Bridge.SessionId && e.Kind == TranscriptKinds.UserPrompt)).Text!)
            .ShouldBeFalse();
        settled.Bridge.Adapter.Inputs.Count.ShouldBe(typed);
    }

    [Test]
    public async Task C478_G159_CompletionFreshness()
    {
        await using var settled = await SettleMutationAsync();
        await using var db = settled.World.Host.CreateContext();
        var queued = await db.SessionQueuedMessages.SingleAsync(m => m.SourceTaskId == settled.World.TaskId);
        StampParkedSentAttempt(queued, baseline: 10);
        db.TranscriptEntries.Add(new TranscriptEntry
        {
            Id = Guid.NewGuid(), AgentSessionId = settled.Bridge.SessionId, Sequence = 10,
            Kind = TranscriptKinds.UserPrompt, Text = queued.Body,
            CreatedAt = DateTime.UtcNow, Timestamp = DateTime.UtcNow.AddMinutes(-1),
        });
        db.TranscriptEntries.Add(new TranscriptEntry
        {
            Id = Guid.NewGuid(), AgentSessionId = settled.Bridge.SessionId, Sequence = 11,
            Kind = TranscriptKinds.TurnEnd, StopReason = TranscriptKinds.StopReasons.EndTurn,
            CreatedAt = DateTime.UtcNow, Timestamp = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
        var typed = settled.Bridge.Adapter.Inputs.Count;
        await settled.Bridge.Queue.OnTurnEndAsync(settled.Bridge.SessionId, CancellationToken.None);
        await using var recovered = settled.World.Host.CreateContext();
        (await recovered.SessionQueuedMessages.SingleAsync(m => m.Id == queued.Id)).DeliveryVerdict.ShouldBeNull();
        settled.Bridge.Adapter.Inputs.Count.ShouldBe(typed);
    }

    [Test]
    public async Task C478_G161_CompletionSpill()
    {
        var matrix = "Mutation complete.\n" + string.Join('\n', Enumerable.Range(0, 400).Select(i =>
            $"pc-{i:000} restored-green sha=c478-spill-{i:x4}")) + "\n--- next stage ---\nnext: none\n";
        await using var settled = await SettleMutationAsync(report: matrix);
        await using var observer = settled.World.Host.CreateContext();
        var task = await observer.AgentTasks.SingleAsync(t => t.Id == settled.World.TaskId);
        task.Result.ShouldContain("pc-000 restored-green");
        task.Result.ShouldContain("pc-399 restored-green");
        task.Result.Length.ShouldBeGreaterThan(3000);
        task.ResultFilePath.ShouldNotBeNull();
        (await File.ReadAllTextAsync(task.ResultFilePath)).ShouldBe(task.Result);
        var queued = await observer.SessionQueuedMessages.SingleAsync(m => m.SourceTaskId == settled.World.TaskId);
        queued.Body.Length.ShouldBeLessThan(task.Result.Length);
        queued.Body.ShouldContain("THIS REPORT IS AN EXCERPT");
        queued.Body.ShouldContain(task.ResultFilePath);
        await ConfirmQueuedReceiptAsync(settled.World.Host.Schema.ConnectionString, settled.Bridge, queued,
            settled.Bridge.SessionId, busy: false, cut: "after-receipt");
        (await File.ReadAllTextAsync(task.ResultFilePath)).ShouldBe(task.Result);
    }

    internal static async Task LandCrashAsync(string cut, bool busy)
    {
        if (cut == "publication-commit")
        {
            await PublicationCommitCrashAsync();
            return;
        }
        await using var land = new LandingSafetyHarness();
        await land.InitializeAsync();
        await using var h = await CreateBridgeAsync(new() { AlwaysOn = false, ConnectionString = land.Schema.ConnectionString });
        land.Messages = h.Queue;
        await using (var db = land.CreateContext())
        {
            var task = await db.AgentTasks.SingleAsync(t => t.Id == land.Fixture.TaskId);
            task.ParentSessionId = h.SessionId;
            task.ReplyTo = AgentTaskReplyTo.Session;
            await db.SaveChangesAsync();
        }
        await land.AddSourceAsync();
        await land.RunAsync();
        await using var seeded = new AppDbContext(TestDbFixture.CreateDbContextOptions(land.Schema.ConnectionString));
        var note = await seeded.AgentTaskLandNotifications.SingleAsync(n =>
            n.TaskId == land.Fixture.TaskId && n.Kind == LandNotificationKind.Outcome);
        if (cut == "post-submit-process")
        {
            var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
            var service = new AgentTaskLandNotificationService(
                new LandNotificationStore(seeded), new EfUnitOfWork(seeded), h.Queue, new CompletionNoteFlushQueue(),
                h.Runtime, clock);
            await service.ReconcileAsync(note.Id, CancellationToken.None);
            var queued = await seeded.SessionQueuedMessages.SingleAsync(m => m.Id == note.QueueMessageId);
            queued.Status = QueuedMessageStatus.Sent;
            queued.DeliveryAttempts = 1;
            queued.LastDeliveryStartedAt = DateTime.UtcNow.AddSeconds(-1);
            queued.LastDeliveryBaselineSequence = 10;
            seeded.TranscriptEntries.Add(new TranscriptEntry
            {
                Id = Guid.NewGuid(), AgentSessionId = h.SessionId, Sequence = 10,
                Kind = TranscriptKinds.AssistantText, Text = "baseline", CreatedAt = DateTime.UtcNow,
                Timestamp = DateTime.UtcNow.AddMinutes(-1),
            });
            seeded.TranscriptEntries.Add(new TranscriptEntry
            {
                Id = Guid.NewGuid(), AgentSessionId = h.SessionId, Sequence = 11,
                Kind = TranscriptKinds.UserPrompt, Text = queued.Body, CreatedAt = DateTime.UtcNow,
                Timestamp = DateTime.UtcNow,
            });
            await seeded.SaveChangesAsync();
            await PostLandMutationDeliveryWorker.CrashAtReceiptSaveAsync(land.Schema.ConnectionString, note.Id,
                typeof(PostLandMutationDeliveryTests).Assembly.Location);
            await ConfirmLandReceiptAsync(land.Schema.ConnectionString, h, note, busy: false, alreadySubmitted: true);
            return;
        }

        var cutClock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var cutBoundary = new DeliveryCut(cut);
        var cutService = new AgentTaskLandNotificationService(
            new LandNotificationStore(seeded), new EfUnitOfWork(seeded), h.Queue, new CompletionNoteFlushQueue(),
            h.Runtime,
            cutClock, cutBoundary);
        if (cut is "before-enqueue" or "queue-inserted")
        {
            await cutService.ReconcileAsync(note.Id, CancellationToken.None);
            var afterFault = await seeded.AgentTaskLandNotifications.AsNoTracking().SingleAsync(n => n.Id == note.Id);
            afterFault.ConfirmedAt.ShouldBeNull();
            afterFault.State.ShouldBe(LandNotificationState.RetryPending);
            if (cut == "before-enqueue") afterFault.QueueMessageId.ShouldBeNull();
            await seeded.AgentTaskLandNotifications.Where(n => n.Id == note.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(n => n.NextAttemptAt, DateTime.UtcNow.AddMinutes(-1)));
            await ConfirmLandReceiptAsync(land.Schema.ConnectionString, h, note, busy, cut: cut);
            return;
        }

        await cutService.ReconcileAsync(note.Id, CancellationToken.None);
        if (cut == "lost-wakeup")
        {
            var dropped = await seeded.AgentTaskLandNotifications.AsNoTracking().SingleAsync(n => n.Id == note.Id);
            dropped.QueueMessageId.ShouldNotBeNull();
            dropped.ConfirmedAt.ShouldBeNull();
            h.Adapter.Inputs.ShouldBeEmpty();
            await ConfirmLandReceiptAsync(land.Schema.ConnectionString, h, note, busy, alreadySubmitted: false, cut: cut);
            return;
        }

        if (cut == "receipt-before-save")
        {
            var queuedId = (await seeded.AgentTaskLandNotifications.SingleAsync(n => n.Id == note.Id)).QueueMessageId;
            queuedId.ShouldNotBeNull();
            var queued = await seeded.SessionQueuedMessages.SingleAsync(m => m.Id == queuedId);
            queued.Status = QueuedMessageStatus.Sent;
            queued.DeliveryAttempts = 1;
            queued.LastDeliveryStartedAt = DateTime.UtcNow.AddSeconds(-1);
            queued.LastDeliveryBaselineSequence = 10;
            if (!await seeded.TranscriptEntries.AnyAsync(e => e.AgentSessionId == h.SessionId && e.Sequence == 10))
            {
                seeded.TranscriptEntries.Add(new TranscriptEntry
                {
                    Id = Guid.NewGuid(), AgentSessionId = h.SessionId, Sequence = 10,
                    Kind = TranscriptKinds.AssistantText, Text = "baseline", CreatedAt = DateTime.UtcNow,
                    Timestamp = DateTime.UtcNow.AddMinutes(-1),
                });
            }
            seeded.TranscriptEntries.Add(new TranscriptEntry
            {
                Id = Guid.NewGuid(), AgentSessionId = h.SessionId, Sequence = 11,
                Kind = TranscriptKinds.UserPrompt, Text = queued.Body, CreatedAt = DateTime.UtcNow,
                Timestamp = DateTime.UtcNow,
            });
            await seeded.SaveChangesAsync();
            await cutService.ReconcileAsync(note.Id, CancellationToken.None);
            cutBoundary.ReceiptSaveReached.ShouldBeTrue();
            (await seeded.AgentTaskLandNotifications.AsNoTracking().SingleAsync(n => n.Id == note.Id))
                .ConfirmedAt.ShouldBeNull();
            await ConfirmLandReceiptAsync(land.Schema.ConnectionString, h, note, busy, alreadySubmitted: true, cut: cut);
            return;
        }

        await ConfirmLandReceiptAsync(land.Schema.ConnectionString, h, note, busy,
            alreadySubmitted: cut == "after-receipt", cut: cut);
    }

    private static async Task PublicationCommitCrashAsync()
    {
        await using var h = new LandingSafetyHarness();
        await h.InitializeAsync();
        await using var bridge = await CreateBridgeAsync(new() { AlwaysOn = false, ConnectionString = h.Schema.ConnectionString });
        h.Messages = bridge.Queue;
        await using (var db = h.CreateContext())
        {
            var task = await db.AgentTasks.SingleAsync(t => t.Id == h.Fixture.TaskId);
            task.ParentSessionId = bridge.SessionId;
            task.ReplyTo = AgentTaskReplyTo.Session;
            await db.SaveChangesAsync();
        }
        await h.AddSourceAsync();
        var ready = Path.Combine(h.Fixture.Root, "worker-ready.json");
        var assembly = typeof(PostLandMutationDeliveryWorker).Assembly.Location;
        using var worker = PostLandMutationDeliveryWorker.StartPublicationCommit(
            h.Schema.ConnectionString, h.Fixture.Root, h.Fixture.TaskId, "C14", ready, assembly);
        var stdout = worker.StandardOutput.ReadToEndAsync();
        var stderr = worker.StandardError.ReadToEndAsync();
        try
        {
            using var budget = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            while (!File.Exists(ready) && !worker.HasExited) await Task.Delay(100, budget.Token);
            File.Exists(ready).ShouldBeTrue(worker.HasExited ? await stderr : "publication-commit cut not reached");
            worker.Kill(entireProcessTree: false);
            await worker.WaitForExitAsync();
        }
        finally
        {
            if (!worker.HasExited) worker.Kill(true);
            await Task.WhenAll(stdout, stderr);
        }
        using (var resumed = PostLandMutationDeliveryWorker.StartPublicationCommit(
            h.Schema.ConnectionString, h.Fixture.Root, h.Fixture.TaskId, "resume", ready, assembly))
        {
            var resumedOut = resumed.StandardOutput.ReadToEndAsync();
            var resumedError = resumed.StandardError.ReadToEndAsync();
            using var resumedBudget = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            try { await resumed.WaitForExitAsync(resumedBudget.Token); }
            finally
            {
                if (!resumed.HasExited) resumed.Kill(true);
                await resumed.WaitForExitAsync();
                await Task.WhenAll(resumedOut, resumedError);
            }
            resumed.ExitCode.ShouldBe(0, await resumedError);
        }
        await using var observer = h.CreateContext();
        var note = await observer.AgentTaskLandNotifications.SingleAsync(n =>
            n.TaskId == h.Fixture.TaskId && n.Kind == LandNotificationKind.Outcome);
        note.Body.ShouldContain("publication=");
        await ConfirmLandReceiptAsync(h.Schema.ConnectionString, bridge, note, busy: false, cut: "publication-commit");
    }

    private static async Task WorkerCrashAsync(string cut, bool busy)
    {
        await using var world = await PostLandMutationWorld.CreateAsync();
        var capture = new MutationDispatchTestsCapture();
        await using var h = await CreateBridgeAsync(DispatchOptions(world, capture));
        await using (var db = world.Host.CreateContext())
        {
            var task = await db.AgentTasks.SingleAsync(t => t.Id == world.TaskId);
            task.Status = AgentTaskStatus.Queued;
            task.AgentId = null;
            task.AgentSessionId = null;
            task.AgentKind = AgentKind.Raw;
            await db.SaveChangesAsync();
        }
        var (session, queued, adapter) = await DispatchWorkerBriefAsync(world, h, capture, busy);
        await using var recovered = await CreateBridgeAsync(DispatchOptions(world, capture));
        using (var scope = recovered.Provider.CreateScope())
            await scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>().TickAsync(default);
        await recovered.Provider.GetRequiredService<AgentSessionLaunchQueue>().WaitForIdleAsync(TimeSpan.FromSeconds(15), default);
        await using (var observer = world.Host.CreateContext())
        {
            var task = await observer.AgentTasks.SingleAsync(t => t.Id == world.TaskId);
            task.Status.ShouldBe(AgentTaskStatus.Dispatched, task.FailureReason);
            task.AgentSessionId.ShouldBe(session);
            (await observer.SessionQueuedMessages.CountAsync(m => m.ExecutionTaskId == world.TaskId)).ShouldBe(1);
        }
        recovered.Runtime.Register(session, adapter);
        await ConfirmQueuedReceiptAsync(world.Host.Schema.ConnectionString, recovered, queued, session, busy, cut,
            adapter: adapter);
    }

    private static async Task SettlementCrashAsync(string cut, bool busy)
    {
        await using var world = await PostLandMutationWorld.CreateAsync();
        await using var h = await CreateBridgeAsync(new()
        {
            AlwaysOn = false, ConnectionString = world.Host.Schema.ConnectionString,
            ConfigureServices = services =>
            {
                services.AddSingleton<IDelegateSessionStopper, RecordingSessionStopper>();
                services.AddDelegationWorktreeGraph(new GitSettings { WorktreeBasePath = Path.Combine(world.Host.Fixture.Root, "trees") });
                services.AddSingleton<ILandingGit>(world.Host.Fixture.Git);
            },
        });
        var worker = Guid.NewGuid();
        var report = "Mutation complete.\n--- next stage ---\nnext: none\n"
            + DelegationReportFormatter.ReportToken(world.TaskId, "done");
        await using (var db = world.Host.CreateContext())
        {
            var task = await db.AgentTasks.SingleAsync(t => t.Id == world.TaskId);
            db.AgentSessions.Add(new AgentSession
            {
                Id = worker, Status = SessionStatus.Running, Cwd = task.WorktreePath!,
                AgentKind = AgentKind.Raw, StartedAt = DateTime.UtcNow, CreatedAt = DateTime.UtcNow,
            });
            task.AgentSessionId = worker;
            task.Status = AgentTaskStatus.Working;
            task.ParentSessionId = h.SessionId;
            task.ReplyTo = AgentTaskReplyTo.Session;
            db.TranscriptEntries.Add(new TranscriptEntry
            {
                Id = Guid.NewGuid(), AgentSessionId = worker, Sequence = 1,
                Kind = TranscriptKinds.UserPrompt, Text = DelegationReportFormatter.TaskMarker(world.TaskId),
                CreatedAt = DateTime.UtcNow, Timestamp = DateTime.UtcNow,
            });
            db.TranscriptEntries.Add(new TranscriptEntry
            {
                Id = Guid.NewGuid(), AgentSessionId = worker, Sequence = 2,
                Kind = TranscriptKinds.AssistantText, Text = report,
                CreatedAt = DateTime.UtcNow, Timestamp = DateTime.UtcNow,
            });
            db.TranscriptEntries.Add(new TranscriptEntry
            {
                Id = Guid.NewGuid(), AgentSessionId = worker, Sequence = 3,
                Kind = TranscriptKinds.TurnEnd, StopReason = TranscriptKinds.StopReasons.EndTurn,
                CreatedAt = DateTime.UtcNow, Timestamp = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }
        await new AgentTaskReplyService(
            h.Provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new DelegationSettings()),
            h.EventBus, TimeProvider.System, NullLogger<AgentTaskReplyService>.Instance)
            .OnTurnEndAsync(worker, default);
        await using var observer = world.Host.CreateContext();
        (await observer.AgentTasks.SingleAsync(t => t.Id == world.TaskId)).Status.ShouldBe(AgentTaskStatus.Succeeded);
        var queued = await observer.SessionQueuedMessages.SingleAsync(m =>
            m.AgentSessionId == h.SessionId && m.SourceTaskId == world.TaskId);
        await ConfirmQueuedReceiptAsync(world.Host.Schema.ConnectionString, h, queued, h.SessionId, busy, cut);
    }

    private static async Task ConfirmLandReceiptAsync(string connection, BridgeQueueHarness h,
        AgentTaskLandNotification note, bool busy, bool alreadySubmitted = false, string? cut = null)
    {
        if (busy) await SetWorkingAsync(h, connection, h.SessionId, true);
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(connection));
        var service = new AgentTaskLandNotificationService(
            new LandNotificationStore(db), new EfUnitOfWork(db), h.Queue, new CompletionNoteFlushQueue(),
            h.Runtime, TimeProvider.System);
        await service.ReconcileAsync(note.Id, CancellationToken.None);
        var saved = await db.AgentTaskLandNotifications.SingleAsync(n => n.Id == note.Id);
        saved.QueueMessageId.ShouldNotBeNull("land-queue-row-required");
        if (cut == "queue-inserted")
        {
            var keyed = await db.SessionQueuedMessages.AsNoTracking()
                .Where(m => m.SourceLandNotificationId == note.Id).ToListAsync();
            keyed.Count.ShouldBe(1, "land-keyed-recovery-single-row");
            keyed[0].Id.ShouldBe(saved.QueueMessageId!.Value, "land-keyed-recovery-single-row");
        }
        var queued = await db.SessionQueuedMessages.SingleAsync(m => m.Id == saved.QueueMessageId);
        queued.Body.ShouldContain("publication=");
        if (busy && !alreadySubmitted)
        {
            await h.Queue.FlushIfIdleAsync(h.SessionId, CancellationToken.None);
            h.Adapter.Inputs.ShouldBeEmpty("land-busy-does-not-submit");
            queued = await db.SessionQueuedMessages.SingleAsync(m => m.Id == queued.Id);
            queued.Status.ShouldBe(QueuedMessageStatus.Pending);
            await SetWorkingAsync(h, connection, h.SessionId, false);
        }
        else if (busy && alreadySubmitted)
            await SetWorkingAsync(h, connection, h.SessionId, false);
        if (!alreadySubmitted && queued.Status != QueuedMessageStatus.Sent)
        {
            await h.Queue.FlushIfIdleAsync(h.SessionId, CancellationToken.None);
            h.Adapter.SubmittedBodies.ShouldContain(queued.Body);
        }
        var typed = h.Adapter.Inputs.Count;
        queued = await db.SessionQueuedMessages.SingleAsync(m => m.Id == queued.Id);
        queued.Status = QueuedMessageStatus.Sent;
        queued.DeliveryAttempts = Math.Max(1, queued.DeliveryAttempts);
        queued.LastDeliveryStartedAt = DateTime.UtcNow.AddSeconds(-1);
        queued.LastDeliveryBaselineSequence ??= 10;
        if (!await db.TranscriptEntries.AnyAsync(e => e.AgentSessionId == h.SessionId && e.Sequence == 10))
        {
            db.TranscriptEntries.Add(new TranscriptEntry
            {
                Id = Guid.NewGuid(), AgentSessionId = h.SessionId, Sequence = 10,
                Kind = TranscriptKinds.AssistantText, Text = "baseline", CreatedAt = DateTime.UtcNow,
                Timestamp = DateTime.UtcNow.AddMinutes(-1),
            });
        }
        await db.SaveChangesAsync();
        if (!alreadySubmitted)
            await AssertRejectedReceiptsLeaveTheNoteOpenAsync(db, h, note, queued);
        h.Runner.SetTranscript(new(h.SessionId, [new SessionRunnerTranscriptEvent(h.SessionId, 11, TranscriptKinds.UserPrompt,
            "c478-land-" + note.Id.ToString("N"), null, DateTimeOffset.UtcNow, "user", queued.Body.Replace("\n", ""),
            null, null, null, null, null)], 11));
        await using var recovered = new AppDbContext(TestDbFixture.CreateDbContextOptions(connection));
        var recovery = new AgentTaskLandNotificationService(
            new LandNotificationStore(recovered), new EfUnitOfWork(recovered), h.Queue, new CompletionNoteFlushQueue(),
            h.Runtime, TimeProvider.System);
        await recovery.ReconcileAsync(note.Id, CancellationToken.None);
        await recovery.ReconcileAsync(note.Id, CancellationToken.None);
        var confirmed = await recovered.AgentTaskLandNotifications.AsNoTracking().SingleAsync(n => n.Id == note.Id);
        confirmed.State.ShouldBe(LandNotificationState.Confirmed);
        confirmed.ConfirmingPromptSequence.ShouldBe(11);
        var prompts = await recovered.TranscriptEntries.Where(p => p.AgentSessionId == h.SessionId
            && p.Kind == TranscriptKinds.UserPrompt).ToListAsync();
        if (alreadySubmitted)
            prompts.Count.ShouldBe(1);
        else
        {
            var receiptUuid = "c478-land-" + note.Id.ToString("N");
            AssertHarnessSubmitAndCatchUpReceipt(prompts, receiptUuid, queued.Body);
            prompts.Single(p => p.Uuid == receiptUuid).Sequence.ShouldBe(11);
            prompts.Single(p => p.Uuid is null).Sequence.ShouldBeLessThanOrEqualTo(10);
        }
        await using var fresh = new AppDbContext(TestDbFixture.CreateDbContextOptions(connection));
        var whole = await fresh.TranscriptEntries.AsNoTracking().SingleOrDefaultAsync(p =>
            p.AgentSessionId == h.SessionId && p.Kind == TranscriptKinds.UserPrompt && p.Sequence == 11);
        whole.ShouldNotBeNull("land-complete-userprompt-required");
        PromptSubmissionMatch.IsCompleteIn(queued.Body, whole!.Text).ShouldBeTrue("land-complete-userprompt-required");
        h.Adapter.Inputs.Count.ShouldBe(typed, "land-recovery-does-not-retype");
    }

    /// <summary>
    /// Finite rejects before the valid sequence-11 receipt: wrong session, head+tail splice, and a
    /// complete body sitting on the delivery floor. Each leaves the note unconfirmed.
    /// </summary>
    private static async Task AssertRejectedReceiptsLeaveTheNoteOpenAsync(
        AppDbContext db, BridgeQueueHarness h, AgentTaskLandNotification note, SessionQueuedMessage queued)
    {
        var synthetic = "c889-land-complete-" + new string('x', 420);
        var spliced = synthetic[..PromptSubmissionMatch.MatchWindowChars] + synthetic[^90..];
        LandNoteReceipt.IsReceipt(synthetic, spliced).ShouldBeFalse("land-receipt-complete-body");
        LandNoteReceipt.IsReceipt(synthetic, synthetic).ShouldBeTrue("land-receipt-complete-body");

        var probe = new AgentTaskLandNotificationService(
            new LandNotificationStore(db), new EfUnitOfWork(db), h.Queue, new CompletionNoteFlushQueue(), h.Runtime, TimeProvider.System);
        var other = Guid.NewGuid();
        var wrong = new TranscriptEntry
        {
            Id = Guid.NewGuid(), AgentSessionId = other, Sequence = 11,
            Kind = TranscriptKinds.UserPrompt, Text = queued.Body,
            CreatedAt = DateTime.UtcNow, Timestamp = DateTime.UtcNow,
        };
        db.AgentSessions.Add(new AgentSession { Id = other, CreatedAt = DateTime.UtcNow, LastSeenAt = DateTime.UtcNow });
        db.TranscriptEntries.Add(wrong);
        await db.SaveChangesAsync();
        await probe.ReconcileAsync(note.Id, CancellationToken.None);
        (await db.AgentTaskLandNotifications.AsNoTracking().SingleAsync(n => n.Id == note.Id))
            .ConfirmedAt.ShouldBeNull("land-receipt-session-identity");
        db.TranscriptEntries.Remove(wrong);
        await db.SaveChangesAsync();

        if (queued.Body.Length > PromptSubmissionMatch.MatchWindowChars + 100)
        {
            var partial = new TranscriptEntry
            {
                Id = Guid.NewGuid(), AgentSessionId = h.SessionId, Sequence = 11,
                Kind = TranscriptKinds.UserPrompt,
                Text = queued.Body[..PromptSubmissionMatch.MatchWindowChars] + queued.Body[^80..],
                CreatedAt = DateTime.UtcNow, Timestamp = DateTime.UtcNow,
            };
            db.TranscriptEntries.Add(partial);
            await db.SaveChangesAsync();
            await probe.ReconcileAsync(note.Id, CancellationToken.None);
            (await db.AgentTaskLandNotifications.AsNoTracking().SingleAsync(n => n.Id == note.Id))
                .ConfirmedAt.ShouldBeNull("land-receipt-complete-body");
            db.TranscriptEntries.Remove(partial);
            await db.SaveChangesAsync();
        }

        var baseline = await db.TranscriptEntries.SingleAsync(e =>
            e.AgentSessionId == h.SessionId && e.Sequence == 10);
        var savedKind = baseline.Kind;
        var savedText = baseline.Text;
        baseline.Kind = TranscriptKinds.UserPrompt;
        baseline.Text = queued.Body;
        await db.SaveChangesAsync();
        await probe.ReconcileAsync(note.Id, CancellationToken.None);
        (await db.AgentTaskLandNotifications.AsNoTracking().SingleAsync(n => n.Id == note.Id))
            .ConfirmedAt.ShouldBeNull("land-receipt-after-floor");
        baseline.Kind = savedKind;
        baseline.Text = savedText;
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// The flush records the harness submit prompt (no uuid). Catch-up then stores one receipt
    /// snapshot at its own sequence and uuid. Exactly one of each: a second receipt or a missing
    /// receipt fails, and so does a missing harness submit.
    /// </summary>
    private static void AssertHarnessSubmitAndCatchUpReceipt(
        List<TranscriptEntry> prompts, string receiptUuid, string submittedBody)
    {
        var receipts = prompts.Where(p => p.Uuid == receiptUuid).ToList();
        receipts.Count.ShouldBe(1);
        var receipt = receipts[0];
        receipt.Text.ShouldNotBeNull();
        PromptSubmissionMatch.IsConfirmedBy(submittedBody, receipt.Text).ShouldBeTrue();
        PromptSubmissionMatch.IsCompleteIn(submittedBody, receipt.Text).ShouldBeTrue();
        var harness = prompts.Where(p => p.Uuid != receiptUuid).ToList();
        harness.Count.ShouldBe(1);
        harness[0].Uuid.ShouldBeNull();
        harness[0].Text.ShouldNotBeNull();
        PromptSubmissionMatch.IsCompleteIn(submittedBody, harness[0].Text).ShouldBeTrue();
    }

    private static async Task ConfirmQueuedReceiptAsync(string connection, BridgeQueueHarness h,
        SessionQueuedMessage queued, Guid sessionId, bool busy, string cut = "after-receipt",
        FakeAgentProtocolAdapter? adapter = null)
    {
        adapter ??= h.Adapter;
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(connection));
        queued = await db.SessionQueuedMessages.SingleAsync(m => m.Id == queued.Id);
        if (busy) await SetWorkingAsync(h, connection, sessionId, true);

        if (queued.Status == QueuedMessageStatus.Pending && queued.DeliveryAttempts == 0)
        {
            await h.Queue.FlushIfIdleAsync(sessionId, CancellationToken.None);
            if (busy)
            {
                adapter.Inputs.ShouldBeEmpty();
                (await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.Id == queued.Id))
                    .Status.ShouldBe(QueuedMessageStatus.Pending);
                await SetWorkingAsync(h, connection, sessionId, false);
                await h.Queue.FlushIfIdleAsync(sessionId, CancellationToken.None);
            }
            queued = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.Id == queued.Id);
            await AssertSubmittedAsync(h, queued, adapter);
        }

        var typedBody = adapter.SubmittedBodies.LastOrDefault() ?? queued.Body;
        await ConfirmPersistedQueuedReceiptAsync(connection, h, queued, sessionId, typedBody,
            alreadyConfirmed: cut == "after-receipt", adapter: adapter);
    }

    private static async Task<string> AssertSubmittedAsync(
        BridgeQueueHarness h, SessionQueuedMessage queued, FakeAgentProtocolAdapter adapter)
    {
        adapter.SubmittedBodies.Count.ShouldBeGreaterThan(0);
        var typed = adapter.SubmittedBodies[^1];
        if (typed == queued.Body) return typed;
        typed.ShouldContain(TypedBodySpill.PointerHeadline);
        var relative = typed.Split('\n').Select(l => l.Trim().Trim('\'', '`'))
            .First(l => l.Contains(".antiphon") && l.EndsWith(".md", StringComparison.OrdinalIgnoreCase));
        var absolute = Path.IsPathRooted(relative)
            ? relative
            : Path.GetFullPath(Path.Combine(h.TempRoot, "workspace", relative.Replace('/', Path.DirectorySeparatorChar)));
        (await File.ReadAllTextAsync(absolute)).ShouldBe(queued.Body);
        return typed;
    }

    private static async Task ConfirmPersistedQueuedReceiptAsync(string connection, BridgeQueueHarness h,
        SessionQueuedMessage queued, Guid sessionId, string typedBody, bool alreadyConfirmed,
        FakeAgentProtocolAdapter? adapter = null)
    {
        adapter ??= h.Adapter;
        var typed = adapter.Inputs.Count;
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(connection));
        queued = await db.SessionQueuedMessages.SingleAsync(m => m.Id == queued.Id);
        var floor = queued.LastDeliveryBaselineSequence ?? 4;
        var promptSequence = floor + 1;
        var events = new SessionRunnerTranscriptDto(sessionId,
        [
            new SessionRunnerTranscriptEvent(sessionId, promptSequence, TranscriptKinds.UserPrompt,
                "c478-queued-" + queued.Id.ToString("N"), null, DateTimeOffset.UtcNow, "user",
                typedBody.Replace("\n", ""), null, null, null, null, null),
            new SessionRunnerTranscriptEvent(sessionId, promptSequence + 1, TranscriptKinds.TurnEnd,
                "c478-queued-end-" + queued.Id.ToString("N"), null, DateTimeOffset.UtcNow, "assistant",
                null, null, null, null, null, TranscriptKinds.StopReasons.EndTurn),
        ], promptSequence + 1);
        h.Runner.SetTranscript(events);
        queued.Status = QueuedMessageStatus.Sent;
        queued.DeliveryAttempts = Math.Max(1, queued.DeliveryAttempts);
        queued.LastDeliveryBaselineSequence = floor;
        if (alreadyConfirmed)
        {
            queued.DeliveryVerdict ??= DeliveryVerdict.Delivered;
            queued.DeliveryVerdictAt ??= DateTime.UtcNow;
            queued.LastDeliveryStartedAt ??= DateTime.UtcNow.AddSeconds(-1);
        }
        else
        {
            queued.DeliveryVerdict = null;
            queued.DeliveryVerdictAt = null;
            queued.LastDeliveryStartedAt = EligibleInterruptedAt();
        }
        if (!await db.TranscriptEntries.AnyAsync(e => e.AgentSessionId == sessionId && e.Sequence == floor))
        {
            db.TranscriptEntries.Add(new TranscriptEntry
            {
                Id = Guid.NewGuid(), AgentSessionId = sessionId, Sequence = floor,
                Kind = TranscriptKinds.AssistantText, Text = "baseline", CreatedAt = DateTime.UtcNow,
                Timestamp = DateTime.UtcNow.AddMinutes(-1),
            });
        }
        await db.SaveChangesAsync();

        await using var recovery = await CreateBridgeAsync(new()
        {
            AlwaysOn = false, ConnectionString = connection,
        });
        recovery.Runtime.Register(sessionId, adapter);
        recovery.Runner.SetTranscript(events);
        try { await recovery.Runtime.CatchUpTranscriptAsync(sessionId, CancellationToken.None); }
        catch (NotSupportedException) { /* EmptyRunnerClient always has a snapshot. */ }
        if (!await db.TranscriptEntries.AnyAsync(e => e.AgentSessionId == sessionId && e.Kind == TranscriptKinds.UserPrompt))
        {
            db.TranscriptEntries.Add(new TranscriptEntry
            {
                Id = Guid.NewGuid(), AgentSessionId = sessionId, Sequence = promptSequence,
                Kind = TranscriptKinds.UserPrompt, Text = typedBody,
                CreatedAt = DateTime.UtcNow, Timestamp = DateTime.UtcNow,
            });
            db.TranscriptEntries.Add(new TranscriptEntry
            {
                Id = Guid.NewGuid(), AgentSessionId = sessionId, Sequence = promptSequence + 1,
                Kind = TranscriptKinds.TurnEnd, StopReason = TranscriptKinds.StopReasons.EndTurn,
                CreatedAt = DateTime.UtcNow, Timestamp = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }
        await recovery.Queue.OnTurnEndAsync(sessionId, CancellationToken.None);
        await recovery.Queue.OnTurnEndAsync(sessionId, CancellationToken.None);
        await using var recovered = new AppDbContext(TestDbFixture.CreateDbContextOptions(connection));
        var confirmed = await recovered.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.Id == queued.Id);
        confirmed.Status.ShouldBe(QueuedMessageStatus.Sent);
        confirmed.DeliveryVerdict.ShouldBeOneOf(DeliveryVerdict.Delivered, DeliveryVerdict.LateConfirmed);
        var prompts = await recovered.TranscriptEntries.Where(p => p.AgentSessionId == sessionId
            && p.Kind == TranscriptKinds.UserPrompt).ToListAsync();
        prompts.Count.ShouldBeGreaterThanOrEqualTo(1);
        prompts.Any(p => p.Text != null && PromptSubmissionMatch.IsCompleteIn(typedBody, p.Text)).ShouldBeTrue();
        adapter.Inputs.Count.ShouldBe(typed);
    }

    // CARD-1464: the queue reads h's loaded SessionStateStore, so a raw row would leave it on the previous state.
    private static Task SetWorkingAsync(BridgeQueueHarness h, string connection, Guid sessionId, bool working) =>
        StoreAwareTranscript.SetWorkingAsync(h.Provider, connection, sessionId, working);

    private static async Task<SettledMutation> SettleMutationAsync(BridgeQueueHarness.HarnessOptions? options = null,
        string? report = null, QueueInsertFault? fault = null,
        Func<BridgeQueueHarness, Task>? beforeSettlement = null)
    {
        var world = await PostLandMutationWorld.CreateAsync();
        options ??= new();
        var bridge = await CreateBridgeAsync(new()
        {
            AlwaysOn = false, ConnectionString = world.Host.Schema.ConnectionString,
            ConfigureDbContext = options.ConfigureDbContext,
            ConfigureServices = services =>
            {
                services.AddSingleton<IDelegateSessionStopper, RecordingSessionStopper>();
                services.AddDelegationWorktreeGraph(new GitSettings { WorktreeBasePath = Path.Combine(world.Host.Fixture.Root, "trees") });
                services.AddSingleton<ILandingGit>(world.Host.Fixture.Git);
                options.ConfigureServices?.Invoke(services);
            },
        });
        var worker = Guid.NewGuid();
        var body = (report ?? "Mutation complete.\n--- next stage ---\nnext: none\n")
            + DelegationReportFormatter.ReportToken(world.TaskId, "done");
        await using (var db = world.Host.CreateContext())
        {
            var task = await db.AgentTasks.SingleAsync(t => t.Id == world.TaskId);
            db.AgentSessions.Add(new AgentSession
            {
                Id = worker, Status = SessionStatus.Running, Cwd = task.WorktreePath!,
                AgentKind = AgentKind.Raw, StartedAt = DateTime.UtcNow, CreatedAt = DateTime.UtcNow,
            });
            task.AgentSessionId = worker;
            task.Status = AgentTaskStatus.Working;
            task.DispatchedAt = DateTime.UtcNow.AddMinutes(-5);
            task.ParentSessionId = bridge.SessionId;
            task.ReplyTo = AgentTaskReplyTo.Session;
            db.TranscriptEntries.Add(new TranscriptEntry
            {
                Id = Guid.NewGuid(), AgentSessionId = worker, Sequence = 1,
                Kind = TranscriptKinds.UserPrompt, Text = DelegationReportFormatter.TaskMarker(world.TaskId),
                CreatedAt = DateTime.UtcNow, Timestamp = DateTime.UtcNow,
            });
            db.TranscriptEntries.Add(new TranscriptEntry
            {
                Id = Guid.NewGuid(), AgentSessionId = worker, Sequence = 2,
                Kind = TranscriptKinds.AssistantText, Text = body,
                CreatedAt = DateTime.UtcNow, Timestamp = DateTime.UtcNow,
            });
            db.TranscriptEntries.Add(new TranscriptEntry
            {
                Id = Guid.NewGuid(), AgentSessionId = worker, Sequence = 3,
                Kind = TranscriptKinds.TurnEnd, StopReason = TranscriptKinds.StopReasons.EndTurn,
                CreatedAt = DateTime.UtcNow, Timestamp = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }
        if (beforeSettlement is not null) await beforeSettlement(bridge);
        if (fault is not null) fault.Armed = true;
        await new AgentTaskReplyService(
            bridge.Provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new DelegationSettings()),
            bridge.EventBus, TimeProvider.System, NullLogger<AgentTaskReplyService>.Instance)
            .OnTurnEndAsync(worker, default);
        if (fault is not null) fault.Armed = false;
        return new(world, bridge, body);
    }

    private sealed record SettledMutation(PostLandMutationWorld World, BridgeQueueHarness Bridge, string Report)
        : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Bridge.DisposeAsync();
            await World.DisposeAsync();
        }
    }

    private sealed class QueueInsertFault : SaveChangesInterceptor
    {
        public bool Armed { get; set; }
        public bool Triggered { get; private set; }
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData data,
            InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (Armed && data.Context!.ChangeTracker.Entries<SessionQueuedMessage>().Any(e => e.State == EntityState.Added))
            {
                Triggered = true;
                throw new InvalidOperationException("owned completion enqueue failure");
            }
            return ValueTask.FromResult(result);
        }
    }

    /// <summary>
    /// Fails once after the INSERT. A legacy transaction rolls back. A keyed row survives
    /// with its acknowledgement lost. Added entries become Unchanged, so the match is captured in
    /// SavingChanges and the throw is in SavedChanges (GrokRulesTransactionTests.QueueWriteFault).
    /// </summary>
    private sealed class QueueWriteAfterInsertFault : SaveChangesInterceptor
    {
        public bool Triggered { get; private set; }
        private bool _hit;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            _hit = eventData.Context!.ChangeTracker.Entries<SessionQueuedMessage>().Any(e =>
                e.State == EntityState.Added
                && e.Entity.Origin == QueuedMessageOrigin.Delegation
                && e.Entity.SourceTaskId != null);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (_hit && !Triggered)
            {
                Triggered = true;
                throw new InvalidOperationException("injected after completion-note insert before stamp");
            }

            return ValueTask.FromResult(result);
        }
    }

    private sealed class CompletionScanProbe : LandDeliveryBoundary
    {
        private readonly List<Guid> _hits = new();
        public int HitsFor(Guid taskId) => _hits.Count(id => id == taskId);
        public override Task ReachedAsync(string boundary, Guid taskId, Guid identity, CancellationToken ct)
        {
            if (boundary == "completion-scan" && taskId != Guid.Empty)
                _hits.Add(taskId);
            return Task.CompletedTask;
        }
    }

    private static async Task LandDoesNotSatisfyCompletionNoteAsync()
    {
        await using var land = new LandingSafetyHarness();
        await land.InitializeAsync();
        await using var h = await CreateBridgeAsync(new() { AlwaysOn = false, ConnectionString = land.Schema.ConnectionString });
        land.Messages = h.Queue;
        await using (var db = land.CreateContext())
        {
            var task = await db.AgentTasks.SingleAsync(t => t.Id == land.Fixture.TaskId);
            task.ParentSessionId = h.SessionId;
            task.ReplyTo = AgentTaskReplyTo.Session;
            await db.SaveChangesAsync();
        }
        await land.AddSourceAsync();
        await land.RunAsync();
        await using var observer = land.CreateContext();
        var note = await observer.AgentTaskLandNotifications.SingleAsync(n => n.TaskId == land.Fixture.TaskId);
        var service = new AgentTaskLandNotificationService(
            new LandNotificationStore(observer), new EfUnitOfWork(observer), h.Queue, new CompletionNoteFlushQueue(),
            h.Runtime, TimeProvider.System);
        await service.ReconcileAsync(note.Id, CancellationToken.None);
        (await AgentTaskCheckService.HasCompletionNoteAsync(new AgentTaskCheckStore(observer), h.SessionId, land.Fixture.TaskId, CancellationToken.None))
            .ShouldBeFalse();
    }

    private static async Task CompletionWrongIdentityAsync()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var h = await CreateBridgeAsync(new() { AlwaysOn = false, ConnectionString = schema.ConnectionString });
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var taskId = Guid.NewGuid();
        var body = "Mutation complete.\n--- next stage ---\nnext: none\n" + DelegationReportFormatter.ReportToken(taskId, "done");
        await h.Queue.EnqueueAsync(h.SessionId, body, MessageSendMode.WhenIdle, CancellationToken.None,
            QueuedMessageOrigin.Delegation, sourceTaskId: taskId, deliverIfIdle: false);
        var queued = await db.SessionQueuedMessages.SingleAsync(m => m.SourceTaskId == taskId);
        StampParkedSentAttempt(queued);
        db.TranscriptEntries.Add(new TranscriptEntry
        {
            Id = Guid.NewGuid(), AgentSessionId = h.SessionId, Sequence = 5, Kind = TranscriptKinds.UserPrompt,
            Text = body.Replace(
                DelegationReportFormatter.ReportToken(taskId, "done"),
                DelegationReportFormatter.ReportToken(Guid.NewGuid(), "done")),
            CreatedAt = DateTime.UtcNow, Timestamp = DateTime.UtcNow,
        });
        db.TranscriptEntries.Add(new TranscriptEntry
        {
            Id = Guid.NewGuid(), AgentSessionId = h.SessionId, Sequence = 6,
            Kind = TranscriptKinds.TurnEnd, StopReason = TranscriptKinds.StopReasons.EndTurn,
            CreatedAt = DateTime.UtcNow, Timestamp = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
        var typed = h.Adapter.Inputs.Count;
        await h.Queue.OnTurnEndAsync(h.SessionId, CancellationToken.None);
        h.Adapter.Inputs.Count.ShouldBe(typed);
        await db.Entry(queued).ReloadAsync();
        queued.DeliveryVerdict.ShouldBeNull();
        queued.DeliveryVerdict.ShouldNotBe(DeliveryVerdict.LateConfirmed);
        queued.DeliveryVerdict.ShouldNotBe(DeliveryVerdict.Delivered);
    }

    private static async Task CompletionWrongSessionAsync()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var h = await CreateBridgeAsync(new() { AlwaysOn = false, ConnectionString = schema.ConnectionString });
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var taskId = Guid.NewGuid();
        var body = "Mutation complete.\n--- next stage ---\nnext: none\n" + DelegationReportFormatter.ReportToken(taskId, "done");
        await h.Queue.EnqueueAsync(h.SessionId, body, MessageSendMode.WhenIdle, CancellationToken.None,
            QueuedMessageOrigin.Delegation, sourceTaskId: taskId, deliverIfIdle: false);
        var queued = await db.SessionQueuedMessages.SingleAsync(m => m.SourceTaskId == taskId);
        StampParkedSentAttempt(queued);
        var other = Guid.NewGuid();
        db.AgentSessions.Add(new AgentSession { Id = other, CreatedAt = DateTime.UtcNow, LastSeenAt = DateTime.UtcNow });
        db.TranscriptEntries.Add(new TranscriptEntry
        {
            Id = Guid.NewGuid(), AgentSessionId = other, Sequence = 5, Kind = TranscriptKinds.UserPrompt,
            Text = queued.Body, CreatedAt = DateTime.UtcNow, Timestamp = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
        var typed = h.Adapter.Inputs.Count;
        await h.Queue.OnTurnEndAsync(h.SessionId, CancellationToken.None);
        h.Adapter.Inputs.Count.ShouldBe(typed);
        await db.Entry(queued).ReloadAsync();
        queued.DeliveryVerdict.ShouldBeNull();
        queued.DeliveryVerdict.ShouldNotBe(DeliveryVerdict.LateConfirmed);
        queued.DeliveryVerdict.ShouldNotBe(DeliveryVerdict.Delivered);
    }

    private static async Task LandWrongSessionAsync()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var h = await CreateBridgeAsync(new() { AlwaysOn = false, ConnectionString = schema.ConnectionString });
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var note = await LandReceiptFixture.SeedAsync(db, h.SessionId);
        var service = new AgentTaskLandNotificationService(
            new LandNotificationStore(db), new EfUnitOfWork(db), h.Queue, new CompletionNoteFlushQueue(),
            h.Runtime, TimeProvider.System);
        await service.ReconcileAsync(note.Id, CancellationToken.None);
        var queued = await db.SessionQueuedMessages.SingleAsync(m => m.Id == note.QueueMessageId);
        queued.Status = QueuedMessageStatus.Sent;
        queued.DeliveryAttempts = 1;
        queued.LastDeliveryBaselineSequence = 10;
        queued.LastDeliveryStartedAt = DateTime.UtcNow.AddSeconds(-1);
        var other = Guid.NewGuid();
        db.AgentSessions.Add(new AgentSession { Id = other, CreatedAt = DateTime.UtcNow, LastSeenAt = DateTime.UtcNow });
        db.TranscriptEntries.Add(new TranscriptEntry
        {
            Id = Guid.NewGuid(), AgentSessionId = other, Sequence = 11, Kind = TranscriptKinds.UserPrompt,
            Text = queued.Body, CreatedAt = DateTime.UtcNow, Timestamp = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
        await service.ReconcileAsync(note.Id, CancellationToken.None);
        await db.Entry(note).ReloadAsync();
        note.ConfirmedAt.ShouldBeNull();
        h.Adapter.Inputs.ShouldBeEmpty();
    }

    private static async Task LandWrongIdentityAsync()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var h = await CreateBridgeAsync(new() { AlwaysOn = false, ConnectionString = schema.ConnectionString });
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var note = await LandReceiptFixture.SeedAsync(db, h.SessionId);
        var service = new AgentTaskLandNotificationService(
            new LandNotificationStore(db), new EfUnitOfWork(db), h.Queue, new CompletionNoteFlushQueue(),
            h.Runtime, TimeProvider.System);
        await service.ReconcileAsync(note.Id, CancellationToken.None);
        var queued = await db.SessionQueuedMessages.SingleAsync(m => m.Id == note.QueueMessageId);
        queued.Status = QueuedMessageStatus.Sent;
        queued.DeliveryAttempts = 1;
        queued.LastDeliveryBaselineSequence = 10;
        queued.LastDeliveryStartedAt = DateTime.UtcNow.AddSeconds(-1);
        db.TranscriptEntries.Add(new TranscriptEntry
        {
            Id = Guid.NewGuid(), AgentSessionId = h.SessionId, Sequence = 11, Kind = TranscriptKinds.UserPrompt,
            Text = queued.Body.Replace(note.Id.ToString("N"), Guid.NewGuid().ToString("N")),
            CreatedAt = DateTime.UtcNow, Timestamp = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
        await service.ReconcileAsync(note.Id, CancellationToken.None);
        await db.Entry(note).ReloadAsync();
        note.ConfirmedAt.ShouldBeNull();
    }

    private static async Task LandPartialPromptAsync()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var h = await CreateBridgeAsync(new() { AlwaysOn = false, ConnectionString = schema.ConnectionString });
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var note = await LandReceiptFixture.SeedAsync(db, h.SessionId);
        var service = new AgentTaskLandNotificationService(
            new LandNotificationStore(db), new EfUnitOfWork(db), h.Queue, new CompletionNoteFlushQueue(),
            h.Runtime, TimeProvider.System);
        await service.ReconcileAsync(note.Id, CancellationToken.None);
        var queued = await db.SessionQueuedMessages.SingleAsync(m => m.Id == note.QueueMessageId);
        queued.Status = QueuedMessageStatus.Sent;
        queued.DeliveryAttempts = 1;
        queued.LastDeliveryBaselineSequence = 10;
        queued.LastDeliveryStartedAt = DateTime.UtcNow.AddSeconds(-1);
        db.TranscriptEntries.Add(new TranscriptEntry
        {
            Id = Guid.NewGuid(), AgentSessionId = h.SessionId, Sequence = 11, Kind = TranscriptKinds.UserPrompt,
            Text = queued.Body[..200] + queued.Body[^100..], CreatedAt = DateTime.UtcNow, Timestamp = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
        await service.ReconcileAsync(note.Id, CancellationToken.None);
        await db.Entry(note).ReloadAsync();
        note.ConfirmedAt.ShouldBeNull();
    }

    private static async Task LandStalePromptAsync()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var h = await CreateBridgeAsync(new() { AlwaysOn = false, ConnectionString = schema.ConnectionString });
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var note = await LandReceiptFixture.SeedAsync(db, h.SessionId);
        var service = new AgentTaskLandNotificationService(
            new LandNotificationStore(db), new EfUnitOfWork(db), h.Queue, new CompletionNoteFlushQueue(),
            h.Runtime, TimeProvider.System);
        await service.ReconcileAsync(note.Id, CancellationToken.None);
        var queued = await db.SessionQueuedMessages.SingleAsync(m => m.Id == note.QueueMessageId);
        queued.Status = QueuedMessageStatus.Sent;
        queued.DeliveryAttempts = 1;
        queued.LastDeliveryBaselineSequence = 10;
        queued.LastDeliveryStartedAt = DateTime.UtcNow.AddSeconds(-1);
        db.TranscriptEntries.Add(new TranscriptEntry
        {
            Id = Guid.NewGuid(), AgentSessionId = h.SessionId, Sequence = 10, Kind = TranscriptKinds.UserPrompt,
            Text = queued.Body, CreatedAt = DateTime.UtcNow, Timestamp = DateTime.UtcNow.AddMinutes(-1),
        });
        await db.SaveChangesAsync();
        await service.ReconcileAsync(note.Id, CancellationToken.None);
        await db.Entry(note).ReloadAsync();
        note.ConfirmedAt.ShouldBeNull();
    }

    private static async Task<(Guid SessionId, SessionQueuedMessage Queued, FakeAgentProtocolAdapter Adapter)>
        DispatchWorkerBriefAsync(
            PostLandMutationWorld world, BridgeQueueHarness h, MutationDispatchTestsCapture capture,
            bool busy = false)
    {
        var ready = busy
            ? new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)
            : null;
        capture.Configure = adapter =>
        {
            adapter.RegisterOnStart = h.Runtime;
            if (ready is not null) adapter.ReadyHold = ready;
            adapter.OnSubmitted = async submitted =>
            {
                if (adapter.StartedSessionId is not Guid sid) return;
                await InsertWorkerTranscriptAsync(world.Host.Schema.ConnectionString, sid, submitted);
            };
        };

        using (var scope = h.Provider.CreateScope())
            await scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>().TickAsync(default);

        Guid sessionId = Guid.Empty;
        await UntilAsync(async () =>
        {
            await using var db = world.Host.CreateContext();
            var task = await db.AgentTasks.SingleAsync(t => t.Id == world.TaskId);
            if (task.Status == AgentTaskStatus.Failed)
                throw new InvalidOperationException(task.FailureReason ?? "dispatch failed");
            if (task.AgentSessionId is not Guid id) return false;
            sessionId = id;
            return true;
        }, "dispatcher did not persist a worker session");

        if (busy)
        {
            await SetWorkingAsync(h, world.Host.Schema.ConnectionString, sessionId, true);
            ready!.TrySetResult(true);
        }

        await h.Provider.GetRequiredService<AgentSessionLaunchQueue>()
            .WaitForIdleAsync(TimeSpan.FromSeconds(15), default);

        await using var observer = world.Host.CreateContext();
        var launched = await observer.AgentTasks.SingleAsync(t => t.Id == world.TaskId);
        launched.Status.ShouldBe(AgentTaskStatus.Dispatched, launched.FailureReason);
        launched.AgentSessionId.ShouldBe(sessionId);
        launched.SourceLandingOperationId.ShouldBe(world.Operation);
        launched.SourceLandingSha.ShouldBe(world.Host.Fixture.SeedSha);
        var queued = await observer.SessionQueuedMessages.SingleAsync(m => m.ExecutionTaskId == world.TaskId);
        queued.Origin.ShouldBe(QueuedMessageOrigin.Delegation);
        queued.AgentSessionId.ShouldBe(sessionId);
        var durable = queued.Body;
        if (!durable.Contains("SourceLanding", StringComparison.Ordinal))
        {
            queued.Body.ShouldContain("YOUR BRIEF IS NOT IN THIS MESSAGE");
            var spill = Path.Combine(launched.WorkingDirectory!, ".antiphon",
                $"task-{DelegationReportFormatter.Short(launched.Id)}-brief.md");
            File.Exists(spill).ShouldBeTrue();
            durable = await File.ReadAllTextAsync(spill);
        }
        durable.ShouldContain("SourceLanding");
        durable.ShouldContain(world.Operation.ToString("D"));
        durable.ShouldContain(world.Host.Fixture.SeedSha);
        capture.Adapters.ShouldHaveSingleItem().Started.ShouldBeTrue();
        return (sessionId, queued, capture.Adapters[0]);
    }

    private static async Task InsertWorkerTranscriptAsync(string connection, Guid sessionId, string submitted)
    {
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(connection));
        var seq = ((await db.TranscriptEntries.Where(t => t.AgentSessionId == sessionId)
            .MaxAsync(t => (long?)t.Sequence)) ?? 0) + 1;
        db.TranscriptEntries.Add(new TranscriptEntry
        {
            Id = Guid.NewGuid(), AgentSessionId = sessionId, Sequence = seq,
            Kind = TranscriptKinds.UserPrompt, Text = submitted,
            CreatedAt = DateTime.UtcNow, Timestamp = DateTime.UtcNow,
        });
        db.TranscriptEntries.Add(new TranscriptEntry
        {
            Id = Guid.NewGuid(), AgentSessionId = sessionId, Sequence = seq + 1,
            Kind = TranscriptKinds.TurnEnd, StopReason = TranscriptKinds.StopReasons.EndTurn,
            CreatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    // This family models a supported Claude caller, including its generation-bound dialog observation.
    private static Task<BridgeQueueHarness> CreateBridgeAsync(BridgeQueueHarness.HarnessOptions options) =>
        BridgeQueueHarness.CreateAsync(options with { ClaudeDialogObservation = true });

    private static BridgeQueueHarness.HarnessOptions DispatchOptions(
        PostLandMutationWorld world, MutationDispatchTestsCapture capture) => new()
    {
        AlwaysOn = false,
        ConnectionString = world.Host.Schema.ConnectionString,
        ConfigureServices = services =>
        {
            services.RemoveAll<IWorktreeManager>();
            services.RemoveAll<IAgentProtocolAdapterFactory>();
            services.RemoveAll<ISessionRunnerClient>();
            services.AddSingleton<ISessionRunnerClient>(world.Runner);
            services.AddSingleton<ILandingGit>(world.Host.Fixture.Git);
            services.AddDelegationWorktreeGraph(new GitSettings { WorktreeBasePath = Path.Combine(world.Host.Fixture.Root, "trees") });
            services.AddSingleton(world.Runner);
            // CARD-0604 D-19: custody support, custody reads and verification removal now
            // resolve through the TASK's runner id, so the world needs a directory, not a
            // bare client. This one has a single runner and everything resolves to it.
            services.AddSingleton<ISessionRunnerDirectory>(new SingleRunnerDirectory(world.Runner));
            services.AddScoped<ISourceLandingAdmissionStore, SourceLandingAdmissionStore>();
            services.AddScoped<IUnitOfWork, EfUnitOfWork>();
            services.AddScoped<IAdvisoryLocks, EfAdvisoryLocks>();
            services.AddScoped<SourceLandingAdmission>();
            services.AddScoped<VerificationExecutionService>();
            services.AddScoped<IVerificationExecutionStore, VerificationExecutionStore>();
            services.AddScoped<ISetBasedWriter, EfSetBasedWriter>();
            services.TryAddScoped<IAgentTaskStore, AgentTaskStore>();
            services.AddScoped<AgentTaskService>();
            services.AddPhase9DispatcherStore();
            services.AddScoped<AgentTaskDispatcher>();
            services.AddSingleton<IDelegateSessionStopper, RecordingSessionStopper>();
            services.AddSingleton<IAgentProtocolAdapterFactory>(capture);
            services.AddSingleton<DelegationWorkspaceResolver>();
        },
    };

    private static DateTime EligibleInterruptedAt() => DateTime.UtcNow.AddSeconds(-40);

    private static void StampParkedSentAttempt(SessionQueuedMessage queued, long baseline = 4)
    {
        queued.Status = QueuedMessageStatus.Sent;
        queued.DeliveryAttempts = 3;
        queued.DeliveryVerdict = null;
        queued.DeliveryVerdictAt = null;
        queued.LastDeliveryStartedAt = EligibleInterruptedAt();
        queued.LastDeliveryBaselineSequence = baseline;
    }

    // A fresh scan owns recovery of stored notes. Advance only its clock to the first
    // retry, leaving the queue timers and the legacy worker's sweep clock alone.
    private static async Task<AgentTaskLandNotification> ScanCompletionAsync(SettledMutation settled)
    {
        await using var db = settled.World.Host.CreateContext();
        var note = await db.AgentTaskLandNotifications.SingleAsync(n => n.TaskId == settled.World.TaskId);
        var now = DateTime.UtcNow;
        if (note.State == LandNotificationState.RetryPending)
        {
            note.NextAttemptAt.ShouldBe(note.LastErrorAt.ShouldNotBeNull().AddSeconds(5));
            if (note.NextAttemptAt > now) now = note.NextAttemptAt;
        }
        var bridge = settled.Bridge;
        await using var services = new ServiceCollection()
            .AddScoped(_ => settled.World.Host.CreateContext())
            .AddSingleton<TimeProvider>(new FakeTimeProvider(new DateTimeOffset(now)))
            .AddSingleton(bridge.Queue)
            .AddSingleton(bridge.Runtime)
            .AddSingleton(bridge.Provider.GetRequiredService<CompletionNoteFlushQueue>())
            .AddLandNotificationPorts().AddScoped<AgentTaskLandNotificationService>()
            .BuildServiceProvider();
        using var scanner = new AgentTaskLandNotificationHostedService(
            services.GetRequiredService<IServiceScopeFactory>(), NullLogger<AgentTaskLandNotificationHostedService>.Instance);
        await scanner.ScanLandNotificationsOnceAsync(default);
        await db.Entry(note).ReloadAsync();
        note.QueueMessageId.ShouldNotBeNull(note.LastErrorCode);
        return note;
    }

    private static async Task<CompletionNoteWorkHostedService> StartCompletionRecoveryAsync(BridgeQueueHarness h)
    {
        var hosted = new CompletionNoteWorkHostedService(
            h.Provider.GetRequiredService<IServiceScopeFactory>(),
            new CompletionNoteFlushQueue(),
            new SpecialistFailureQueue(),
            TimeProvider.System,
            NullLogger<CompletionNoteWorkHostedService>.Instance);
        await hosted.StartAsync(CancellationToken.None);
        return hosted;
    }

    private static async Task StampDiscoveryClosedAsync(AppDbContext db, Guid rowId)
    {
        var updated = await db.SessionQueuedMessages.Where(m => m.Id == rowId
                && m.ChannelOutboundDeliveryId == null
                && m.ChannelReplySettledAt == null
                && m.ChannelReplyDiscoveryClosedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.ChannelReplyDiscoveryClosedAt, DateTime.UtcNow));
        updated.ShouldBe(1);
    }

    private static async Task UntilAsync(Func<Task<bool>> condition, string because, int seconds = 20)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        while (!budget.Token.IsCancellationRequested)
        {
            if (await condition()) return;
            try { await Task.Delay(50, budget.Token); }
            catch (OperationCanceledException) { break; }
        }

        throw new TimeoutException(because);
    }

    private sealed class DeliveryCut(string cut) : LandDeliveryBoundary
    {
        public bool ReceiptSaveReached { get; private set; }

        public override bool DropWakeup(string boundary, Guid identity) =>
            cut == "lost-wakeup" && boundary == "completion";

        public override Task ReachedAsync(string boundary, Guid taskId, Guid identity, CancellationToken ct)
        {
            if (cut == "receipt-before-save" && boundary == "receipt-before-save")
            {
                ReceiptSaveReached = true;
                return Task.FromException(new IOException("owned receipt save failure"));
            }

            return (cut, boundary) switch
            {
                ("before-enqueue", "before-enqueue") => Task.FromException(new IOException("owned enqueue failure")),
                ("queue-inserted", "queue-inserted") => Task.FromException(new IOException("owned queue-ack failure")),
                _ => Task.CompletedTask,
            };
        }
    }
}
