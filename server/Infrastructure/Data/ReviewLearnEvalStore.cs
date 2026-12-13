using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Learn;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>CARD-1729 Phase 9: <see cref="IReviewLearnMergeStore"/> over a context (the gate decision's, or the A/B gate's).</summary>
public class ReviewLearnMergeStore(AppDbContext db) : IReviewLearnMergeStore
{
    public Task<List<ReviewLearnProposal>> TrackedPullRequestPeersAsync(ReviewLearnProposal proposal, int number, CancellationToken ct) =>
        db.ReviewLearnProposals.Where(p => p.Id != proposal.Id && p.Host == proposal.Host && p.LayerRepo == proposal.LayerRepo
            && p.PullRequestNumber == number).ToListAsync(ct);

    public Task<int?> NewestIterationAsync(Guid runId, CancellationToken ct) =>
        db.ReviewIterations.AsNoTracking().Where(i => i.RunId == runId).Select(i => (int?)i.Iteration).MaxAsync(ct);

    public void AddGate(ReviewGate gate) => db.ReviewGates.Add(gate);

    public Task<ReviewLearnProposal?> TrackedProposalOfGateAsync(ReviewGate gate, CancellationToken ct) =>
        db.ReviewLearnProposals.FirstOrDefaultAsync(p => p.GateId == gate.Id, ct);
}

/// <summary>CARD-1729 Phase 9: <see cref="IReviewLearnEvalStore"/> over the scope's context.</summary>
public sealed class ReviewLearnEvalStore(AppDbContext db) : ReviewLearnMergeStore(db), IReviewLearnEvalStore
{
    private readonly AppDbContext _db = db;

    public Task<ReviewLearnProposal?> FindTrackedProposalAsync(Guid id, CancellationToken ct) =>
        _db.ReviewLearnProposals.SingleOrDefaultAsync(p => p.Id == id, ct);

    public Task<ReviewLearnProposal> GetTrackedProposalAsync(Guid id, CancellationToken ct) =>
        _db.ReviewLearnProposals.SingleAsync(p => p.Id == id, ct);

    public Task<List<ReviewLearnEvalCandidateRow>> EvalCandidatesAsync(CancellationToken ct) =>
        _db.ReviewLearnProposals.AsNoTracking()
            .Where(p => p.Status == ReviewLearnStatuses.AwaitingEval || p.Status == ReviewLearnStatuses.Evaluating
                || (p.Status == ReviewLearnStatuses.Proposed && p.PullRequestNumber == null && p.FilePath != null && p.PatchText != null))
            .OrderBy(p => p.CreatedAt)
            .Select(p => new ReviewLearnEvalCandidateRow { Id = p.Id, Repo = p.Repo, LayerKind = p.LayerKind, TargetLayer = p.TargetLayer, Team = p.Team })
            .Take(IReviewLearnEvalStore.MaxPerPass * 5).ToListAsync(ct);

    public Task<List<ReviewLearnSignal>> SignalsOfAsync(ReviewLearnProposal proposal, CancellationToken ct) =>
        _db.ReviewLearnSignals.AsNoTracking().Where(s => proposal.SignalIds.Contains(s.Id)).ToListAsync(ct);

    public Task<List<ReviewLearnCaseRunCostRow>> CaseRunCostsAsync(List<string> names, CancellationToken ct) =>
        _db.ReviewRuns.AsNoTracking()
            .Where(r => r.EvalCase != null && names.Contains(r.EvalCase) && r.Status != ReviewRunStatus.Queued && r.Status != ReviewRunStatus.Running)
            .Select(r => new ReviewLearnCaseRunCostRow { EvalCase = r.EvalCase, CostUsd = r.Nodes.Sum(n => n.CostUsd) }).ToListAsync(ct);

    public Task<decimal> SpentSinceAsync(ReviewLearnProposal proposal, DateTime dayStart, CancellationToken ct) =>
        _db.ReviewLearnProposals.AsNoTracking().Where(p => p.Id != proposal.Id && p.EvalStartedAt >= dayStart)
            .SumAsync(p => p.EvalCostUsd > 0 ? p.EvalCostUsd : p.EvalEstimateUsd, ct);
}
