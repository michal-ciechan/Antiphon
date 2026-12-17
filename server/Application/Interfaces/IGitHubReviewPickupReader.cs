namespace Antiphon.Server.Application.Interfaces;

public interface IGitHubReviewPickupReader
{
    Task<GitHubReviewEvidence> ReadEvidenceAsync(IssueTrackerConfig config, GitHubReviewScope scope, CancellationToken ct);

    Task<IReadOnlyList<ReviewLabelEvent>> ReadReviewsAsync(
        IssueTrackerConfig config, DateTime enabledAtUtc, CancellationToken ct);
}

public sealed record ReviewLabelEvent(int Number, long Id, DateTime AtUtc, long ActorId, string? Denial);
