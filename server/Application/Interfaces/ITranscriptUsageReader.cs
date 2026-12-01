namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9: one task's token spend, read off its delegate session's stored transcript
/// (<c>DelegationUsageRollup</c>). Each API call counts once, and only inside the task's window.
/// </summary>
public interface ITranscriptUsageReader
{
    /// <param name="afterUtc">Exclusive lower bound, the task's dispatch. Null means no bound.</param>
    /// <param name="untilUtc">Inclusive upper bound, when the task settled.</param>
    Task<TranscriptTokenUsage> ForSessionAsync(Guid sessionId, DateTime? afterUtc, DateTime untilUtc, CancellationToken ct);
}

/// <summary>The four counters, kept separate because each is priced differently.</summary>
public readonly record struct TranscriptTokenUsage(long InputTokens, long CacheReadTokens, long CacheCreationTokens, long OutputTokens);
