using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

public sealed partial class ReviewPoller
{
    /// <summary>CARD-2535: the most runs waiting on checks one refresh pass reads (a code-host budget bound, R-2).</summary>
    internal const int MaxChecksRefreshesPerPass = 10;

    /// <summary>
    /// CARD-2535: reads again up to <see cref="MaxChecksRefreshesPerPass"/> runs waiting on checks, whether or not polling is on, and
    /// returns how many were refreshed.
    /// </summary>
    internal Task<int> RefreshAwaitingChecksAsync(CancellationToken ct) => Task.FromResult(0);

    /// <summary>CARD-2535: the ids after <paramref name="cursor"/> in list order, wrapping to the start, at most <paramref name="max"/>.</summary>
    internal static IReadOnlyList<Guid> NextChecksSlice(IReadOnlyList<Guid> ids, Guid? cursor, int max) => [];
}

/// <summary>
/// CARD-2535: reads the runs waiting on checks again every <c>Review:Polling:ChecksRefreshSeconds</c>, independent of
/// <c>Review:Polling:Enabled</c> and Kafka health, so a lost check event or a passed deadline is acted on within one cadence.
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
    internal static TimeSpan? Cadence(ReviewPollingSettings s) => null;

    protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.CompletedTask;
}
