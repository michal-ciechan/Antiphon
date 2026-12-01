using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// One task's token spend, read off its delegate session's stored transcript: each API call counted once, bounded to
/// the task's own dispatch-to-settle window. The query and why both rules are load-bearing live with
/// <see cref="ITranscriptUsageReader"/>'s EF implementation (CARD-1729 Phase 9).
/// </summary>
public static class DelegationUsageRollup
{
    /// <param name="afterUtc">Exclusive lower bound — the task's dispatch. Null means no bound.</param>
    /// <param name="untilUtc">Inclusive upper bound — when the task settled (or "now" at settle time).</param>
    public static async Task<TokenSpend> ForSessionAsync(
        ITranscriptUsageReader transcripts, Guid sessionId, DateTime? afterUtc, DateTime untilUtc, CancellationToken ct)
    {
        var usage = await transcripts.ForSessionAsync(sessionId, afterUtc, untilUtc, ct);
        return new TokenSpend(usage.InputTokens, usage.CacheReadTokens, usage.CacheCreationTokens, usage.OutputTokens);
    }
}
