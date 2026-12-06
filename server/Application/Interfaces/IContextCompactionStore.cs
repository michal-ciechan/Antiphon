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

    /// <summary>The session's transcript rows with the columns the idle, cooldown and fullness checks read.</summary>
    Task<List<ContextCompactionTranscriptRow>> ListTranscriptRowsAsync(Guid sessionId, CancellationToken ct);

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
