using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <param name="GateChecksJson">GitHub #300: the kept checks of a run at a person's gate (GitHub #337: or approved, for a watched run; null for
/// other runs), for the poll's refresh.</param>
/// <param name="BehindHeadSha">GitHub #324: the head the run was left behind (null when it is not behind), so the daily reconcile does not
/// count a run already behind at the pull request's head as drifted.</param>
internal sealed record ReviewPollingRunHead(Guid Id, int PrNumber, ReviewRunStatus Status, string HeadSha,
    DateTime StartedAt, bool Walked, string? GateChecksJson = null, DateTime? LastIterationAt = null, string? BehindHeadSha = null);

internal interface IReviewPollingStore
{
    // These claims are delivered by finding sync even on instances that never poll repositories.
    const string FixSummaryPrefix = "fix-check:";
    const string FixSummaryHeading = "**Fix check**\n- ";
    const int MaxSummaryReadFailures = 6;

    Task<Dictionary<int, ReviewPollingRunHead>> LatestRunsAsync(ReviewHost host, string repositoryKey, CancellationToken ct);
    Task<List<Guid>> UnboundRunIdsAsync(ReviewHost host, string repo, CancellationToken ct);
    Task<bool> HasHandledCommandAsync(ReviewHost host, string repositoryKey, string marker, CancellationToken ct);
    Task<bool> TryClaimAsync(string repositoryKey, string commentId, int prNumber, DateTime now, CancellationToken ct);
    Task SetReplyAsync(string repositoryKey, string commentId, string reply, CancellationToken ct);
    Task<List<ReviewPollingCommandClaim>> PendingAcknowledgementsAsync(string repositoryKey, int maxAttempts, int limit, CancellationToken ct);
    Task<List<ReviewPollingCommandClaim>> PendingCommandSummariesAsync(string repositoryKey, int maxAttempts, int limit, CancellationToken ct);
    Task<List<ReviewPollingCommandClaim>> PendingFixSummariesAsync(int maxAttempts, int limit, CancellationToken ct);
    Task<List<ReviewPollingCommandClaim>> SummaryClaimsAsync(string repositoryKey, int prNumber, CancellationToken ct);
    Task<bool> TryBeginAcknowledgementAsync(string repositoryKey, string commentId, int maxAttempts, CancellationToken ct);
    Task<bool> SummaryReadsExhaustedAsync(string repositoryKey, string commentId, CancellationToken ct);
    Task<int> RecordSummaryReadFailureAsync(string repositoryKey, string commentId, DateTime now, CancellationToken ct);
    Task<int> AcknowledgementAttemptsAsync(string repositoryKey, string commentId, CancellationToken ct);
    Task MarkAcknowledgedAsync(string repositoryKey, string commentId, DateTime now, bool onlyPending, CancellationToken ct);

    /// <summary>Joins the owner's open claim transaction with this store's separate change tracker.</summary>
    Task JoinClaimAsync(IReviewPollingStore owner, CancellationToken ct);
}
