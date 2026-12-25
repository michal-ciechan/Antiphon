using System.Collections.Concurrent;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #162: the prefix warm-up gate (<c>Review:Reviewers:PrefixWarmup</c>). The first reviewer per key (a run iteration with
/// its CLI profile and model, or GitHub #173 its API endpoint and model) leads and starts at once; a later reviewer of the same key
/// follows it and waits for its first CLI output event or API response, until the lead ends, or for at most
/// <c>PrefixWarmupMaxWaitSeconds</c>. With <c>off</c> nobody waits.
/// </summary>
internal sealed class ReviewPrefixWarmups(IOptions<ReviewReviewerSettings>? reviewers, TimeProvider time, ILogger logger)
{
    private readonly ConcurrentDictionary<string, Gate> _gates = new(StringComparer.Ordinal);

    /// <summary>The lead's gate (for the first reviewer of <paramref name="key"/>) or the gate to follow; both null with the warm-up off.</summary>
    public (Gate? Lead, Gate? Follow) Join(string key)
    {
        if (reviewers?.Value is { WarmsPrefix: false })
            return (null, null);
        var mine = new Gate(key, time, logger);
        var current = _gates.GetOrAdd(key, mine);
        return ReferenceEquals(current, mine) ? (mine, null) : (null, current);
    }

    /// <summary>Waits for the lead's gate to open, its end, or the warm-up's longest wait.</summary>
    public async Task FollowAsync(ReviewAgentRequest request, Gate follow, CancellationToken stopping)
    {
        if (follow.Opened.IsCompleted)
            return;
        var limit = TimeSpan.FromSeconds(Math.Max(0, reviewers?.Value.PrefixWarmupMaxWaitSeconds ?? new ReviewReviewerSettings().PrefixWarmupMaxWaitSeconds));
        var started = time.GetTimestamp();
        TimeSpan? firstOutput = null;
        string outcome;
        try
        {
            firstOutput = await follow.Opened.WaitAsync(limit, time, stopping);
            outcome = firstOutput.HasValue ? "first output" : "end without output";
        }
        catch (TimeoutException)
        {
            outcome = "timeout";
        }

        var waited = time.GetElapsedTime(started).TotalSeconds;
        var (chars, tokens) = follow.PrefixSize;
        const string message = "Review run {RunId} iteration {Iteration} reviewer {Group} prefix warm-up {WarmupRole} {WarmupKey} " +
            "{WarmupOutcome} after {WaitSeconds:0.###}s (Review:Reviewers:PrefixWarmupMaxWaitSeconds={LimitSeconds}, " +
            "shared prefix {PrefixChars} chars, {EstimatedPrefixTokens} estimated tokens)";
        if (firstOutput is { } elapsed)
            logger.LogInformation(message + " lead first output at {LeadFirstOutputSeconds:0.###}s",
                request.RunId, request.Iteration, request.GroupKey, "follower", follow.Key, outcome, waited, limit.TotalSeconds,
                chars, tokens, elapsed.TotalSeconds);
        else
            logger.LogInformation(message, request.RunId, request.Iteration, request.GroupKey, "follower", follow.Key, outcome,
                waited, limit.TotalSeconds, chars, tokens);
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
    internal sealed class Gate(string key, TimeProvider time, ILogger logger)
    {
        private readonly TaskCompletionSource<TimeSpan?> _opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly long _joined = time.GetTimestamp();
        private volatile int _prefixChars = -1; // A follower can time out before the lead formats its prompt.

        public string Key { get; } = key;
        public DateTimeOffset Created { get; } = time.GetUtcNow();
        public Task<TimeSpan?> Opened => _opened.Task;

        public void SetPrefixChars(int chars) => _prefixChars = chars;

        public (int? Chars, long? Tokens) PrefixSize
        {
            get
            {
                var chars = _prefixChars;
                return chars < 0 ? (null, null) : (chars, ReviewPrefixCacheUse.Tokens(chars));
            }
        }

        public void FirstOutput(ReviewAgentRequest request)
        {
            var elapsed = time.GetElapsedTime(_joined);
            if (!_opened.TrySetResult(elapsed))
                return;

            var (chars, tokens) = PrefixSize;
            logger.LogInformation("Review run {RunId} iteration {Iteration} reviewer {Group} prefix warm-up {WarmupRole} {WarmupKey} " +
                "first output at {LeadFirstOutputSeconds:0.###}s (shared prefix {PrefixChars} chars, {EstimatedPrefixTokens} estimated tokens)",
                request.RunId, request.Iteration, request.GroupKey, "lead", Key, elapsed.TotalSeconds, chars, tokens);
        }

        public void End() => _opened.TrySetResult(null);
    }
}
