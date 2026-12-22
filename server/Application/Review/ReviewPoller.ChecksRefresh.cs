using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

public sealed partial class ReviewPoller
{
    /// <summary>CARD-2535: the most runs waiting on checks one refresh pass reads (a code-host budget bound, R-2).</summary>
    internal const int MaxChecksRefreshesPerPass = 10;

    private readonly object _checksCursorGate = new();
    private Guid? _checksCursor;

    /// <summary>
    /// CARD-2535: reads again up to <see cref="MaxChecksRefreshesPerPass"/> runs waiting on checks, whether or not polling is on, and
    /// returns how many were refreshed. Each goes through <see cref="ReviewService.RefreshAsync"/> under its pull request's lease, the
    /// same read a check event or a poll makes, so green checks approve and a passed <c>ChecksTimeoutMinutes</c> deadline times out. Only
    /// runs the trigger snapshot tracks as open are read (that gives their repository and PR); the slice rotates by a cursor, so more
    /// than ten waiting runs are all read within <c>ceil(n/10)</c> passes. One run's failure is logged and the pass goes on; a failure to
    /// list the runs or read the snapshot reaches the caller.
    /// </summary>
    internal async Task<int> RefreshAwaitingChecksAsync(CancellationToken ct)
    {
        var ids = await WithServiceAsync(PollerActor, service => service.AwaitingChecksRunIdsAsync(ct));
        if (ids.Count == 0 || policy is null)
            return 0;
        var snapshot = await policy.GetAsync(ct);
        var tracked = snapshot.TrackedRuns.Where(r => r.State == ReviewTrackedState.Open)
            .GroupBy(r => r.RunId).ToDictionary(g => g.Key, g => g.First());
        IReadOnlyList<Guid> slice;
        lock (_checksCursorGate)
        {
            slice = NextChecksSlice([.. ids.Where(tracked.ContainsKey)], _checksCursor, MaxChecksRefreshesPerPass);
            if (slice.Count > 0)
                _checksCursor = slice[^1];
        }

        var refreshed = 0;
        foreach (var id in slice)
        {
            var run = tracked[id];
            try
            {
                await using var deliveries = ReviewApprovalPublisher.Defer(ct);
                using var lease = await state.GateForIdentity(run.RepositoryId).EnterPrAsync(run.Pr, ct);
                await WithServiceAsync(PollerActor, async service =>
                {
                    await service.RefreshAsync(id, null, ct);
                    return true;
                });
                refreshed++;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "The checks refresh of review run {RunId} ({Repo} #{Pr}) failed; the next pass reads it again.",
                    id, run.Repo, run.Pr);
            }
        }
        return refreshed;
    }

    /// <summary>
    /// CARD-2535: the ids after <paramref name="cursor"/> in list order, wrapping to the start, at most <paramref name="max"/>, each id
    /// at most once. A null or unknown cursor starts at the first id.
    /// </summary>
    internal static IReadOnlyList<Guid> NextChecksSlice(IReadOnlyList<Guid> ids, Guid? cursor, int max)
    {
        if (ids.Count == 0 || max <= 0)
            return [];
        var start = 0;
        if (cursor is { } after)
        {
            for (var i = 0; i < ids.Count; i++)
            {
                if (ids[i] == after)
                {
                    start = i + 1;
                    break;
                }
            }
        }
        var slice = new Guid[Math.Min(max, ids.Count)];
        for (var i = 0; i < slice.Length; i++)
            slice[i] = ids[(start + i) % ids.Count];
        return slice;
    }
}

/// <summary>
/// CARD-2535: reads the runs waiting on checks again every <c>Review:Polling:ChecksRefreshSeconds</c> (120 s, at least 30, 0 turns it
/// off), independent of <c>Review:Polling:Enabled</c> and Kafka health, so a lost check event or a passed deadline is acted on within
/// one cadence. The setting is read on every tick, so a change needs no restart. The next wait is created before a pass starts (a fixed
/// rate); a failed pass is logged and the next cadence runs again.
/// </summary>
public sealed class ReviewChecksRefresher(ReviewPoller poller, IOptions<ReviewPollingSettings> settings, TimeProvider time,
    ILogger<ReviewChecksRefresher> logger) : BackgroundService
{
    /// <summary>The wait while the checks refresh is off.</summary>
    internal static readonly TimeSpan IdleTick = TimeSpan.FromSeconds(30);

    private int _passes;
    private int _ticks;

    /// <summary>Finished refresh passes (failed ones included).</summary>
    internal int Passes => Volatile.Read(ref _passes);

    /// <summary>Finished loop iterations; once it reaches n the n-th iteration's pass has finished and its next delay exists.</summary>
    internal int Ticks => Volatile.Read(ref _ticks);

    /// <summary>The cadence: null (off) at 0 or less, else at least 30 seconds.</summary>
    internal static TimeSpan? Cadence(ReviewPollingSettings s) =>
        s.ChecksRefreshSeconds <= 0
            ? null
            : TimeSpan.FromSeconds(Math.Max(ReviewPollingSettings.MinimumChecksRefreshSeconds, s.ChecksRefreshSeconds));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        while (!stoppingToken.IsCancellationRequested)
        {
            var cadence = Cadence(settings.Value);
            var delay = Task.Delay(cadence ?? IdleTick, time, stoppingToken);
            if (cadence is not null)
            {
                try
                {
                    await poller.RefreshAwaitingChecksAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "A checks refresh pass failed; the next one runs in {Seconds} s.", cadence.Value.TotalSeconds);
                }
                finally
                {
                    Interlocked.Increment(ref _passes);
                }
            }
            Interlocked.Increment(ref _ticks);
            try
            {
                await delay;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }
}
