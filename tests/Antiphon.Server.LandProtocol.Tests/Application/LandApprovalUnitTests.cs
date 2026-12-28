using System.Reflection;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="LandApproval"/>'s evidence checks over an in-memory <see cref="ILandApprovalStore"/> (CARD-1729 Phase 9):
/// which reads each refusal needs, the subject-mismatch guidance's read of the recorded subject, the supersession read
/// and the correction-link check through the store's own correction store. AdvisoryChangePolicyTests and the land
/// scenario tests keep the persisted cases on PostgreSQL; Phase9LandApprovalStoreTests covers the reads.
/// </summary>
[Category("Unit")]
public sealed class LandApprovalUnitTests
{
    private static readonly string Sha = new('a', 40);

    [Test]
    public async Task Revalidation_reads_the_owner_and_skips_unlatched_owners_without_evidence()
    {
        var store = new FakeStore();
        (await LandApproval.RevalidateFinalVerificationAsync(store, Guid.NewGuid(), Guid.NewGuid(), Sha, default)).ShouldBeNull();
        var owner = Owner(latched: false);
        store.Tasks[owner.Id] = owner;
        (await LandApproval.RevalidateFinalVerificationAsync(store, owner.Id, null, null, default)).ShouldBeNull();

        store.Calls.ShouldAllBe(call => call.StartsWith("task:"));
        store.Calls.Count.ShouldBe(2);
    }

    [Test]
    public async Task A_latched_owner_without_full_evidence_needs_a_final_review_and_a_missing_row_is_its_code()
    {
        var store = new FakeStore();
        var owner = Owner(latched: true);
        store.Tasks[owner.Id] = owner;

        (await LandApproval.RevalidateFinalVerificationAsync(store, owner.Id, null, Sha, default))
            .ShouldBe((LandApproval.FinalReviewRequiredCode, (string?)null));
        (await LandApproval.RevalidateFinalVerificationAsync(store, owner.Id, Guid.NewGuid(), "short", default))
            .ShouldBe((LandApproval.FinalReviewRequiredCode, (string?)null));
        var missing = await LandApproval.RevalidateFinalVerificationAsync(store, owner.Id, Guid.NewGuid(), Sha, default);
        missing.ShouldNotBeNull().Code.ShouldBe("review_evidence_missing");
    }

    [Test]
    public async Task Usable_evidence_checks_supersession_and_the_correction_link_on_the_same_store()
    {
        var store = new FakeStore();
        var owner = Owner(latched: true);
        var evidence = Evidence(owner);
        store.Outcomes[evidence.Id] = evidence;

        var row = await LandApproval.LoadUsableEvidenceAsync(store, evidence.Id, Sha, owner, default);

        row.ShouldBeSameAs(evidence);
        store.Calls.ShouldBe([$"outcome:{evidence.Id}", $"superseded:{evidence.Id}", $"links:{evidence.Id}"]);
    }

    [Test]
    public async Task Superseded_evidence_is_refused_before_the_link_check()
    {
        var store = new FakeStore();
        var owner = Owner(latched: false);
        var evidence = Evidence(owner);
        store.Outcomes[evidence.Id] = evidence;
        store.Superseded.Add(evidence.Id);

        var refused = await Should.ThrowAsync<ConflictException>(() =>
            LandApproval.LoadUsableEvidenceAsync(store, evidence.Id, Sha, owner, default));

        refused.Code.ShouldBe("review_evidence_superseded");
        store.Calls.ShouldNotContain($"links:{evidence.Id}");
    }

    [Test]
    public async Task A_subject_mismatch_reads_the_recorded_subject_for_its_guidance()
    {
        var store = new FakeStore();
        var owner = Owner(latched: false);
        var sibling = Owner(latched: false);
        sibling.CardId = owner.CardId;
        store.Tasks[sibling.Id] = sibling;
        var evidence = Evidence(sibling);
        store.Outcomes[evidence.Id] = evidence;

        var refused = await Should.ThrowAsync<ConflictException>(() =>
            LandApproval.LoadUsableEvidenceAsync(store, evidence.Id, Sha, owner, default));

        refused.Code.ShouldBe("review_evidence_subject_mismatch");
        refused.Message.ShouldContain($"Land {sibling.Id.ToString("N")[..8]} directly");
        store.Calls.ShouldBe([$"outcome:{evidence.Id}", $"task:{sibling.Id}"]);
    }

    [Test]
    public async Task An_interim_review_never_approves_and_reads_nothing_more()
    {
        var store = new FakeStore();
        var owner = Owner(latched: false);
        var evidence = Evidence(owner);
        evidence.CommissionedRound = VerificationRound.Interim;
        store.Outcomes[evidence.Id] = evidence;

        var refused = await Should.ThrowAsync<ConflictException>(() =>
            LandApproval.LoadRecoveryEvidenceAsync(store, evidence.Id, Sha, owner, default));

        refused.Code.ShouldBe(LandApproval.ScopeIneligibleCode);
        store.Calls.ShouldBe([$"outcome:{evidence.Id}"]);
    }

    private static AgentTask Owner(bool latched)
    {
        var id = Guid.NewGuid();
        return new AgentTask
        {
            Id = id, RootTaskId = id, Title = "owner", Goal = "g", Role = AgentTaskRole.Code, CardId = Guid.NewGuid(),
            RequiresFinalVerificationReview = latched, WorktreeBranch = "feat/x", RepoPath = Path.GetTempPath(),
            WorkingDirectory = Path.GetTempPath(),
        };
    }

    private static StageOutcome Evidence(AgentTask subject) => new()
    {
        Id = Guid.NewGuid(), Stage = OrchestrationStage.Review, Outcome = StageOutcomeKind.Clean, SubjectTaskId = subject.Id,
        ReviewedSourceSha = Sha, ReviewedSourceClean = true, ReviewedSourceRef = "refs/heads/feat/x",
        ReviewedRepositoryPath = Path.GetTempPath(), CommissionedRound = VerificationRound.Final,
        OrdinaryScopeCompleted = VerificationScope.Full,
    };

    private sealed class FakeStore : ILandApprovalStore
    {
        public Dictionary<Guid, AgentTask> Tasks { get; } = [];
        public Dictionary<Guid, StageOutcome> Outcomes { get; } = [];
        public HashSet<Guid> Superseded { get; } = [];
        public List<string> Calls { get; } = [];

        public FakeStore()
        {
            var corrections = DispatchProxy.Create<IReviewEvidenceCorrectionStore, CorrectionProxy>();
            ((CorrectionProxy)(object)corrections).Calls = Calls;
            Corrections = corrections;
        }

        public IReviewEvidenceCorrectionStore Corrections { get; }

        public Task<AgentTask?> FindTaskAsync(Guid taskId, CancellationToken ct)
        {
            Calls.Add($"task:{taskId}");
            return Task.FromResult(Tasks.GetValueOrDefault(taskId));
        }

        public Task<StageOutcome?> FindOutcomeAsync(Guid outcomeId, CancellationToken ct)
        {
            Calls.Add($"outcome:{outcomeId}");
            return Task.FromResult(Outcomes.GetValueOrDefault(outcomeId));
        }

        public Task<bool> IsSupersededAsync(Guid outcomeId, CancellationToken ct)
        {
            Calls.Add($"superseded:{outcomeId}");
            return Task.FromResult(Superseded.Contains(outcomeId));
        }
    }

    /// <summary>The correction store: no link rows for any outcome; any other read would be a change.</summary>
    public class CorrectionProxy : DispatchProxy
    {
        public List<string> Calls { get; set; } = [];

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name != nameof(IReviewEvidenceCorrectionStore.FindLinksAsync))
                throw new InvalidOperationException($"The approval must not call {targetMethod?.Name}.");
            Calls.Add($"links:{args![0]}");
            return Task.FromResult(new List<ReviewEvidenceCorrection>());
        }
    }
}
