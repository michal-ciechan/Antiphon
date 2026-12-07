using System.Collections.Concurrent;
using System.Diagnostics;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #162: the prefix warm-up gate (<c>Review:Reviewers:PrefixWarmup</c>). The first reviewer per key (a run iteration with
/// its CLI profile and model, or GitHub #173 its API endpoint and model) leads and starts at once; a later reviewer of the same key
/// follows it and waits until the lead has written the shared prompt prefix to the provider's cache (its first output event, or
/// GitHub #173 its first response), until the lead ends, or for at most <c>PrefixWarmupMaxWaitSeconds</c>. With <c>off</c> nobody
/// waits.
/// </summary>
internal sealed class ReviewPrefixWarmups(IOptions<ReviewReviewerSettings>? reviewers, TimeProvider time, ILogger logger)
{
    private readonly ConcurrentDictionary<string, Gate> _gates = new(StringComparer.Ordinal);

    /// <summary>The lead's gate (for the first reviewer of <paramref name="key"/>) or the gate to follow; both null with the warm-up off.</summary>
    public (Gate? Lead, Gate? Follow) Join(string key)
    {
        if (reviewers?.Value is { WarmsPrefix: false })
            return (null, null);
        var mine = new Gate(time.GetUtcNow());
        var current = _gates.GetOrAdd(key, mine);
        return ReferenceEquals(current, mine) ? (mine, null) : (null, current);
    }

    /// <summary>Waits for the lead's gate to open, its end, or the warm-up's longest wait.</summary>
    public async Task FollowAsync(ReviewAgentRequest request, Gate follow, CancellationToken stopping)
    {
        if (follow.Opened.IsCompleted)
            return;
        var limit = TimeSpan.FromSeconds(Math.Max(0, reviewers?.Value.PrefixWarmupMaxWaitSeconds ?? new ReviewReviewerSettings().PrefixWarmupMaxWaitSeconds));
        var waited = Stopwatch.GetTimestamp();
        try
        {
            await follow.Opened.WaitAsync(limit, time, stopping);
            logger.LogInformation("Review run {RunId} reviewer {Group}: starts after the first reviewer's first output ({Seconds:0.0}s; prefix warm-up)",
                request.RunId, request.GroupKey, Stopwatch.GetElapsedTime(waited).TotalSeconds);
        }
        catch (TimeoutException)
        {
            logger.LogInformation("Review run {RunId} reviewer {Group}: starts without the first reviewer's output after {Seconds}s " +
                "(Review:Reviewers:PrefixWarmupMaxWaitSeconds)", request.RunId, request.GroupKey, limit.TotalSeconds);
        }
    }

    /// <summary>Drops the gates created before <paramref name="cutoff"/>.</summary>
    public void Forget(DateTimeOffset cutoff)
    {
        foreach (var (key, gate) in _gates)
        {
            if (gate.Created < cutoff)
                _gates.TryRemove(key, out _);
        }
    }

    /// <summary>One warm-up: opened by the lead's first output, or by its end.</summary>
    internal sealed class Gate(DateTimeOffset created)
    {
        private readonly TaskCompletionSource _opened = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public DateTimeOffset Created { get; } = created;
        public Task Opened => _opened.Task;

        public void Open() => _opened.TrySetResult();
    }
}
