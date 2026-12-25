using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9LandCompletionFactsStoreTests
{
    private static readonly DateTime At = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Reads_are_untracked_the_newest_outcome_note_wins_and_a_superseded_review_is_skipped()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var task = Phase9Rows.Task(At);
        var other = Phase9Rows.Task(At);
        var landing = Phase9Rows.Landing(task.Id, LandPhase.Complete, At);
        landing.Publication = LandPublicationOutcome.Landed;
        var request = new AgentTaskLandRequest
        {
            Id = Guid.NewGuid(), TaskId = task.Id, State = LandRequestState.Completed, RequestedAt = At,
            LastEvaluatedAt = At, LastProgressAt = At,
        };
        var sources = new List<AgentTaskEvent>();
        AgentTaskLandNotification Note(Guid taskId, LandNotificationKind kind, LandNotificationState state, DateTime created)
        {
            var own = new AgentTaskEvent { Id = Guid.NewGuid(), AgentTaskId = taskId, Type = AgentTaskEventType.LandRequested, At = At };
            sources.Add(own);
            return new()
            {
                Id = Guid.NewGuid(), TaskId = taskId, SourceEventId = own.Id, Body = "note", Kind = kind, State = state,
                CreatedAt = created, NextAttemptAt = created,
            };
        }
        var older = Note(task.Id, LandNotificationKind.Outcome, LandNotificationState.Queued, At);
        var newer = Note(task.Id, LandNotificationKind.Outcome, LandNotificationState.AwaitingReceipt, At.AddMinutes(2));
        var conflict = Note(task.Id, LandNotificationKind.Conflict, LandNotificationState.Queued, At.AddMinutes(5));
        var foreign = Note(other.Id, LandNotificationKind.Outcome, LandNotificationState.Queued, At.AddMinutes(9));

        StageOutcome Review(Guid stageTask, DateTime recorded, StageOutcomeKind outcome = StageOutcomeKind.Clean,
            OrchestrationStage stage = OrchestrationStage.Review, Guid? supersedes = null) => new()
        {
            Id = Guid.NewGuid(), Stage = stage, Source = StageOutcomeSource.Delegate, StageTaskId = stageTask,
            SubjectTaskId = other.Id, RecordedAt = recorded, Outcome = outcome, ReviewedSourceSha = new string('c', 40),
            SupersedesId = supersedes,
        };
        var first = Review(task.Id, At);
        var superseded = Review(task.Id, At.AddMinutes(3));
        var successor = Review(other.Id, At.AddMinutes(4), supersedes: superseded.Id);
        var verify = Review(task.Id, At.AddMinutes(6), stage: OrchestrationStage.Verify);
        db.AgentTaskEvents.AddRange(sources);
        db.AddRange(task, other, landing, request, older, newer, conflict, foreign, first, superseded, successor, verify);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new LandCompletionFactsStore(db);

        (await store.FindLandingAsync(landing.Id, default)).ShouldNotBeNull().Publication.ShouldBe(LandPublicationOutcome.Landed);
        (await store.FindLandingAsync(Guid.NewGuid(), default)).ShouldBeNull();
        (await store.FindLandRequestAsync(request.Id, default)).ShouldNotBeNull().State.ShouldBe(LandRequestState.Completed);
        (await store.FindLandRequestAsync(Guid.NewGuid(), default)).ShouldBeNull();
        (await store.FindLatestOutcomeNoteAsync(task.Id, default)).ShouldNotBeNull().Id.ShouldBe(newer.Id);
        (await store.FindLatestOutcomeNoteAsync(Guid.NewGuid(), default)).ShouldBeNull();
        (await store.FindLatestActiveReviewAsync(task.Id, default)).ShouldNotBeNull().Id.ShouldBe(first.Id,
            "the later row is superseded, and a Verify row is not Review evidence");
        (await store.FindLatestActiveReviewAsync(Guid.NewGuid(), default)).ShouldBeNull();
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }
}
