using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// The reads behind the rule changes page (<c>ReviewRuleChangeService</c>): learn proposals with the disputes that led to them and how often
/// their checks were dismissed. Tracked reads are saved through the scope's <see cref="IUnitOfWork"/>.
/// </summary>
public interface IReviewRuleChangeStore : IReviewLearnMergeStore
{
    /// <summary>The newest proposals (at most <paramref name="max"/>) of <paramref name="repo"/> (proposed in it or promoted from it) or of every repo, untracked.</summary>
    Task<List<ReviewLearnProposal>> NewestAsync(string? repo, int max, CancellationToken ct);

    /// <summary>How many proposals <see cref="NewestAsync"/> would list without a cap.</summary>
    Task<int> CountAsync(string? repo, CancellationToken ct);

    Task<ReviewLearnProposal?> FindAsync(Guid id, CancellationToken ct);

    /// <summary>Each signal of <paramref name="signalIds"/> with its finding and what the person wrote, oldest first.</summary>
    Task<List<ReviewRuleChangeDisputeRow>> DisputesAsync(List<Guid> signalIds, CancellationToken ct);

    /// <summary>
    /// Antiphon's own findings of live runs since <paramref name="since"/>, counted per check, repo and UTC day: no dry runs, no evals, no
    /// findings imported from the code host.
    /// </summary>
    Task<List<ReviewCheckDayRow>> FindingDaysAsync(string? repo, DateTime since, CancellationToken ct);

    Task<ReviewLearnProposal?> FindTrackedAsync(Guid id, CancellationToken ct);

    Task<ReviewGate?> FindTrackedGateAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// The proposals in a pull request that is not known to be merged, tracked, longest unchanged first: those on their way, and dismissed ones
    /// changed since <paramref name="dismissedSince"/> (their pull request may still be merged on the code host).
    /// </summary>
    Task<List<ReviewLearnProposal>> TrackedInPullRequestAsync(DateTime dismissedSince, int max, CancellationToken ct);
}

/// <summary>One person's answer to one finding, behind a suggested rule change.</summary>
public sealed record ReviewRuleChangeDisputeRow
{
    public required Guid SignalId { get; init; }
    public required string Repo { get; init; }
    public int? PrNumber { get; init; }
    public required string FindingKey { get; init; }
    public string? Title { get; init; }
    public ReviewFindingStatus? FindingStatus { get; init; }
    public required string Login { get; init; }
    public string? DisplayName { get; init; }
    public string? Text { get; init; }
    public string? Instruction { get; init; }
    public string? ThreadUrl { get; init; }
    public DateTime CreatedAt { get; init; }
}

/// <summary>One check's findings in one repo raised on one UTC day, and how many of them are dismissed.</summary>
public sealed record ReviewCheckDayRow
{
    public required string CheckId { get; init; }
    public required string Repo { get; init; }
    public DateTime Day { get; init; }
    public int Raised { get; init; }
    public int Dismissed { get; init; }
}
