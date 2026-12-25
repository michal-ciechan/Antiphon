using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Learn;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// The A/B gate's database-free paths over in-memory stores (CARD-1729 Phase 9): <see cref="ReviewLearnMerges"/> opens a
/// <c>LearnProposal</c> gate on the run's newest iteration (1 without one, none without a run) and decides it (no proposal, a close, a
/// guard-refused approval); <see cref="ReviewLearnCaseStore"/> reads nothing without <c>Review:EvalSuitesPath</c>.
/// Phase9ReviewLearnEvalStoreTests covers the queries; the A/B itself is covered by the learn eval API tests.
/// </summary>
[Category("Unit")]
public sealed class ReviewLearnEvalServiceUnitTests
{
    private static readonly DateTime Now = new(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task A_gate_opens_on_the_runs_newest_iteration_and_not_without_a_run()
    {
        var store = new FakeMergeStore { Newest = null };
        var proposal = Proposal(ReviewLearnStatuses.Gated);

        (await ReviewLearnMerges.OpenGateAsync(store, proposal, ["why"], Now, default)).ShouldBeNull();
        store.Gates.ShouldBeEmpty();

        proposal.RunId = Guid.NewGuid();
        var first = await ReviewLearnMerges.OpenGateAsync(store, proposal, ["why"], Now, default);
        store.Newest = 3;
        await ReviewLearnMerges.OpenGateAsync(store, proposal, ["why"], Now, default);

        store.Gates.Select(g => (g.Id == first, g.Iteration, g.Kind, g.RunId)).ShouldBe(
            [(true, 1, ReviewGateKind.LearnProposal, proposal.RunId.Value), (false, 3, ReviewGateKind.LearnProposal, proposal.RunId.Value)]);
        store.Calls.ShouldBe([$"iteration {proposal.RunId}", $"iteration {proposal.RunId}"]);
    }

    [Test]
    public async Task A_decision_without_a_proposal_does_nothing_a_close_rejects_and_a_refused_proposal_stays_refused()
    {
        var gate = new ReviewGate { Id = Guid.NewGuid() };
        var settings = new ReviewSettings();
        var empty = new FakeMergeStore();
        await ReviewLearnMerges.DecideAsync(empty, null!, settings, gate, ReviewGateDecision.Approve, "octocat", Now, default);
        empty.Calls.ShouldBe([$"gate {gate.Id}"]);

        var closed = Proposal(ReviewLearnStatuses.Gated);
        await ReviewLearnMerges.DecideAsync(new FakeMergeStore { OfGate = closed }, null!, settings, gate, ReviewGateDecision.Close, "octocat", Now, default);
        (closed.Status, closed.Problem, closed.UpdatedAt).ShouldBe((ReviewLearnStatuses.Rejected, "Rejected by octocat at its gate.", Now));

        var refused = Proposal(ReviewLearnStatuses.Refused);
        await ReviewLearnMerges.DecideAsync(new FakeMergeStore { OfGate = refused }, null!, settings, gate, ReviewGateDecision.Approve, "octocat", Now, default);
        refused.Status.ShouldBe(ReviewLearnStatuses.Refused);
        refused.Problem!.ShouldStartWith("Approved by octocat, but a guard refuses this change");
    }

    [Test]
    public async Task The_case_store_reads_nothing_without_an_eval_suites_path()
    {
        var reads = new FakeCaseReads();
        var cases = new ReviewLearnCaseStore(reads, Options.Create(new ReviewSettings { EvalSuitesPath = null }));

        var (written, problems) = await cases.EnsureAsync([new ReviewLearnSignal { Id = Guid.NewGuid() }], default);

        written.ShouldBeEmpty();
        problems.ShouldHaveSingleItem().ShouldContain("Review:EvalSuitesPath is not set");
        reads.Calls.ShouldBe(0);
    }

    private static ReviewLearnProposal Proposal(string status) => new()
    {
        Id = Guid.NewGuid(), Status = status, Kind = ReviewLearnKinds.DoNotFlag, Host = ReviewHost.GitHub, Repo = "org/one", LayerKind = "repo",
        Target = "reviewer-brief",
    };

    private sealed class FakeMergeStore : IReviewLearnMergeStore
    {
        public List<string> Calls { get; } = [];
        public List<ReviewGate> Gates { get; } = [];
        public int? Newest { get; set; }
        public ReviewLearnProposal? OfGate { get; init; }

        public Task<List<ReviewLearnProposal>> TrackedPullRequestPeersAsync(ReviewLearnProposal proposal, int number, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<int?> NewestIterationAsync(Guid runId, CancellationToken ct)
        {
            Calls.Add($"iteration {runId}");
            return Task.FromResult(Newest);
        }

        public void AddGate(ReviewGate gate) => Gates.Add(gate);

        public Task<ReviewLearnProposal?> TrackedProposalOfGateAsync(ReviewGate gate, CancellationToken ct)
        {
            Calls.Add($"gate {gate.Id}");
            return Task.FromResult(OfGate);
        }
    }

    private sealed class FakeCaseReads : IReviewLearnCaseReadStore
    {
        public int Calls { get; private set; }

        public Task<Dictionary<Guid, ReviewFinding>> FindingsByIdAsync(List<Guid> findingIds, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new Dictionary<Guid, ReviewFinding>());
        }

        public Task<Dictionary<Guid, ReviewRun>> RunsWithIterationsAsync(List<Guid> runIds, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new Dictionary<Guid, ReviewRun>());
        }

        public Task<Dictionary<Guid, ReviewFindingEvent>> EventsByIdAsync(List<Guid> eventIds, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new Dictionary<Guid, ReviewFindingEvent>());
        }
    }
}
