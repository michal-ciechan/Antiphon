using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9PublicationAndDistillationStoreTests
{
    [Test]
    public async Task Publication_store_refuses_a_stale_selection()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        await using var contender = new AppDbContext(options);
        var now = DateTime.UtcNow.Date;
        var agent = new Agent { Id = Guid.NewGuid(), Name = "phase9", Slug = "phase9", WorkingDirectory = Path.GetTempPath() };
        var recovery = new CheckCompactionRecovery
        {
            Id = Guid.NewGuid(), PhysicalAgentId = agent.Id, SessionId = Guid.NewGuid(),
            BoundaryIdentity = "phase9-publication", AcceptedStartedAt = now, BoundaryCreatedAt = now,
            ContinuationCreatedAt = now, DetectedAt = now, ConfiguredThresholdMinutes = 10,
            State = CheckCompactionRecoveryState.AwaitingCheck,
        };
        db.AddRange(agent, recovery);
        var publication = new LegacyCheckNotePublication
        {
            Id = Guid.NewGuid(), CheckedTaskId = Guid.NewGuid(), CheckedTaskAttempt = 1, CheckNumber = 1,
            CheckedTaskDispatchedAt = now, RecoveryId = recovery.Id, PhysicalAgentId = recovery.PhysicalAgentId,
            InterpreterSessionId = recovery.SessionId, InterpreterAcceptedStartedAt = now,
            ParentSessionId = recovery.SessionId, CapturedAt = now, NextAttemptAt = now,
            InterpretationDeadlineAt = now.AddMinutes(1), State = LegacyCheckNoteState.Captured,
            NotificationId = Guid.NewGuid(), SourceEventId = Guid.NewGuid(),
        };
        var store = new LegacyCheckNotePublicationStore(db);
        var otherStore = new LegacyCheckNotePublicationStore(contender);
        store.AddPublication(publication);
        await new EfUnitOfWork(db).SaveAsync(default);

        var stale = await otherStore.FindExecutionAsync(publication.CheckedTaskId, 1, now, 1, default);
        stale.ShouldNotBeNull();
        publication.InterpretationSnapshotJson = "winner";
        publication.ConcurrencyToken = Guid.NewGuid();
        (await store.TrySaveSelectionAsync(default)).ShouldBeTrue();

        stale.InterpretationSnapshotJson = "loser";
        stale.ConcurrencyToken = Guid.NewGuid();
        (await otherStore.TrySaveSelectionAsync(default)).ShouldBeFalse();
        await otherStore.ReloadPublicationAsync(stale, default);
        stale.InterpretationSnapshotJson.ShouldBe("winner");
    }

    [Test]
    public async Task Distillation_hold_release_respects_the_obligation_snapshot_and_caller_transaction()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        await using var observer = new AppDbContext(options);
        var now = DateTime.UtcNow.Date;
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, now);
        var task = Phase9Rows.Task(now, session.Id);
        var source = new AgentTaskEvent
        {
            Id = Guid.NewGuid(), AgentTaskId = task.Id, Type = AgentTaskEventType.Completed, At = now,
        };
        var obligation = new AgentTaskLandNotification
        {
            Id = Guid.NewGuid(), TaskId = task.Id, SourceEventId = source.Id,
            Kind = LandNotificationKind.TaskCompletion, ReplyTo = AgentTaskReplyTo.Session,
            ParentSessionId = session.Id, CreatedAt = now, NextAttemptAt = now,
            Body = "original", ContentDigest = "digest",
        };
        var message = new SessionQueuedMessage
        {
            Id = Guid.NewGuid(), AgentSessionId = session.Id, SourceLandNotificationId = obligation.Id,
            HoldUntil = now.AddMinutes(1), CreatedAt = now, Sequence = 1, Body = "original",
        };
        db.AddRange(session, task, source, obligation, message);
        await db.SaveChangesAsync();
        var store = new OutputDistillationStore(db);

        (await store.ReleaseHoldAsync(message.Id, default)).ShouldBe(session.Id);
        (await ReadHoldAsync(observer)).ShouldBe(message.HoldUntil);

        obligation.CompletionSnapshotJson = "{}";
        await db.SaveChangesAsync();
        await using var transaction = await new EfUnitOfWork(db).BeginAsync(default);
        (await store.ReleaseHoldAsync(message.Id, default)).ShouldBe(session.Id);
        (await ReadHoldAsync(db)).ShouldBeNull();
        (await ReadHoldAsync(observer)).ShouldBe(message.HoldUntil);
        await transaction.CommitAsync(default);

        (await ReadHoldAsync(observer)).ShouldBeNull();

        Task<DateTime?> ReadHoldAsync(AppDbContext context) =>
            context.SessionQueuedMessages.Where(row => row.Id == message.Id).Select(row => row.HoldUntil).SingleAsync();
    }
}
