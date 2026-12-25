using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): what <c>ReviewLearnMerges</c> (GitHub #192) reads and adds when it merges a learn proposal's pull request
/// or opens and decides its <c>LearnProposal</c> gate. Proposal reads are tracked; the caller saves.
/// </summary>
public interface IReviewLearnMergeStore
{
    /// <summary>The other proposals in the same pull request (<paramref name="number"/>) of <paramref name="proposal"/>'s host and layer repo, tracked.</summary>
    Task<List<ReviewLearnProposal>> TrackedPullRequestPeersAsync(ReviewLearnProposal proposal, int number, CancellationToken ct);

    /// <summary>The run's newest iteration number, or null without one.</summary>
    Task<int?> NewestIterationAsync(Guid runId, CancellationToken ct);

    void AddGate(ReviewGate gate);

    /// <summary>The proposal whose gate is <paramref name="gate"/>, tracked (first or default).</summary>
    Task<ReviewLearnProposal?> TrackedProposalOfGateAsync(ReviewGate gate, CancellationToken ct);
}

/// <summary>
/// CARD-1729 Phase 9, round (d): the reads behind <c>ReviewLearnEvalService</c>, the A/B eval gate on learn proposals (GitHub #192), with the
/// merge reads it shares with the gate decision. Saves go through the scope's <see cref="IUnitOfWork"/>.
/// </summary>
public interface IReviewLearnEvalStore : IReviewLearnMergeStore
{
    /// <summary>The most proposals one scheduled pass starts or advances (aliased by <c>ReviewLearnEvalService.MaxPerPass</c>).</summary>
    const int MaxPerPass = 20;

    /// <summary>The proposal <paramref name="id"/>, tracked, or null (single or default).</summary>
    Task<ReviewLearnProposal?> FindTrackedProposalAsync(Guid id, CancellationToken ct);

    /// <summary>The proposal <paramref name="id"/>, tracked; throws when it is gone (single).</summary>
    Task<ReviewLearnProposal> GetTrackedProposalAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// The oldest awaiting-eval, evaluating, or proposed-in-place proposals (at most <c>ReviewLearnEvalService.MaxPerPass</c> x 5), untracked,
    /// with the columns the per-layer switch reads.
    /// </summary>
    Task<List<ReviewLearnEvalCandidateRow>> EvalCandidatesAsync(CancellationToken ct);

    /// <summary>The learn signals of <paramref name="proposal"/> (its <c>SignalIds</c>), untracked.</summary>
    Task<List<ReviewLearnSignal>> SignalsOfAsync(ReviewLearnProposal proposal, CancellationToken ct);

    /// <summary>Each finished run of an eval case named in <paramref name="names"/>, with its cost over all its executions.</summary>
    Task<List<ReviewLearnCaseRunCostRow>> CaseRunCostsAsync(List<string> names, CancellationToken ct);

    /// <summary>The A/B spend (cost, else estimate) of every other proposal whose A/B started at or after <paramref name="dayStart"/>.</summary>
    Task<decimal> SpentSinceAsync(ReviewLearnProposal proposal, DateTime dayStart, CancellationToken ct);
}

/// <summary>An A/B candidate proposal: its id and the columns its learn switches are read by.</summary>
public sealed record ReviewLearnEvalCandidateRow
{
    public required Guid Id { get; init; }
    public required string Repo { get; init; }
    public required string LayerKind { get; init; }
    public string? TargetLayer { get; init; }
    public string? Team { get; init; }
}

/// <summary>One finished run of an eval case and its cost.</summary>
public sealed record ReviewLearnCaseRunCostRow
{
    public string? EvalCase { get; init; }
    public decimal CostUsd { get; init; }
}
