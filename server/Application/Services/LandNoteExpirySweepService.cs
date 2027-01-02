using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-0747. Operator sweep over open land and completion notes created at least
/// <c>olderThanDays</c> ago (never fewer than <see cref="MinimumDays"/>). A dry run (the default)
/// classifies and writes nothing. Apply settles each eligible note through
/// <see cref="AgentTaskLandNotificationService.ExpireAgedAsync"/>, the rule the reconcile itself uses:
/// LegacyUnverified with <c>receipt_expired_aged</c>, and a never-typed row canceled first. It never
/// deletes a row, never touches a younger note, a non-terminal one or a row the queue already typed.
/// Running it twice is safe: a settled note is no longer open.
/// Debug 3b0adade: it then applies <see cref="AgedQueueRowExpiry"/> with the same cutoff, so a never-typed
/// Pending Delegation or Check row of a terminal task that no open land note owns is canceled too.
/// <para>CARD-1729 Phase 9: the page read goes through <see cref="ILandNoteExpirySweepStore"/> and the aged queue-row
/// pass through <see cref="IAgedQueueRowExpiryRunner"/>, which still runs it on the sweep's own context.</para>
/// </summary>
public sealed class LandNoteExpirySweepService(ILandNoteExpirySweepStore store, IAgedQueueRowExpiryRunner queueRows,
    IServiceScopeFactory scopes, TimeProvider clock)
{
    public const int MinimumDays = 7;
    private const int PageSize = ILandNoteExpirySweepStore.PageSize;

    /// <param name="endedSessions">CARD-2941: false only reports the rows of ended sessions, also when the rest is applied.</param>
    public async Task<LandNoteExpirySweepDto> SweepAsync(bool apply, int? olderThanDays, CancellationToken ct, bool endedSessions = false)
    {
        var days = olderThanDays ?? MinimumDays;
        if (days < MinimumDays)
            throw new ValidationException("olderThanDays", $"must be at least {MinimumDays} days.");
        var now = clock.GetUtcNow().UtcDateTime;
        var cutoff = now.AddDays(-days);
        var outcomes = new Dictionary<string, int>(StringComparer.Ordinal);
        var settledByKind = new Dictionary<string, int>(StringComparer.Ordinal);
        var settledByState = new Dictionary<string, int>(StringComparer.Ordinal);
        var failures = 0;
        var scanned = 0;
        Guid? cursor = null;
        while (true)
        {
            var ids = await store.ListOpenAgedNoteIdsAsync(cutoff, cursor, ct);
            foreach (var id in ids)
            {
                scanned++;
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var (outcome, kind, state) = await scope.ServiceProvider.GetRequiredService<AgentTaskLandNotificationService>()
                        .ExpireAgedAsync(id, cutoff, apply, ct);
                    Increment(outcomes, outcome.ToString());
                    if (outcome is AgentTaskLandNotificationService.ExpiryOutcome.Settled
                        or AgentTaskLandNotificationService.ExpiryOutcome.WouldSettle)
                    {
                        Increment(settledByKind, kind.ToString());
                        Increment(settledByState, state.ToString());
                    }
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    failures++;
                }
            }
            if (ids.Count < PageSize) break;
            cursor = ids[^1];
        }
        // Rows with no open land note: the notes above settle their own rows first, so nothing is counted twice.
        await using var queueScope = scopes.CreateAsyncScope();
        var queued = await queueRows.ExpireAsync(queueScope.ServiceProvider, cutoff, apply, lockWait: null, ct);
        var ended = await queueRows.ExpireAsync(queueScope.ServiceProvider, cutoff, apply && endedSessions, lockWait: null, ct,
            AgedQueueRowRule.SessionEnded);
        return new LandNoteExpirySweepDto(apply, days, cutoff, scanned, outcomes, settledByKind, settledByState, failures, queued, ended);
    }

    private static void Increment(Dictionary<string, int> counts, string key) =>
        counts[key] = counts.GetValueOrDefault(key) + 1;
}

/// <summary>
/// CARD-0747 sweep result. <c>Outcomes</c> counts every scanned note by what happened
/// (<c>WouldSettle</c> on a dry run, <c>Settled</c> on apply, otherwise why it was left);
/// <c>EligibleByKind</c> and <c>EligibleByState</c> break down the settled (or would-settle) ones.
/// <c>QueueRows</c> (Debug 3b0adade, additive) is the aged queue-row rule over rows no open note owns.
/// <c>EndedSessionRows</c> (CARD-2941) is what is left of that age in sessions that ended; it shares rows with
/// <c>QueueRows</c> on a dry run.
/// </summary>
public sealed record LandNoteExpirySweepDto(bool Apply, int OlderThanDays, DateTime Cutoff, int Scanned,
    IReadOnlyDictionary<string, int> Outcomes, IReadOnlyDictionary<string, int> EligibleByKind,
    IReadOnlyDictionary<string, int> EligibleByState, int Failures, AgedQueueRowExpiryDto QueueRows,
    AgedQueueRowExpiryDto EndedSessionRows);

public sealed record LandNoteExpirySweepRequest(bool? Apply, int? OlderThanDays);

/// <summary>
/// CARD-1729 Phase 9: runs <see cref="AgedQueueRowExpiry"/> for the operator sweep on the sweep's own context, with
/// the queue resolved from <paramref name="queueServices"/> (the sweep's queue scope), until that class has its own port.
/// </summary>
public interface IAgedQueueRowExpiryRunner
{
    Task<AgedQueueRowExpiryDto> ExpireAsync(IServiceProvider queueServices, DateTime cutoff, bool apply, TimeSpan? lockWait,
        CancellationToken ct, AgedQueueRowRule rule = AgedQueueRowRule.SourceTaskEnded);
}
