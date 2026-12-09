using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the reads behind <c>ContextCompactionService</c>, on the context of the scope each sweep
/// step opens. Every read is untracked; an owner's AutoCompactFailed incident is saved through that scope's
/// <see cref="IUnitOfWork"/>.
/// </summary>
public interface IContextCompactionStore
{
    /// <summary>The Running sessions whose agent kind is one of <paramref name="kinds"/> (a parameter), unordered.</summary>
    Task<List<ContextCompactionSessionRow>> ListRunningSessionsAsync(AgentKind[] kinds, CancellationToken ct);

    /// <summary>The agents whose PersistentSessionId is one of <paramref name="sessionIdTexts"/>.</summary>
    Task<List<Agent>> ListClaimingAgentsAsync(List<string> sessionIdTexts, CancellationToken ct);

    /// <summary>Whether the session is still Running.</summary>
    Task<bool> IsRunningAsync(Guid sessionId, CancellationToken ct);

    /// <summary>
    /// Whether the session has a Supervision message that is Pending, or Sent at or after <paramref name="sentCutoff"/>.
    /// </summary>
    Task<bool> HasOpenSupervisionMessageAsync(Guid sessionId, DateTime sentCutoff, CancellationToken ct);

    /// <summary>
    /// The session's transcript rows with the columns the idle, cooldown and fullness checks read.
    /// The sweep does not call this. It reads <see cref="ReadFactsAsync"/> or the three narrow reads.
    /// </summary>
    Task<List<ContextCompactionTranscriptRow>> ListTranscriptRowsAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The compaction snapshot written with transcript inserts, or null when this session has never been ingested through the server.</summary>
    Task<SessionCompactionFacts?> ReadFactsAsync(Guid sessionId, CancellationToken ct);

    /// <summary>Max <c>Timestamp ?? CreatedAt</c>. The query does not select <c>Text</c>.</summary>
    Task<DateTime?> ReadNewestActivityAsync(Guid sessionId, CancellationToken ct);

    /// <summary>
    /// CompactBoundary rows and user prompts whose text may be /compact or /clear. <c>Text</c> is selected
    /// here and only here.
    /// </summary>
    Task<List<CompactionSignalRow>> ReadCompactSignalsAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The additive and turn-sum usage winners. The query does not select <c>Text</c>.</summary>
    Task<CompactionUsageRead> ReadUsageInputsAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The transcript working read for the session, tagged with <paramref name="caller"/>.</summary>
    Task<bool> IsWorkingAsync(Guid sessionId, string caller, CancellationToken ct);

    /// <summary>The session's Supervision messages Sent before <paramref name="cutoff"/>, oldest SentAt first.</summary>
    Task<List<SessionQueuedMessage>> ListTimedOutSupervisionMessagesAsync(Guid sessionId, DateTime cutoff, CancellationToken ct);

    /// <summary>
    /// Whether an AutoCompactFailed incident on the session, or an alert with <paramref name="dedupKey"/> on it, was
    /// created at or after <paramref name="sinceUtc"/> (the incident read first, the alert read only without one).
    /// </summary>
    Task<bool> HasAutoCompactFailedSinceAsync(Guid sessionId, string dedupKey, DateTime sinceUtc, CancellationToken ct);

    /// <summary>Whether a manual CompactBoundary landed on the session after sequence <paramref name="floor"/>.</summary>
    Task<bool> HasManualCompactBoundaryAfterAsync(Guid sessionId, long floor, CancellationToken ct);
}

public sealed record ContextCompactionSessionRow(Guid Id, string? EffectiveModelId, AgentKind AgentKind);

public sealed record ContextCompactionTranscriptRow(long Sequence, string Kind, string? Text, int? InputTokens,
    int? OutputTokens, int? CacheReadTokens, int? CacheCreationTokens, string? Model, bool? IsApiError, int? ModelCalls,
    DateTime? Timestamp, DateTime CreatedAt);

/// <summary>A cooldown, /clear, or auto-compact candidate. <see cref="Text"/> is how /compact and /clear are recognized.</summary>
public sealed record CompactionSignalRow(
    long Sequence, string Kind, string? Text, DateTime? Timestamp, DateTime CreatedAt);

/// <summary>One usage-bearing winner. No text: fullness arithmetic does not read it.</summary>
public sealed record CompactionUsageInput(
    long Sequence, string Kind, int? InputTokens, int? OutputTokens, int? CacheReadTokens,
    int? CacheCreationTokens, string? Model, bool? IsApiError, int? ModelCalls, DateTime? Timestamp);

/// <summary>Both occupancy winners. Accounting is chosen later, from the provider contract.</summary>
public sealed record CompactionUsageRead(CompactionUsageInput? Additive, CompactionUsageInput? TurnSum);
