using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

public interface IIssueTracker
{
    TrackerKind Kind { get; }

    /// <summary>
    /// CARD-2882: set when the issue list stopped at its page cap and a later page was still offered.
    /// Null when the list that was returned is the whole active set. Absence is then not evidence.
    /// </summary>
    string? ListLimitNotice => null;

    Task<IReadOnlyList<TrackedIssue>> FetchCandidatesAsync(IssueTrackerConfig config, CancellationToken ct);

    Task<IReadOnlyList<TrackedIssue>> FetchByStatesAsync(
        IssueTrackerConfig config,
        IReadOnlyList<string> states,
        CancellationToken ct);

    Task<IReadOnlyList<TrackedIssue>> FetchByIdsAsync(
        IssueTrackerConfig config,
        IReadOnlyList<string> externalIds,
        CancellationToken ct);

    /// <summary>
    /// CARD-2879: <see cref="FetchByIdsAsync"/> for many linked issues, where one that is no longer there is named and
    /// does not fail the others. A tracker that cannot tell a missing issue from a failure names none.
    /// </summary>
    async Task<TrackedIssueLookup> LookUpByIdsAsync(
        IssueTrackerConfig config,
        IReadOnlyList<string> externalIds,
        CancellationToken ct) =>
        new(await FetchByIdsAsync(config, externalIds, ct), []);
}

public sealed record TrackedIssueLookup(IReadOnlyList<TrackedIssue> Issues, IReadOnlyList<GoneIssue> Gone);

/// <summary>An issue that was deleted, moved or transferred, under the id that was asked for.</summary>
public sealed record GoneIssue(string ExternalId, string Reason);

/// <summary>CARD-2879: what one read of a board's tracker tells the pushes that follow it in the same run.</summary>
public sealed class SeenIssues
{
    public List<GoneIssue> Gone { get; } = [];

    /// <summary>Whether the candidate request failed, including a first-page failure.</summary>
    public bool CandidateListFailed { get; set; }

    /// <summary>Explanation from the tracker when a list stopped partway through.</summary>
    public string? IncompleteCandidateList { get; set; }

    /// <summary>The ids of the linked issues that were read one by one and are closed.</summary>
    public HashSet<string> Closed { get; } = new(StringComparer.Ordinal);

    /// <summary>CARD-2882: notices from reads of the linked issues.</summary>
    public List<string> Notices { get; } = [];
}

public sealed record IssueTrackerConfig(
    TrackerKind Kind,
    string BaseUrl,
    string? ProjectKey,
    string? Repository,
    IReadOnlyList<string> ActiveStates,
    string? ApiKeyEnv,
    string? Jql,
    IReadOnlyDictionary<string, string> Options,
    /// <summary>Optional CARD-0106 ApiKeys name (<c>tracker.token_key</c>).</summary>
    string? TokenKeyName = null,
    /// <summary>
    /// Resolved bearer token populated by <c>TrackerTokenResolver</c> before tracker calls.
    /// Never serialized, never logged.
    /// </summary>
    string? ResolvedToken = null,
    /// <summary>
    /// Tracker logins treated as operators for this board (<c>tracker.operator_logins</c>).
    /// Empty/null: the author rule never fires and nothing is marked for review.
    /// </summary>
    IReadOnlyList<string>? OperatorLogins = null,
    bool ReviewPickupEnabled = false,
    IReadOnlySet<long>? ReviewPickupActors = null);

public sealed record TrackedIssue(
    string ExternalId,
    string ExternalKey,
    string Title,
    string Description,
    string State,
    int Priority,
    IReadOnlyList<string> Labels,
    IReadOnlyList<string> BlockedByExternalIds,
    string Url,
    string RawPayloadJson,
    string? Author = null,
    /// <summary>When a closed issue was closed, if the tracker says so.</summary>
    DateTime? ClosedAt = null);

/// <summary>CARD-0166: write + comment-pull capabilities. Implemented by GitHub only.</summary>
public interface IBidirectionalIssueTracker : IIssueTracker
{
    Task<IReadOnlyList<TrackedIssueComment>> FetchCommentsSinceAsync(
        IssueTrackerConfig config,
        DateTime? since,
        CancellationToken ct);

    /// <summary>The comments of one issue since a time, without paging through the rest of the repository.</summary>
    Task<IReadOnlyList<TrackedIssueComment>> FetchIssueCommentsSinceAsync(
        IssueTrackerConfig config,
        string externalId,
        DateTime since,
        CancellationToken ct);

    Task<TrackedIssueComment> PostCommentAsync(
        IssueTrackerConfig config,
        string externalId,
        string body,
        CancellationToken ct);

    Task AddLabelsAsync(
        IssueTrackerConfig config,
        string externalId,
        IReadOnlyList<string> labels,
        CancellationToken ct);

    Task RemoveLabelAsync(
        IssueTrackerConfig config,
        string externalId,
        string label,
        CancellationToken ct);

    Task ReplaceLabelsAsync(
        IssueTrackerConfig config,
        string externalId,
        IReadOnlyList<string> labels,
        CancellationToken ct);

    Task SetStateAsync(
        IssueTrackerConfig config,
        string externalId,
        string state,
        string? stateReason,
        CancellationToken ct);

    Task<TrackedIssue> CreateIssueAsync(
        IssueTrackerConfig config,
        string title,
        string body,
        IReadOnlyList<string> labels,
        CancellationToken ct);

    Task UpdateIssueContentAsync(
        IssueTrackerConfig config,
        string externalId,
        string title,
        string body,
        CancellationToken ct);
}

public sealed record TrackedIssueComment(
    string ExternalCommentId,
    string IssueExternalId,
    string Author,
    string Body,
    string Url,
    DateTime CreatedAt,
    DateTime UpdatedAt);
