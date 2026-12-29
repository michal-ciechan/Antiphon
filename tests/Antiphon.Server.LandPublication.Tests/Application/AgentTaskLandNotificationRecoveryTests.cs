using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Orchestration;
using Antiphon.SessionRunner.Contracts;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed partial class AgentTaskLandNotificationRecoveryTests
{
    [Test]
    public async Task C488_ApprovalReceiptDestinationImmutable() => await C467_V08_DestinationSnapshotsRemainOwed("destination-edit");

    [Test]
    public async Task C488_ApprovalReceiptQueueKeyRequired() => await KeyedQueueRace.Value;

    [Test]
    public async Task C488_ApprovalReceiptKeyCollisionRefuses() => await KeyedQueueRace.Value;

    [Test]
    public async Task C488_PreOperationReceiptUsesRequest()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var h = await ClaudeDialogFixture.CreateBridgeAsync(new() { AlwaysOn = false, ConnectionString = schema.ConnectionString });
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var note = await LandReceiptFixture.SeedAsync(db, h.SessionId, detail: "reviewed_source_mismatch expected=aaa local=aaa remote=bbb candidate=bbb");
        note.Body.ShouldContain("expected=");
        await new AgentTaskLandNotificationService(
            new LandNotificationStore(db), new EfUnitOfWork(db), h.Queue, new CompletionNoteFlushQueue(),
            h.Runtime, TimeProvider.System).ReconcileAsync(note.Id, CancellationToken.None);
        await db.Entry(note).ReloadAsync();
        (await db.SessionQueuedMessages.SingleAsync(m => m.Id == note.QueueMessageId)).Body.ShouldContain("expected=");
    }

    [Test]
    [Arguments("none")]
    [Arguments("missing")]
    [Arguments("stopped")]
    [Arguments("failed")]
    [Arguments("deleted")]
    [Arguments("destination-edit")]
    public async Task C467_V08_DestinationSnapshotsRemainOwed(string state)
    {
        if (state is "none" or "missing" or "stopped" or "failed")
        {
            await LandNotificationDestinationAssertions.AssertDestinationAsync(state);
            return;
        }

        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var h = await ClaudeDialogFixture.CreateBridgeAsync(new() { AlwaysOn = false, ConnectionString = schema.ConnectionString });
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var destination = h.SessionId;
        var note = await LandReceiptFixture.SeedAsync(db, destination);
        if (state == "deleted") await db.AgentSessions.Where(s => s.Id == destination).ExecuteDeleteAsync();
        if (state == "destination-edit") await db.AgentTasks.Where(t => t.Id == note.TaskId).ExecuteUpdateAsync(s => s.SetProperty(t => t.ParentSessionId, (Guid?)Guid.NewGuid()));
        await new AgentTaskLandNotificationService(
            new LandNotificationStore(db), new EfUnitOfWork(db), h.Queue, new CompletionNoteFlushQueue(),
            h.Runtime, TimeProvider.System).ReconcileAsync(note.Id, CancellationToken.None);
        await db.Entry(note).ReloadAsync();
        note.ParentSessionId.ShouldBe(destination); note.ConfirmedAt.ShouldBeNull();
        note.State.ShouldBe(state == "destination-edit" ? LandNotificationState.AwaitingReceipt : LandNotificationState.DestinationUnavailable);
        if (state == "destination-edit") (await db.SessionQueuedMessages.SingleAsync(m => m.Id == note.QueueMessageId)).AgentSessionId.ShouldBe(destination);
        else note.QueueMessageId.ShouldBeNull();
        h.Adapter.Inputs.ShouldBeEmpty();
    }

    [Test]
    public async Task C467_V10_BootScanFairnessAndClearedPending()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var h = await ClaudeDialogFixture.CreateBridgeAsync(new() { AlwaysOn = false, ConnectionString = schema.ConnectionString,
            ConfigureServices = services => { services.AddSingleton<CompletionNoteFlushQueue>(); services.AddLandNotificationPorts().AddScoped<AgentTaskLandNotificationService>(); } });
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var notes = new List<AgentTaskLandNotification>();
        for (var i = 0; i < 263; i++) notes.Add(await LandReceiptFixture.SeedAsync(db, h.SessionId, save: false));
        await db.SaveChangesAsync();
        var ordered = notes.OrderBy(n => n.Id).ToArray();
        ordered[0].ParentSessionId = null; // Poison head, whose missing destination must not starve later pages.
        ordered[50].NextAttemptAt = DateTime.UtcNow.AddHours(1);
        ordered[140].State = LandNotificationState.Confirmed; ordered[140].ConfirmedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        var expected = notes.Where(n => n.Id != ordered[0].Id && n.Id != ordered[50].Id && n.Id != ordered[140].Id).Select(n => n.Id).ToArray();
        var worker = new AgentTaskLandNotificationHostedService(h.Provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<AgentTaskLandNotificationHostedService>.Instance);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await worker.StartAsync(stop.Token);
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(60);
            while (DateTime.UtcNow < deadline && await db.AgentTaskLandNotifications.CountAsync(n => expected.Contains(n.Id) && n.QueueMessageId != null) < expected.Length)
                await Task.Delay(100, stop.Token);
            (await db.AgentTaskLandNotifications.CountAsync(n => expected.Contains(n.Id) && n.QueueMessageId != null)).ShouldBe(expected.Length);
            (await db.AgentTasks.CountAsync(t => t.LandRequestedAt != null)).ShouldBe(0);
            (await db.SessionQueuedMessages.CountAsync(m => m.SourceLandNotificationId != null)).ShouldBe(expected.Length);
        }
        finally { await worker.StopAsync(CancellationToken.None); worker.Dispose(); }
        h.Adapter.Inputs.ShouldBeEmpty("this test proves hosted handoff, not caller receipt");
    }

    [Test]
    public async Task C467_V14_LandNotesDoNotCountAsReports()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var h = await ClaudeDialogFixture.CreateBridgeAsync(new() { AlwaysOn = false, ConnectionString = schema.ConnectionString });
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var note = await LandReceiptFixture.SeedAsync(db, h.SessionId, detail: "immutable Land outcome for report-consumer controls");
        await new AgentTaskLandNotificationService(
            new LandNotificationStore(db), new EfUnitOfWork(db), h.Queue, new CompletionNoteFlushQueue(),
            h.Runtime, TimeProvider.System).ReconcileAsync(note.Id, CancellationToken.None);
        var row = await db.SessionQueuedMessages.SingleAsync(m => m.Id == note.QueueMessageId);
        row.ConversationKey = $"task:{note.TaskId:N}"; row.HoldUntil = DateTime.UtcNow.AddHours(1);
        // Adversarial digest equality ensures the Land exclusion, rather than a digest mismatch, protects the row.
        row.ContentDigest = DelegationNoteDigest.Compute("ordinary report");
        var body = row.Body; var digest = row.ContentDigest; var hold = row.HoldUntil;
        (await db.AgentTasks.SingleAsync(t => t.Id == note.TaskId)).Result = "ordinary report";
        await db.SaveChangesAsync();
        await db.Entry(row).ReloadAsync(); hold = row.HoldUntil;
        (await h.Queue.TryApplyDistillationAsync(new DistillRequest(note.TaskId, row.Id, DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow.AddMinutes(1), OutputDistillerMode.Apply), digest!, "replacement summary", CancellationToken.None)).ShouldBe("identity");
        (await AgentTaskCheckService.HasCompletionNoteAsync(new AgentTaskCheckStore(db), h.SessionId, note.TaskId, CancellationToken.None)).ShouldBeFalse();
        var tasks = new AgentTaskService(new AgentTaskStore(db), new DelegationWorkspaceResolver(NullLogger<DelegationWorkspaceResolver>.Instance), Options.Create(new DelegationSettings()),
            new MockEventBus(), new RecordingSessionStopper(), TimeProvider.System, NullLogger<AgentTaskService>.Instance);
        await tasks.GetAsync(note.TaskId, CancellationToken.None, h.SessionId); await tasks.MarkReadAsync(note.TaskId, CancellationToken.None);
        await new OutputDistillationService(new OutputDistillationStore(db), new EfUnitOfWork(db),
            new EfSetBasedWriter(db), null!, Options.Create(new DelegationSettings()), TimeProvider.System,
            NullLogger<OutputDistillationService>.Instance,
            new SpecialistTaskRunner(new SpecialistTaskStore(db), new EfUnitOfWork(db), new EfSetBasedWriter(db), TimeProvider.System, NullLogger<OutputDistillationService>.Instance))
            .ReleaseHoldAsync(row.Id, CancellationToken.None);
        await db.Entry(row).ReloadAsync(); await db.Entry(note).ReloadAsync();
        row.Body.ShouldBe(body); row.ContentDigest.ShouldBe(digest); row.HoldUntil.ShouldBe(hold); note.ConfirmedAt.ShouldBeNull();
        row.HoldUntil = null; await db.SaveChangesAsync();
        await h.Queue.OnTurnEndAsync(h.SessionId, CancellationToken.None);
        await db.Entry(row).ReloadAsync(); row.Body.ShouldBe(body);
        h.Adapter.SubmittedBodies.ShouldContain(body);
        (await db.AgentTaskEvents.AnyAsync(e => e.AgentTaskId == note.TaskId && e.Type == AgentTaskEventType.NoteShrunk)).ShouldBeFalse();
        await h.Queue.EnqueueAsync(h.SessionId, "ordinary report", MessageSendMode.WhenIdle, CancellationToken.None,
            QueuedMessageOrigin.Delegation, $"task:{note.TaskId:N}", note.TaskId, DelegationNoteDigest.Compute("ordinary report"), deliverIfIdle: false);
        (await AgentTaskCheckService.HasCompletionNoteAsync(new AgentTaskCheckStore(db), h.SessionId, note.TaskId, CancellationToken.None)).ShouldBeTrue();
        (await db.SessionQueuedMessages.CountAsync(m => m.SourceTaskId == note.TaskId)).ShouldBe(2);
    }
    [Test]
    public async Task C467_V09_KeyedQueueRacesAndDistinctEvents() => await KeyedQueueRace.Value;

    // One two-process race answers the three tests that name it: they assert the same body, and it starts two test hosts.
    private static readonly Lazy<Task> KeyedQueueRace = new(RunKeyedQueueRaceAsync);

    private static async Task RunKeyedQueueRaceAsync()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var first = await ClaudeDialogFixture.CreateBridgeAsync(new() { AlwaysOn = false, ConnectionString = schema.ConnectionString });
        await using var second = await ClaudeDialogFixture.CreateBridgeAsync(new() { AlwaysOn = false, ConnectionString = schema.ConnectionString });
        var notification = Guid.NewGuid();
        var task = Guid.NewGuid();
        await first.Queue.EnqueueAsync(first.SessionId, "ordinary adversarial report", MessageSendMode.WhenIdle, CancellationToken.None,
            QueuedMessageOrigin.Delegation, sourceTaskId: task, contentDigest: "digest", deliverIfIdle: false);
        var (firstId, secondId) = await LandQueueRaceWorker.RunPairAsync(schema.ConnectionString, first.SessionId, task, notification);
        firstId.ShouldNotBe(Guid.Empty);
        firstId.ShouldBe(secondId);
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        (await db.SessionQueuedMessages.CountAsync(m => m.SourceLandNotificationId == notification)).ShouldBe(1);
        await Should.ThrowAsync<ConflictException>(() => first.Queue.EnqueueAsync(second.SessionId, "immutable keyed body", MessageSendMode.WhenIdle,
            CancellationToken.None, QueuedMessageOrigin.Delegation, sourceTaskId: task, contentDigest: "digest", deliverIfIdle: false, sourceLandNotificationId: notification));
        await first.Queue.EnqueueAsync(first.SessionId, "immutable keyed body", MessageSendMode.WhenIdle,
            CancellationToken.None, QueuedMessageOrigin.Delegation, sourceTaskId: task, contentDigest: "digest", deliverIfIdle: false, sourceLandNotificationId: Guid.NewGuid());
        (await db.SessionQueuedMessages.CountAsync(m => m.SourceTaskId == task)).ShouldBe(3);
        db.SessionQueuedMessages.Add(new SessionQueuedMessage { Id = Guid.NewGuid(), AgentSessionId = first.SessionId,
            SourceLandNotificationId = notification, Body = "duplicate", CreatedAt = DateTime.UtcNow });
        await Should.ThrowAsync<DbUpdateException>(() => db.SaveChangesAsync());
        first.Adapter.Inputs.ShouldBeEmpty();
        second.Adapter.Inputs.ShouldBeEmpty();
    }

    [Test]
    [Arguments(SessionStatus.Running)]
    [Arguments(SessionStatus.Stopped)]
    [Arguments(SessionStatus.Failed)]
    public async Task C481_Recovery_rejects_a_keyed_row_with_a_different_destination(SessionStatus callerStatus) =>
        await AssertRecoveredIdentityMismatchAsync(callerStatus, differentDestination: true);

    [Test]
    [Arguments(SessionStatus.Running)]
    [Arguments(SessionStatus.Stopped)]
    [Arguments(SessionStatus.Failed)]
    public async Task C481_Recovery_rejects_a_keyed_row_with_a_different_digest(SessionStatus callerStatus) =>
        await AssertRecoveredIdentityMismatchAsync(callerStatus, differentDestination: false);

    private static async Task AssertRecoveredIdentityMismatchAsync(SessionStatus callerStatus, bool differentDestination)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var caller = await ClaudeDialogFixture.CreateBridgeAsync(new() { AlwaysOn = false, ConnectionString = schema.ConnectionString });
        await using var other = await ClaudeDialogFixture.CreateBridgeAsync(new() { AlwaysOn = false, ConnectionString = schema.ConnectionString });
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var note = await LandReceiptFixture.SeedAsync(db, caller.SessionId);
        var destination = differentDestination ? other.SessionId : caller.SessionId;
        var digest = differentDestination ? note.ContentDigest : DelegationNoteDigest.Compute("different recovered payload");
        (destination != note.ParentSessionId).ShouldBe(differentDestination);
        (digest != note.ContentDigest).ShouldBe(!differentDestination);

        // Insert once, before recovery, while no keyed row exists. This does not exercise
        // enqueue's collision guard: ReconcileAsync must validate the recovered identity itself.
        await caller.Queue.EnqueueAsync(destination, note.Body, MessageSendMode.WhenIdle, CancellationToken.None,
            QueuedMessageOrigin.Delegation, sourceTaskId: note.TaskId, contentDigest: digest,
            deliverIfIdle: false, sourceLandNotificationId: note.Id);
        var row = await db.SessionQueuedMessages.SingleAsync(m => m.SourceLandNotificationId == note.Id);
        row.Status = QueuedMessageStatus.Sent;
        row.DeliveryVerdict = DeliveryVerdict.Delivered;
        row.DeliveryAttempts = 1;
        row.LastDeliveryBaselineSequence = 10;
        row.LastDeliveryStartedAt = DateTime.UtcNow.AddSeconds(-1);
        // Keep every receipt precondition satisfied except the one identity comparison.
        // In particular, body equality must not mask a missing digest guard.
        db.TranscriptEntries.Add(new TranscriptEntry { Id = Guid.NewGuid(), AgentSessionId = caller.SessionId,
            Sequence = 11, Kind = TranscriptKinds.UserPrompt, Text = note.Body,
            Timestamp = DateTime.UtcNow, CreatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        await db.Entry(row).ReloadAsync();
        await db.AgentSessions.Where(s => s.Id == caller.SessionId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, callerStatus));
        (await db.AgentTaskLandNotifications.AsNoTracking().SingleAsync(n => n.Id == note.Id)).QueueMessageId.ShouldBeNull();

        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var enqueueBoundary = new FailedInsert();
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            await using var recoveredDb = new AppDbContext(options);
            var recovery = new AgentTaskLandNotificationService(new LandNotificationStore(recoveredDb), new EfUnitOfWork(recoveredDb), caller.Queue,
                new CompletionNoteFlushQueue(), caller.Runtime, clock, enqueueBoundary);
            await recovery.ReconcileAsync(note.Id, CancellationToken.None);
            var saved = await recoveredDb.AgentTaskLandNotifications.AsNoTracking().SingleAsync(n => n.Id == note.Id);
            saved.QueueMessageId.ShouldBeNull("a mismatched recovered identity must never be linked");
            saved.EnqueuedAt.ShouldBeNull();
            saved.ConfirmedAt.ShouldBeNull();
            saved.ConfirmingPromptSequence.ShouldBeNull();
            saved.State.ShouldBe(LandNotificationState.RetryPending);
            saved.LastErrorCode.ShouldBe("notification_reconcile_failed:ConflictException");
            saved.EnqueueAttempts.ShouldBe(attempt);
            saved.ParentSessionId.ShouldBe(caller.SessionId);
            saved.Body.ShouldBe(note.Body);
            saved.ContentDigest.ShouldBe(note.ContentDigest);

            var rows = await recoveredDb.SessionQueuedMessages.AsNoTracking()
                .Where(m => m.SourceLandNotificationId == note.Id || m.SourceTaskId == note.TaskId).ToListAsync();
            var retained = rows.ShouldHaveSingleItem("recovery must neither replace nor duplicate the rejected row");
            retained.Id.ShouldBe(row.Id);
            retained.SourceLandNotificationId.ShouldBe(note.Id);
            retained.AgentSessionId.ShouldBe(destination);
            retained.ContentDigest.ShouldBe(digest);
            retained.Body.ShouldBe(note.Body);
            retained.Sequence.ShouldBe(row.Sequence);
            retained.Status.ShouldBe(QueuedMessageStatus.Sent);
            retained.DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);
            retained.DeliveryAttempts.ShouldBe(1);
            retained.LastDeliveryBaselineSequence.ShouldBe(10);
            retained.LastDeliveryStartedAt.ShouldBe(row.LastDeliveryStartedAt);
            (await recoveredDb.AgentSessions.SingleAsync(s => s.Id == caller.SessionId)).Status.ShouldBe(callerStatus);
            enqueueBoundary.Calls.ShouldBe(0);
            caller.Adapter.Inputs.ShouldBeEmpty();
            caller.Adapter.SubmittedBodies.ShouldBeEmpty();
            other.Adapter.Inputs.ShouldBeEmpty();
            other.Adapter.SubmittedBodies.ShouldBeEmpty();
            clock.SetUtcNow(saved.NextAttemptAt);
        }
    }

    [Test]
    [Arguments(1, 5)] [Arguments(2, 10)] [Arguments(3, 20)] [Arguments(4, 40)]
    [Arguments(5, 80)] [Arguments(6, 160)] [Arguments(7, 300)] [Arguments(8, 300)]
    public async Task C467_V08_RetryAndDestinationMatrix(int attempt, int seconds)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var h = await ClaudeDialogFixture.CreateBridgeAsync(new() { AlwaysOn = false, ConnectionString = schema.ConnectionString });
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var note = await LandReceiptFixture.SeedAsync(db, h.SessionId);
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var boundary = new FailedInsert();
        var service = new AgentTaskLandNotificationService(
            new LandNotificationStore(db), new EfUnitOfWork(db), h.Queue, new CompletionNoteFlushQueue(),
            h.Runtime, clock, boundary);
        for (var i = 0; i < attempt; i++)
        {
            await service.ReconcileAsync(note.Id, CancellationToken.None);
            note = await db.AgentTaskLandNotifications.SingleAsync(n => n.Id == note.Id);
            if (i + 1 < attempt) clock.SetUtcNow(note.NextAttemptAt);
        }
        note.EnqueueAttempts.ShouldBe(attempt);
        note.NextAttemptAt.ShouldBe(clock.GetUtcNow().UtcDateTime.AddSeconds(seconds), TimeSpan.FromMicroseconds(1));
        note.State.ShouldBe(LandNotificationState.RetryPending); note.ConfirmedAt.ShouldBeNull();
        note.LastErrorCode.ShouldContain("IOException"); note.QueueMessageId.ShouldBeNull();
        await service.ReconcileAsync(note.Id, CancellationToken.None);
        boundary.Calls.ShouldBe(attempt, "not-yet-due retry does not attempt enqueue");
        clock.SetUtcNow(note.NextAttemptAt);
        await new AgentTaskLandNotificationService(
            new LandNotificationStore(db), new EfUnitOfWork(db), h.Queue, new CompletionNoteFlushQueue(),
            h.Runtime, clock).ReconcileAsync(note.Id, CancellationToken.None);
        await db.Entry(note).ReloadAsync(); note.QueueMessageId.ShouldNotBeNull();
        var row = await db.SessionQueuedMessages.SingleAsync(m => m.Id == note.QueueMessageId);
        row.SourceLandNotificationId.ShouldBe(note.Id); row.SourceTaskId.ShouldBe(note.TaskId);
        row.ContentDigest.ShouldBe(note.ContentDigest); row.NoteHeader.ShouldBe(note.Body.Split('\n')[0]);
        h.Adapter.Inputs.ShouldBeEmpty();
    }

    [Test]
    public async Task C550_Keyed_enqueue_returns_the_existing_row_and_records_the_boundary()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var boundary = new RecordingBoundary();
        await using var h = await ClaudeDialogFixture.CreateBridgeAsync(new() { AlwaysOn = false, ConnectionString = schema.ConnectionString,
            ConfigureServices = services => services.AddSingleton<LandDeliveryBoundary>(boundary) });
        var task = Guid.NewGuid(); var notification = Guid.NewGuid();
        Guid first = Guid.Empty, second = Guid.Empty;
        await h.Queue.EnqueueAsync(h.SessionId, "immutable keyed body", MessageSendMode.WhenIdle, CancellationToken.None,
            QueuedMessageOrigin.Delegation, sourceTaskId: task, contentDigest: "digest", deliverIfIdle: false,
            sourceLandNotificationId: notification, onCreated: id => first = id);
        first.ShouldNotBe(Guid.Empty);
        // The match arm: same key, same session, same digest. It must hand back the existing row, not conflict or insert.
        await Should.NotThrowAsync(() => h.Queue.EnqueueAsync(h.SessionId, "immutable keyed body", MessageSendMode.WhenIdle, CancellationToken.None,
            QueuedMessageOrigin.Delegation, sourceTaskId: task, contentDigest: "digest", deliverIfIdle: false,
            sourceLandNotificationId: notification, onCreated: id => second = id));
        second.ShouldBe(first, "the keyed match arm returns the existing row's id");
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        (await db.SessionQueuedMessages.CountAsync(m => m.SourceLandNotificationId == notification)).ShouldBe(1);
        (await db.SessionQueuedMessages.CountAsync(m => m.SourceTaskId == task)).ShouldBe(1);
        boundary.Reached.Where(r => r.Boundary == "queue-key-absent").ShouldHaveSingleItem().Identity.ShouldBe(notification);
        var reused = boundary.Reached.Where(r => r.Boundary == "queue-existing-key").ShouldHaveSingleItem();
        reused.Identity.ShouldBe(first);
        reused.TaskId.ShouldBe(task);
        boundary.Reached.Count(r => r.Boundary == "queue-inserted").ShouldBe(0, "no afterLandQueueInsert callback was supplied");
        h.Adapter.Inputs.ShouldBeEmpty();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C550_Recovery_prelink_records_queue_existing_key_after_the_link_is_saved(bool observerThrows)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var caller = await ClaudeDialogFixture.CreateBridgeAsync(new() { AlwaysOn = false, ConnectionString = schema.ConnectionString });
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var note = await LandReceiptFixture.SeedAsync(db, caller.SessionId);
        // CARD-0481 F3 shape: the producer committed the keyed row and died before the outbox link.
        await caller.Queue.EnqueueAsync(caller.SessionId, note.Body, MessageSendMode.WhenIdle, CancellationToken.None,
            QueuedMessageOrigin.Delegation, sourceTaskId: note.TaskId, contentDigest: note.ContentDigest,
            deliverIfIdle: false, sourceLandNotificationId: note.Id);
        var row = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.SourceLandNotificationId == note.Id);
        (await db.AgentTaskLandNotifications.AsNoTracking().SingleAsync(n => n.Id == note.Id)).QueueMessageId.ShouldBeNull();

        var boundary = new RecordingBoundary();
        if (observerThrows) boundary.Throw.Add("queue-existing-key");
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using (var recoveredDb = new AppDbContext(options))
            await new AgentTaskLandNotificationService(
                new LandNotificationStore(recoveredDb), new EfUnitOfWork(recoveredDb), caller.Queue, new CompletionNoteFlushQueue(),
                caller.Runtime, clock, boundary)
                .ReconcileAsync(note.Id, CancellationToken.None);

        var saved = await db.AgentTaskLandNotifications.AsNoTracking().SingleAsync(n => n.Id == note.Id);
        saved.QueueMessageId.ShouldBe(row.Id, "the link is saved before the observer runs");
        saved.EnqueuedAt.ShouldBe(row.CreatedAt);
        saved.State.ShouldBe(LandNotificationState.AwaitingReceipt);
        saved.ConfirmedAt.ShouldBeNull();
        saved.EnqueueAttempts.ShouldBe(observerThrows ? 1 : 0);
        saved.LastErrorCode.ShouldBe(observerThrows ? "notification_reconcile_failed:IOException" : null);
        boundary.Reached.ToArray().ShouldBe(new[] { ("queue-existing-key", note.TaskId, row.Id) }, "one reuse observation, no enqueue boundaries");
        (await db.SessionQueuedMessages.AsNoTracking().CountAsync(m => m.SourceLandNotificationId == note.Id || m.SourceTaskId == note.TaskId)).ShouldBe(1);
        caller.Adapter.Inputs.ShouldBeEmpty();

        // A later scan of the linked note neither repeats the observation nor enqueues.
        boundary.Throw.Clear();
        await using (var scannedDb = new AppDbContext(options))
            await new AgentTaskLandNotificationService(
                new LandNotificationStore(scannedDb), new EfUnitOfWork(scannedDb), caller.Queue, new CompletionNoteFlushQueue(),
                caller.Runtime, clock, boundary)
                .ReconcileAsync(note.Id, CancellationToken.None);
        boundary.Reached.Count.ShouldBe(1);
        (await db.AgentTaskLandNotifications.AsNoTracking().SingleAsync(n => n.Id == note.Id)).EnqueueAttempts.ShouldBe(observerThrows ? 1 : 0);
        (await db.SessionQueuedMessages.AsNoTracking().CountAsync(m => m.SourceTaskId == note.TaskId)).ShouldBe(1);
        caller.Adapter.Inputs.ShouldBeEmpty();
    }

    private sealed class RecordingBoundary : LandDeliveryBoundary
    {
        public List<(string Boundary, Guid TaskId, Guid Identity)> Reached { get; } = [];
        public HashSet<string> Throw { get; } = [];
        public override Task ReachedAsync(string boundary, Guid taskId, Guid identity, CancellationToken ct)
        {
            lock (Reached) Reached.Add((boundary, taskId, identity));
            return Throw.Contains(boundary) ? Task.FromException(new IOException("owned observer failure at " + boundary)) : Task.CompletedTask;
        }
    }

    private sealed class FailedInsert : LandDeliveryBoundary
    {
        public int Calls;
        public override Task ReachedAsync(string boundary, Guid taskId, Guid identity, CancellationToken ct)
        { Calls++; throw new IOException("owned insertion failure"); }
    }
}
