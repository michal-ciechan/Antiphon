using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers;
using Antiphon.Tests.TestHelpers.Ports;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class ReviewEvidenceRecoveryUnitTests
{
    [Test]
    public async Task C1043_NamedPredecessor()
    {
        foreach (var field in new[] { "id", "foreign", "stage", "source", "superseded" })
        {
            var store = new RefusalStore();
            var request = store.Request;
            switch (field)
            {
                case "id": request = request with { EvidenceId = Guid.NewGuid() }; break;
                case "foreign": store.Old.StageTaskId = Guid.NewGuid(); break;
                case "stage": store.Old.Stage = OrchestrationStage.Verify; break;
                case "source": store.Old.Source = StageOutcomeSource.Orchestrator; break;
                case "superseded":
                    store.Successor = new StageOutcome
                    {
                        Id = Guid.NewGuid(), SupersedesId = store.Old.Id, Outcome = StageOutcomeKind.Found,
                    };
                    break;
            }

            var refusal = await Should.ThrowAsync<ConflictException>(() => store.RecoverAsync(request));
            refusal.Message.ShouldContain(field == "superseded" ? "predecessor_superseded" : "predecessor_ineligible");
        }
    }

    [Test]
    public async Task C1043_BoundInterimIsNotRecovery()
    {
        foreach (var reportScope in new[] { "Interim", "Full" })
        {
            var store = new RefusalStore();
            var sha = new string('a', 40);
            store.Review.Result = ReviewRecoveryWorld.Body(store.Review.Id, Guid.NewGuid(), sha, scope: reportScope);
            store.Old.ReviewedSourceSha = sha;
            store.Old.OrdinaryScopeCompleted = VerificationScope.Interim;

            var refusal = await Should.ThrowAsync<ConflictException>(() => store.RecoverAsync(store.Request));
            refusal.Message.ShouldContain("predecessor_ineligible");
        }
    }

    [Test]
    public async Task C1043_RecoveryPrerequisites()
    {
        Action<AgentTask>[] invalidate =
        [
            t => t.Result = null,
            t => t.VerificationProfileVersion = null,
            t => t.VerificationProfileVersion = 2,
            t => t.Status = AgentTaskStatus.Blocked,
            t => t.Status = AgentTaskStatus.Failed,
            t => t.Status = AgentTaskStatus.Working,
            t => t.VerificationRound = VerificationRound.Interim,
            t => t.VerificationRound = null,
            t => t.Role = AgentTaskRole.Code,
            t => t.Stage = OrchestrationStage.Verify,
            t => t.Workspace = WorkspaceMode.Shared,
        ];

        foreach (var change in invalidate)
        {
            var store = new RefusalStore();
            var request = store.Request;
            change(store.Review);
            var refusal = await Should.ThrowAsync<ConflictException>(() => store.RecoverAsync(request));
            refusal.Message.ShouldContain("task_ineligible");
        }
    }

    // Refusal must happen before entering the binding/provenance or write paths.
    private sealed class RefusalStore : IReviewEvidenceRecoveryStore, IAgentTaskSnapshotReader
    {
        public AgentTask Review { get; } = new()
        {
            Id = Guid.NewGuid(), Role = AgentTaskRole.Review, Stage = OrchestrationStage.Review,
            Status = AgentTaskStatus.Succeeded, Workspace = WorkspaceMode.Worktree,
            VerificationProfileVersion = 1, VerificationRound = VerificationRound.Final, Result = "retained report",
        };

        public StageOutcome Old { get; }
        public StageOutcome? Successor { get; set; }
        public ReviewEvidenceRecoveryRequest Request =>
            new(Old.Id, ReviewEvidenceBindingService.ReportDigest(Review.Result!), "retain audit");

        public RefusalStore()
        {
            Old = new StageOutcome
            {
                Id = Guid.NewGuid(), StageTaskId = Review.Id, Stage = OrchestrationStage.Review,
                Source = StageOutcomeSource.Delegate, Outcome = StageOutcomeKind.Clean,
            };
        }

        public Task<ReviewEvidenceRecoveryResponse> RecoverAsync(ReviewEvidenceRecoveryRequest request)
        {
            var work = new InMemoryDatabase().OpenUnitOfWork();
            var git = new FakeTaskProgressGit();
            var service = new ReviewEvidenceRecoveryService(this, work, new InMemoryRowLocks(work),
                new ReviewEvidenceBindingService(this, git), git, TimeProvider.System, new());
            return service.RebindAsync(Review.Id, request, "operator", default);
        }

        public Task<AgentTask?> FindTaskAsync(Guid? taskId, CancellationToken ct) =>
            Task.FromResult(taskId == Review.Id ? Review : null);
        public Task<StageOutcome?> FindOutcomeAsync(Guid outcomeId, CancellationToken ct) =>
            Task.FromResult(outcomeId == Old.Id ? Old : null);
        public Task<List<StageOutcome>> FindSuccessorsAsync(Guid outcomeId, CancellationToken ct) =>
            Task.FromResult<List<StageOutcome>>(Successor is { } next && next.SupersedesId == outcomeId ? [next] : []);

        Task<AgentTask?> IAgentTaskSnapshotReader.FindAsync(Guid taskId, CancellationToken ct) => throw new NotSupportedException();
        Task<IReadOnlyList<AgentTask>> IAgentTaskSnapshotReader.ListAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<AgentTask> GetTaskAsync(Guid taskId, CancellationToken ct) => throw new NotSupportedException();
        public Task<StageOutcome?> FindActiveReviewOutcomeAsync(Guid? taskId, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> HasSuccessorAsync(Guid outcomeId, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<AgentTaskEvent>> FindCompletionEventsAsync(Guid taskId, DateTime? completedAt, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<List<AgentTaskLandNotification>> FindCompletionSnapshotsAsync(Guid taskId, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<AgentTaskSyncDebt?> FindSyncDebtAsync(Guid taskId, int attempt, CancellationToken ct) =>
            throw new NotSupportedException();
        public void AddOutcome(StageOutcome outcome) => throw new NotSupportedException();
        public void AddAudit(AgentTaskEvent audit) => throw new NotSupportedException();
    }
}
