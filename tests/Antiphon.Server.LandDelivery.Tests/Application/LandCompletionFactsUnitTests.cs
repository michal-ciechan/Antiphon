using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="LandCompletionFacts"/> over an in-memory <see cref="ILandCompletionFactsStore"/> (CARD-1729 Phase 9):
/// which rows are read and how missing ones read in the completion note. ReviewEvidenceRebindingTests keeps the
/// Review-evidence cases on PostgreSQL; Phase9LandCompletionFactsStoreTests covers the queries.
/// </summary>
[Category("Unit")]
public sealed class LandCompletionFactsUnitTests
{
    [Test]
    public async Task A_shared_workspace_task_has_no_land_facts_and_reads_nothing()
    {
        var store = new FakeStore();
        var task = new AgentTask { Id = Guid.NewGuid(), Workspace = WorkspaceMode.Shared, ActiveLandingId = Guid.NewGuid() };

        (await LandCompletionFacts.LoadAsync(store, task, default)).ShouldBeNull();
        store.Reads.ShouldBeEmpty();
    }

    [Test]
    [Arguments(false, "NotRequested")]
    [Arguments(true, "Pending")]
    public async Task Missing_rows_read_as_the_unconfirmed_defaults(bool requested, string land)
    {
        var store = new FakeStore();
        var task = new AgentTask
        {
            Id = Guid.NewGuid(), Workspace = WorkspaceMode.Worktree, LandRequestedAt = requested ? DateTime.UtcNow : null,
        };

        (await LandCompletionFacts.LoadAsync(store, task, default))
            .ShouldBe(new LandCompletionFacts("Unconfirmed", "NotStarted", land, "Unverified"));
        store.Reads.ShouldBe([$"note:{task.Id}"], "no landing or request id, so only the note is read");
    }

    [Test]
    public async Task The_landing_request_and_newest_outcome_note_supply_the_facts()
    {
        var landingId = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        var task = new AgentTask
        {
            Id = Guid.NewGuid(), Workspace = WorkspaceMode.Worktree, ActiveLandingId = landingId,
            CurrentLandRequestId = requestId, LandRequestedAt = DateTime.UtcNow,
        };
        var store = new FakeStore
        {
            Landing = new AgentTaskLanding { Id = landingId, Publication = LandPublicationOutcome.Landed, Cleanup = LandCleanupStatus.Complete },
            Request = new AgentTaskLandRequest { Id = requestId, State = LandRequestState.Completed },
            Note = new AgentTaskLandNotification { State = LandNotificationState.Confirmed },
        };

        (await LandCompletionFacts.LoadAsync(store, task, default))
            .ShouldBe(new LandCompletionFacts("Landed", "Complete", "Completed", "Confirmed"));
        store.Reads.ShouldBe([$"landing:{landingId}", $"request:{requestId}", $"note:{task.Id}"]);
    }

    [Test]
    public async Task Only_a_clean_bound_active_review_is_evidence()
    {
        var task = new AgentTask { Id = Guid.NewGuid() };
        var subject = Guid.NewGuid();
        var sha = new string('d', 40);
        StageOutcome Row(StageOutcomeKind outcome, Guid? subjectTask, string? reviewed) => new()
        {
            Id = Guid.NewGuid(), Stage = OrchestrationStage.Review, Outcome = outcome, SubjectTaskId = subjectTask,
            ReviewedSourceSha = reviewed,
        };

        var clean = Row(StageOutcomeKind.Clean, subject, sha);
        var store = new FakeStore { Review = clean };
        (await LandCompletionFacts.LoadReviewAsync(store, task, default)).ShouldBe(new ReviewEvidenceFacts(clean.Id, subject, sha));
        store.Reads.ShouldBe([$"review:{task.Id}"]);

        (await LandCompletionFacts.LoadReviewAsync(new FakeStore { Review = Row(StageOutcomeKind.Found, subject, sha) }, task, default)).ShouldBeNull();
        (await LandCompletionFacts.LoadReviewAsync(new FakeStore { Review = Row(StageOutcomeKind.Clean, null, sha) }, task, default)).ShouldBeNull();
        (await LandCompletionFacts.LoadReviewAsync(new FakeStore { Review = Row(StageOutcomeKind.Clean, subject, null) }, task, default)).ShouldBeNull();
        (await LandCompletionFacts.LoadReviewAsync(new FakeStore(), task, default)).ShouldBeNull();
    }

    private sealed class FakeStore : ILandCompletionFactsStore
    {
        public AgentTaskLanding? Landing { get; init; }
        public AgentTaskLandRequest? Request { get; init; }
        public AgentTaskLandNotification? Note { get; init; }
        public StageOutcome? Review { get; init; }
        public List<string> Reads { get; } = [];

        public Task<AgentTaskLanding?> FindLandingAsync(Guid id, CancellationToken ct)
        {
            Reads.Add($"landing:{id}");
            return Task.FromResult(Landing?.Id == id ? Landing : null);
        }

        public Task<AgentTaskLandRequest?> FindLandRequestAsync(Guid id, CancellationToken ct)
        {
            Reads.Add($"request:{id}");
            return Task.FromResult(Request?.Id == id ? Request : null);
        }

        public Task<AgentTaskLandNotification?> FindLatestOutcomeNoteAsync(Guid taskId, CancellationToken ct)
        {
            Reads.Add($"note:{taskId}");
            return Task.FromResult(Note);
        }

        public Task<StageOutcome?> FindLatestActiveReviewAsync(Guid stageTaskId, CancellationToken ct)
        {
            Reads.Add($"review:{stageTaskId}");
            return Task.FromResult(Review);
        }
    }
}
