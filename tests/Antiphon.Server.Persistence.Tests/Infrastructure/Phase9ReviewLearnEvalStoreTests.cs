using Antiphon.Server.Application.Review.Learn;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// CARD-1729 Phase 9: <see cref="ReviewLearnEvalStore"/> (the A/B gate's reads, with the merge reads of
/// <see cref="ReviewLearnMergeStore"/>), against PostgreSQL.
/// </summary>
[Category("Integration")]
public sealed class Phase9ReviewLearnEvalStoreTests
{
    private static readonly DateTime Now = new(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Candidates_are_the_oldest_testable_proposals_and_the_days_spend_excludes_the_proposal_itself()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var awaiting = P(ReviewLearnStatuses.AwaitingEval, Now.AddMinutes(-3));
        awaiting.TargetLayer = "team";
        awaiting.Team = "payments";
        var inPlace = P(ReviewLearnStatuses.Proposed, Now.AddMinutes(-2));
        (inPlace.FilePath, inPlace.PatchText) = ("prompts/a.patch.md", "patch");
        var inPullRequest = P(ReviewLearnStatuses.Proposed, Now.AddMinutes(-4));
        (inPullRequest.FilePath, inPullRequest.PatchText, inPullRequest.PullRequestNumber) = ("prompts/b.patch.md", "patch", 5);
        var unwritten = P(ReviewLearnStatuses.Proposed, Now.AddMinutes(-5));
        var evaluating = P(ReviewLearnStatuses.Evaluating, Now.AddMinutes(-1));
        (evaluating.EvalStartedAt, evaluating.EvalCostUsd, evaluating.EvalEstimateUsd) = (Now.Date.AddHours(1), 2m, 9m);
        var merged = P(ReviewLearnStatuses.Merged, Now);
        (merged.EvalStartedAt, merged.EvalEstimateUsd) = (Now.Date.AddHours(2), 3m);
        var yesterday = P(ReviewLearnStatuses.Gated, Now);
        (yesterday.EvalStartedAt, yesterday.EvalCostUsd) = (Now.Date.AddHours(-1), 50m);
        db.ReviewLearnProposals.AddRange(awaiting, inPlace, inPullRequest, unwritten, evaluating, merged, yesterday);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new ReviewLearnEvalStore(db);

        var candidates = await store.EvalCandidatesAsync(default);
        candidates.Select(c => c.Id).ShouldBe([awaiting.Id, inPlace.Id, evaluating.Id]);
        (candidates[0].Repo, candidates[0].LayerKind, candidates[0].TargetLayer, candidates[0].Team).ShouldBe(("org/one", "repo", "team", "payments"));
        (await store.SpentSinceAsync(merged, Now.Date, default)).ShouldBe(2m);
        (await store.SpentSinceAsync(awaiting, Now.Date, default)).ShouldBe(5m);
        (await store.FindTrackedProposalAsync(Guid.NewGuid(), default)).ShouldBeNull();
        db.ChangeTracker.Entries().ShouldBeEmpty();

        var tracked = await store.GetTrackedProposalAsync(awaiting.Id, default);
        db.Entry(tracked).State.ShouldBe(EntityState.Unchanged);
        await Should.ThrowAsync<InvalidOperationException>(() => store.GetTrackedProposalAsync(Guid.NewGuid(), default));
    }

    [Test]
    public async Task Merge_reads_take_the_pull_requests_peers_the_gates_proposal_and_the_runs_newest_iteration_and_the_case_costs()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var run = Phase9ReviewFinalPromptStoreTests.Run(db, 1);
        run.EvalCase = "case-a";
        db.ReviewIterations.AddRange(
            new ReviewIteration { Id = Guid.NewGuid(), RunId = run.Id, Iteration = 1, Trigger = "opened", StartedAt = Now },
            new ReviewIteration { Id = Guid.NewGuid(), RunId = run.Id, Iteration = 3, Trigger = "push", StartedAt = Now });
        db.ReviewNodeExecutions.AddRange(Node(run, 1, 0.5m), Node(run, 2, 0.25m));
        var running = Phase9ReviewFinalPromptStoreTests.Run(db, 2);
        (running.EvalCase, running.Status) = ("case-a", ReviewRunStatus.Running);
        var self = InPullRequest("org/layer", 7);
        var peer = InPullRequest("org/layer", 7);
        var otherRepo = InPullRequest("org/other", 7);
        var otherNumber = InPullRequest("org/layer", 8);
        var gateId = Guid.NewGuid();
        peer.GateId = gateId;
        var signal = new ReviewLearnSignal
        {
            Id = Guid.NewGuid(), Kind = "reply", RunId = run.Id, FindingId = Guid.NewGuid(), FindingKey = "F1", Repo = "org/one",
            Outcome = ReviewReplyIntent.FalsePositive, CreatedAt = Now,
        };
        db.ReviewLearnSignals.Add(signal);
        self.SignalIds = [signal.Id];
        db.ReviewLearnProposals.AddRange(self, peer, otherRepo, otherNumber);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new ReviewLearnEvalStore(db);

        (await store.NewestIterationAsync(run.Id, default)).ShouldBe(3);
        (await store.NewestIterationAsync(Guid.NewGuid(), default)).ShouldBeNull();
        (await store.SignalsOfAsync(self, default)).Select(s => s.Id).ShouldBe([signal.Id]);
        var costs = (await store.CaseRunCostsAsync(["case-a", "case-b"], default)).ShouldHaveSingleItem();
        (costs.EvalCase, costs.CostUsd).ShouldBe(("case-a", 0.75m));
        db.ChangeTracker.Entries().ShouldBeEmpty();

        var peers = await store.TrackedPullRequestPeersAsync(self, 7, default);
        peers.Select(p => p.Id).ShouldBe([peer.Id]);
        (await store.TrackedProposalOfGateAsync(new ReviewGate { Id = gateId }, default))!.Id.ShouldBe(peer.Id);
        (await store.TrackedProposalOfGateAsync(new ReviewGate { Id = Guid.NewGuid() }, default)).ShouldBeNull();
        db.ChangeTracker.Entries().Count().ShouldBe(1);
    }

    internal static ReviewLearnProposal Proposal(string repo, string status, DateTime createdAt, Guid learnRunId) => new()
    {
        Id = Guid.NewGuid(), LearnRunId = learnRunId, Trigger = "on-demand", Status = status, Kind = "do-not-flag", Host = ReviewHost.GitHub,
        Repo = repo, LayerKind = "repo", CreatedAt = createdAt, UpdatedAt = createdAt,
    };

    private static ReviewLearnProposal P(string status, DateTime createdAt) =>
        Proposal("org/one", status, createdAt, Guid.NewGuid());

    private static ReviewLearnProposal InPullRequest(string layerRepo, int number)
    {
        var proposal = P(ReviewLearnStatuses.Passed, Now);
        (proposal.LayerRepo, proposal.PullRequestNumber) = (layerRepo, number);
        return proposal;
    }

    private static ReviewNodeExecution Node(ReviewRun run, int sequence, decimal cost) => new()
    {
        Id = Guid.NewGuid(), RunId = run.Id, NodeId = "review", Iteration = 1, Sequence = sequence, Kind = ReviewNodeKind.Agent,
        Status = ReviewNodeStatus.Succeeded, StartedAt = Now, CostUsd = cost,
    };
}
