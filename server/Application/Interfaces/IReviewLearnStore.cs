using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the reads and adds behind <c>ReviewLearnService</c>, the learn workflow (GitHub #191). Saves go through
/// the scope's <see cref="IUnitOfWork"/>.
/// </summary>
public interface IReviewLearnStore
{
    /// <summary>The run of finding <paramref name="findingId"/>, or null when there is no such finding.</summary>
    Task<Guid?> FindingRunIdAsync(Guid findingId, CancellationToken ct);

    /// <summary>
    /// The newest 100 proposals, untracked: of repo <paramref name="name"/> (its own or among its repos) when set, with the trimmed
    /// <paramref name="status"/> when set, and of learn run <paramref name="learnRunId"/> when set.
    /// </summary>
    Task<List<ReviewLearnProposal>> ListProposalsAsync(string? name, string? status, Guid? learnRunId, CancellationToken ct);

    /// <summary>The proposal <paramref name="id"/>, untracked, or null (single or default).</summary>
    Task<ReviewLearnProposal?> FindProposalAsync(Guid id, CancellationToken ct);

    /// <summary>The learn signals created at or after <paramref name="since"/>, of <paramref name="findingId"/> and <paramref name="repo"/> when set, untracked.</summary>
    Task<List<ReviewLearnSignal>> RecentSignalsAsync(DateTime since, Guid? findingId, string? repo, CancellationToken ct);

    /// <summary>Every proposal's signal ids.</summary>
    Task<List<List<Guid>>> ProposalSignalIdsAsync(CancellationToken ct);

    /// <summary>The findings whose id is one of <paramref name="findingIds"/>, by id, untracked.</summary>
    Task<Dictionary<Guid, ReviewFinding>> FindingsByIdAsync(List<Guid> findingIds, CancellationToken ct);

    /// <summary>The text of each finding event whose id is one of <paramref name="eventIds"/>, untracked.</summary>
    Task<Dictionary<Guid, string?>> EventTextsAsync(List<Guid> eventIds, CancellationToken ct);

    /// <summary>The proposals in one of <paramref name="poolStates"/>, tracked.</summary>
    Task<List<ReviewLearnProposal>> TrackedPoolAsync(List<string> poolStates, CancellationToken ct);

    /// <summary>The learn signals whose id is one of <paramref name="signalIds"/>, oldest first, untracked.</summary>
    Task<List<ReviewLearnSignal>> SignalsByIdAsync(List<Guid> signalIds, CancellationToken ct);

    void AddProposal(ReviewLearnProposal proposal);

    void AddGate(ReviewGate gate);
}
