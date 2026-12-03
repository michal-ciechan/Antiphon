using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// Runs one reviewer group (review engine design 4.7): a read-only agent session that reviews its
/// context pack and answers with an ABF <c>review-findings/1</c> document, returned as raw text for
/// the engine to parse. An implementation may finish at once or hand back a
/// <see cref="ReviewAgentResult.Handle"/> (for example an agent task id) that the executor stores
/// on the node execution and polls on its next pass.
/// </summary>
public interface IReviewAgentRunner
{
    /// <summary>
    /// Starts the reviewer, or with <see cref="ReviewAgentRequest.Handle"/> set, asks whether the one
    /// already started has finished. Throws <see cref="ReviewAgentRunnerException"/> when it cannot run.
    /// </summary>
    Task<ReviewAgentResult> RunAsync(ReviewAgentRequest request, CancellationToken ct);
}

/// <summary>
/// One reviewer group's work: its pack (and hash), its assigned checks, and where the change lives.
/// <see cref="Tier"/> is the group's tier (<c>deep</c> or <c>standard</c>); <see cref="LocalPath"/>
/// is the repository of a local-git subject. <see cref="CliProfile"/> is the run's own CLI profile (GitHub #120), which
/// the <c>cli</c> transport puts ahead of the group, repo and instance profiles; other transports ignore it.
/// </summary>
public sealed record ReviewAgentRequest(
    Guid RunId,
    int Iteration,
    int Round,
    string GroupKey,
    string Pack,
    string PackHash,
    IReadOnlyList<string> AssignedChecks,
    string Repo,
    int? PrNumber,
    string HeadSha,
    int Attempt,
    string? Handle = null,
    string? Tier = null,
    ReviewHost Host = ReviewHost.GitHub,
    string? LocalPath = null,
    Guid? NodeExecutionId = null,
    string? CliProfile = null,
    DateTime? NodeStartedAt = null,
    ReviewArtifactLocation? ArtifactLocation = null,
    IReadOnlyList<ReviewPromptSpan>? PackSpans = null);

public sealed record ReviewPromptSpan(string Source, int Start, int Length);

public enum ReviewAgentStatus
{
    /// <summary><see cref="ReviewAgentResult.Text"/> holds the reviewer's answer.</summary>
    Completed,

    /// <summary>Still running; poll again with <see cref="ReviewAgentResult.Handle"/>.</summary>
    Pending,

    /// <summary>Creation was deferred before a reviewer was allocated. Retry without a handle.</summary>
    Retry,
}

public sealed record ReviewAgentResult(ReviewAgentStatus Status, string? Text, string? Handle = null, ReviewAgentUsage? Usage = null)
{
    public static ReviewAgentResult Completed(string text, ReviewAgentUsage? usage = null) => new(ReviewAgentStatus.Completed, text, null, usage);

    /// <summary>Started (or still running) under <paramref name="handle"/>; the executor polls it on a later pass.</summary>
    public static ReviewAgentResult Pending(string handle) => new(ReviewAgentStatus.Pending, null, handle);

    public static ReviewAgentResult Retry() => new(ReviewAgentStatus.Retry, null);

    /// <summary>GitHub #118: the model-call cache's part in a completed answer; null when the cache was not in play.</summary>
    public ReviewModelCacheOutcome? Cache { get; init; }
}

/// <summary>
/// What the reviewer cost: a seat is <c>api-equivalent</c> (D-20). <see cref="CliName"/> and <see cref="CliVersion"/> are the
/// one-shot CLI profile and its executable's version (GitHub #120); null for other transports or when not known.
/// </summary>
public sealed record ReviewAgentUsage(
    string Provider,
    string? Model,
    ReviewTransport Transport,
    long InputTokens,
    long OutputTokens,
    decimal CostUsd,
    string CostBasis,
    string? CliName = null,
    string? CliVersion = null);

/// <summary>
/// GitHub #118: what the model-call cache did for one call: <see cref="Status"/> is <c>hit</c>, <c>miss</c> or
/// <c>bypassed</c>; <see cref="Key"/> is the cache key (null when the call could not be keyed); <see cref="SavedUsd"/> is
/// what a hit's original call cost.
/// </summary>
public sealed record ReviewModelCacheOutcome(string Status, string? Key, decimal SavedUsd)
{
    public const string Hit = "hit";
    public const string Miss = "miss";
    public const string Bypassed = "bypassed";
}

public sealed class ReviewAgentRunnerException(string message) : Exception(message);
