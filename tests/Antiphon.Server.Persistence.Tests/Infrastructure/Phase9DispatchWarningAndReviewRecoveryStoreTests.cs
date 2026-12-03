using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9DispatchWarningAndReviewRecoveryStoreTests
{
    [Test]
    public async Task Warning_capture_sees_staged_and_saved_intents_and_reload_observes_the_current_row()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var now = DateTime.UtcNow;
        var task = Phase9Rows.Task(now);
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync();
        var dispatch = new AgentTaskEvent
        {
            Id = Guid.NewGuid(), AgentTaskId = task.Id, Type = AgentTaskEventType.Dispatched, At = now,
        };
        db.AgentTaskEvents.Add(dispatch);
        await db.SaveChangesAsync();

        var store = new DispatchBaseWarningIntentStore(db);
        var intent = new AgentTaskDispatchWarningIntent
        {
            Id = Guid.NewGuid(), TaskId = task.Id, DispatchEventId = dispatch.Id, WarningKey = "base-observation-stale",
            NotificationId = Guid.NewGuid(), ContentDigest = new string('a', 64), CreatedAt = now, NextAttemptAt = now,
        };
        var work = new EfUnitOfWork(db);
        store.AddIntent(intent);
        (await store.FindCapturedAsync(dispatch.Id, intent.WarningKey, default)).ShouldBeSameAs(intent);
        await work.SaveAsync(default);

        await using var writer = new AppDbContext(options);
        var observed = new DispatchBaseWarningIntentStore(writer);
        (await observed.FindCapturedAsync(dispatch.Id, intent.WarningKey, default)).ShouldNotBeNull().Id.ShouldBe(intent.Id);
        (await observed.FindDispatchOwnerAsync(dispatch.Id, default)).ShouldBe(task.Id);
        await writer.AgentTaskDispatchWarningIntents.Where(i => i.Id == intent.Id)
            .ExecuteUpdateAsync(u => u.SetProperty(i => i.MaterializationAttempts, 2));

        await using var tx = await work.BeginAsync(default, joinExisting: false);
        (await new EfRowLocks(db).LockAsync<AgentTaskDispatchWarningIntent>(intent.Id, default)).ShouldBeTrue();
        (await store.ReloadAsync(intent.Id, default)).MaterializationAttempts.ShouldBe(2);
        await tx.CommitAsync(default);
    }

    [Test]
    public async Task Recovery_reads_untracked_evidence_and_commits_successor_with_its_audit()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var now = DateTime.UtcNow;
        var task = Phase9Rows.Task(now);
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync();
        var first = MakeOutcome(StageOutcomeSource.Delegate);
        var completion = new AgentTaskEvent
        {
            Id = Guid.NewGuid(), AgentTaskId = task.Id, At = now, Type = AgentTaskEventType.Completed,
            Detail = "Delegate reported retained evidence",
        };
        db.AddRange(first, completion);
        await db.SaveChangesAsync();

        var store = new ReviewEvidenceRecoveryStore(db);
        (await store.GetTaskAsync(task.Id, default)).ShouldNotBeSameAs(task);
        (await store.FindActiveReviewOutcomeAsync(task.Id, default)).ShouldNotBeNull().Id.ShouldBe(first.Id);
        (await store.FindCompletionEventsAsync(task.Id, completion.At, default)).ShouldHaveSingleItem().Id.ShouldBe(completion.Id);

        var successor = MakeOutcome(StageOutcomeSource.Orchestrator);
        successor.SupersedesId = first.Id;
        var audit = new AgentTaskEvent
        {
            Id = Guid.NewGuid(), AgentTaskId = task.Id, At = now, Type = AgentTaskEventType.FindingRecorded,
        };
        var work = new EfUnitOfWork(db);
        await using var tx = await work.BeginAsync(default, joinExisting: false);
        store.AddOutcome(successor);
        store.AddAudit(audit);
        await work.SaveAsync(default);

        await using var reader = new AppDbContext(options);
        var observed = new ReviewEvidenceRecoveryStore(reader);
        (await observed.HasSuccessorAsync(first.Id, default)).ShouldBeFalse();
        await tx.CommitAsync(default);
        (await observed.FindSuccessorsAsync(first.Id, default)).ShouldHaveSingleItem().Id.ShouldBe(successor.Id);
        (await observed.FindActiveReviewOutcomeAsync(task.Id, default)).ShouldNotBeNull().Id.ShouldBe(successor.Id);
        (await reader.AgentTaskEvents.AnyAsync(e => e.Id == audit.Id)).ShouldBeTrue();

        StageOutcome MakeOutcome(StageOutcomeSource source) => new()
        {
            Id = Guid.NewGuid(), Stage = OrchestrationStage.Review, Outcome = StageOutcomeKind.Clean,
            Source = source, StageTaskId = task.Id, RecordedAt = now,
        };
    }
}
