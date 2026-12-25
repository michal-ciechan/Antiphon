using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>GitHub #322: which work goes first: a new PR, a push, a command or a re-request before a base move or a status.</summary>
public enum ReviewRefreshPriority
{
    Foreground,
    Background,
}

/// <summary>GitHub #322: one PR's lane on the refresh workers.</summary>
public readonly record struct ReviewRefreshKey(ReviewHost Host, string RepositoryId, int Pr);

/// <summary>
/// GitHub #322: the refresh workers, for <c>GET /api/review-triggers</c>: the limits, what runs and waits now, the oldest waiting
/// item, the counts since the start, and the time per item (p50 and p95 of the last 256). <c>Backlogged</c> is the oldest waiting
/// item past <c>Review:Triggers:RefreshBacklogWarnSeconds</c>.
/// </summary>
public sealed record ReviewRefreshQueueDto(
    int Limit, int PerHostLimit, int Running, int Waiting, int Lanes, DateTime? OldestWaitingSince, double? OldestWaitingSeconds,
    bool Backlogged, long Done, long Failed, long Retried, long Coalesced, double? P50Seconds, double? P95Seconds, double Utilisation);

/// <summary>
/// GitHub #322: the trigger consumer decides what an event means and hands each affected PR's work here, so a slow refresh no longer
/// holds the next message. One lane per PR runs its items one at a time, in order; lanes run in parallel up to
/// <c>Review:Triggers:RefreshConcurrency</c> (and <c>RefreshConcurrencyPerHost</c> for one code host), foreground work first. A
/// background item keeps the newest work per kind and all reasons in one waiting refresh per PR.
/// Each failed contribution is retried with backoff up to
/// <c>RefreshAttempts</c> tries, then counted failed (the polling fallback reconciles). The task an enqueue returns completes when
/// the work is done or given up; shutdown leaves it incomplete, so the consumer keeps the event's offset uncommitted and the restart
/// handles it again. The limits are read live.
/// </summary>
public sealed class ReviewRefreshQueue(IOptions<ReviewTriggerSettings> settings, TimeProvider time, ILogger<ReviewRefreshQueue> logger)
    : IDisposable
{
    private const int Samples = 256;

    private readonly object _sync = new();
    private readonly Dictionary<ReviewRefreshKey, Lane> _lanes = [];
    private readonly Dictionary<ReviewHost, int> _runningByHost = [];
    private readonly CancellationTokenSource _lifetime = new();
    private readonly double[] _durations = new double[Samples];
    private int _durationCount;
    private int _durationNext;
    private int _running;
    private long _done, _failed, _retried, _coalesced;
    private ITimer? _timer;

    /// <summary>
    /// Queues <paramref name="work"/> on <paramref name="key"/>'s lane. A foreground item goes ahead of the lane's waiting background
    /// items (behind its earlier foreground ones). A keyed background arrival replaces only its own kind of work.
    /// Returns when the work is done (or given up).
    /// </summary>
    public Task EnqueueAsync(ReviewRefreshKey key, ReviewRefreshPriority priority, string reason, string? coalesce,
        Func<CancellationToken, Task> work)
    {
        lock (_sync)
        {
            if (_lifetime.IsCancellationRequested)
                return new TaskCompletionSource().Task;
            if (!_lanes.TryGetValue(key, out var lane))
                _lanes[key] = lane = new Lane();
            var now = time.GetUtcNow();
            var part = new Contribution(coalesce, work, now);
            if (priority == ReviewRefreshPriority.Background && coalesce is not null && lane.Background is { } same)
            {
                var index = same.Parts.FindIndex(p => p.Kind == coalesce);
                if (index < 0)
                    same.Parts.Add(part);
                else
                    same.Parts[index] = part;
                same.Reasons.Add(reason);
                _coalesced++;
                Pump();
                return same.Done.Task;
            }

            var item = new Item(priority, now) { Parts = { part }, Reasons = { reason } };
            if (priority == ReviewRefreshPriority.Foreground)
            {
                var after = lane.Waiting.Last;
                while (after is not null && after.Value.Priority != ReviewRefreshPriority.Foreground)
                    after = after.Previous;
                if (after is null)
                    lane.Waiting.AddFirst(item);
                else
                    lane.Waiting.AddAfter(after, item);
            }
            else
            {
                lane.Waiting.AddLast(item);
            }

            Pump();
            return item.Done.Task;
        }
    }

    public ReviewRefreshQueueDto ToDto()
    {
        var current = settings.Value;
        var (limit, perHost) = Limits(current);
        lock (_sync)
        {
            var now = time.GetUtcNow();
            var waiting = _lanes.Values.SelectMany(lane => lane.Waiting).ToList();
            DateTimeOffset? oldest = waiting.Count == 0 ? null : waiting.Min(item => item.EnqueuedAt);
            var age = oldest is { } since ? (now - since).TotalSeconds : (double?)null;
            var sorted = _durations.Take(_durationCount).Order().ToArray();
            return new ReviewRefreshQueueDto(limit, perHost, _running, waiting.Count, _lanes.Count, oldest?.UtcDateTime, age,
                age is { } seconds && seconds > Math.Max(1, current.RefreshBacklogWarnSeconds),
                _done, _failed, _retried, _coalesced, Percentile(sorted, 0.50), Percentile(sorted, 0.95),
                limit == 0 ? 0 : (double)_running / limit);
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (!_lifetime.IsCancellationRequested)
                _lifetime.Cancel();
            _timer?.Dispose();
        }
    }

    private static (int Limit, int PerHost) Limits(ReviewTriggerSettings current)
    {
        var limit = Math.Max(1, current.RefreshConcurrency);
        return (limit, current.RefreshConcurrencyPerHost > 0 ? Math.Min(limit, current.RefreshConcurrencyPerHost) : limit);
    }

    private static double? Percentile(double[] sorted, double p) =>
        sorted.Length == 0 ? null : sorted[Math.Clamp((int)Math.Ceiling(p * sorted.Length) - 1, 0, sorted.Length - 1)];

    // Under _sync: start the best ready lanes up to the limits, and wake again when a backed-off item falls due.
    private void Pump()
    {
        if (_lifetime.IsCancellationRequested)
            return;
        var (limit, perHost) = Limits(settings.Value);
        var now = time.GetUtcNow();
        DateTimeOffset? nextDue = null;
        while (_running < limit)
        {
            KeyValuePair<ReviewRefreshKey, Lane>? best = null;
            foreach (var entry in _lanes)
            {
                if (entry.Value.Running || entry.Value.Waiting.First?.Value is not { } head)
                    continue;
                if (head.NotBefore > now)
                {
                    nextDue = nextDue is { } due && due <= head.NotBefore ? due : head.NotBefore;
                    continue;
                }
                if (_runningByHost.GetValueOrDefault(entry.Key.Host) >= perHost)
                    continue;
                if (best is not { } chosen || Before(head, chosen.Value.Waiting.First!.Value))
                    best = entry;
            }

            if (best is not { } next)
                break;
            var item = next.Value.Waiting.First!.Value;
            next.Value.Waiting.RemoveFirst();
            next.Value.Running = true;
            _running++;
            _runningByHost[next.Key.Host] = _runningByHost.GetValueOrDefault(next.Key.Host) + 1;
            // The worker does not inherit the enqueuer's ambient state (its receipt, its attribution): the work sets its own.
            using (ExecutionContext.SuppressFlow())
                _ = Task.Run(() => RunAsync(next.Key, next.Value, item));
        }

        if (nextDue is { } wake)
        {
            _timer ??= time.CreateTimer(_ =>
            {
                lock (_sync)
                    Pump();
            }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            var delay = wake - now;
            _timer.Change(delay > TimeSpan.Zero ? delay : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        }
    }

    private static bool Before(Item a, Item b) =>
        a.Priority != b.Priority ? a.Priority < b.Priority : a.EnqueuedAt < b.EnqueuedAt;

    private async Task RunAsync(ReviewRefreshKey key, Lane lane, Item item)
    {
        var started = time.GetTimestamp();
        // Only this worker owns the removed item. A new arrival can only change its successor.
        var unfinished = new List<(Contribution Part, Exception? Failure, DateTimeOffset FailedAt)>();
        foreach (var part in item.Parts)
        {
            if (part.NotBefore > time.GetUtcNow())
            {
                unfinished.Add((part, null, default));
                continue;
            }
            try
            {
                await part.Work(_lifetime.Token);
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
            {
                // Shutdown leaves the receipt unfinished for replay.
                lock (_sync)
                    Finish(key, lane);
                return;
            }
            catch (Exception ex)
            {
                unfinished.Add((part, ex, time.GetUtcNow()));
            }
        }

        var seconds = time.GetElapsedTime(started).TotalSeconds;
        lock (_sync)
        {
            Finish(key, lane);
            _durations[_durationNext] = seconds;
            _durationNext = (_durationNext + 1) % Samples;
            _durationCount = Math.Min(Samples, _durationCount + 1);
            var newer = item.Mergeable ? lane.Background : null;
            var covered = false;
            item.Parts.Clear();
            foreach (var (part, failure, failedAt) in unfinished)
            {
                if (newer?.Parts.Any(p => p.Kind == part.Kind) == true)
                {
                    covered = true; // Even on its last try, this kind follows its waiting replacement.
                    continue;
                }
                if (failure is not null)
                {
                    if (++part.Attempts >= Math.Max(1, settings.Value.RefreshAttempts))
                    {
                        item.Failed = true;
                        logger.LogWarning(failure, "Review refresh for {Repo}#{Pr} failed after {Attempts} tries; the polling fallback reconciles it.",
                            key.RepositoryId, key.Pr, part.Attempts);
                        continue;
                    }
                    var backoff = TimeSpan.FromSeconds(Math.Min(300, 5 * Math.Pow(6, part.Attempts - 1)));
                    part.NotBefore = failedAt + backoff;
                    _retried++;
                    logger.LogWarning(failure, "Review refresh for {Repo}#{Pr} failed (try {Attempt}); retrying in {Seconds}s.",
                        key.RepositoryId, key.Pr, part.Attempts, backoff.TotalSeconds);
                }
                item.Parts.Add(part);
            }

            if (newer is not null && (covered || item.Parts.Count > 0))
            {
                newer.Parts.AddRange(item.Parts);
                newer.Reasons.UnionWith(item.Reasons);
                newer.Failed |= item.Failed;
                _ = newer.Done.Task.ContinueWith(static (_, done) => ((TaskCompletionSource)done!).TrySetResult(),
                    item.Done, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
            else if (item.Parts.Count > 0)
            {
                if (item.Priority == ReviewRefreshPriority.Foreground)
                    lane.Waiting.AddFirst(item);
                else
                    lane.Waiting.AddLast(item);
                _lanes[key] = lane;
            }
            else
            {
                if (item.Failed)
                    _failed++;
                else
                    _done++;
                item.Done.TrySetResult();
            }

            Pump();
        }
    }

    // Under _sync.
    private void Finish(ReviewRefreshKey key, Lane lane)
    {
        lane.Running = false;
        _running--;
        _runningByHost[key.Host] = _runningByHost.GetValueOrDefault(key.Host) - 1;
        if (lane.Waiting.Count == 0)
            _lanes.Remove(key);
    }

    private sealed class Lane
    {
        public LinkedList<Item> Waiting { get; } = new();
        public Item? Background => Waiting.LastOrDefault(i => i.Mergeable);
        public bool Running { get; set; }
    }

    private sealed class Contribution(string? kind, Func<CancellationToken, Task> work, DateTimeOffset ready)
    {
        public string? Kind { get; } = kind;
        public Func<CancellationToken, Task> Work { get; } = work;
        public DateTimeOffset NotBefore { get; set; } = ready;
        public int Attempts { get; set; }
    }

    private sealed class Item(ReviewRefreshPriority priority, DateTimeOffset enqueuedAt)
    {
        public ReviewRefreshPriority Priority { get; } = priority;
        public DateTimeOffset EnqueuedAt { get; } = enqueuedAt;
        public List<Contribution> Parts { get; } = [];
        public bool Mergeable => Priority == ReviewRefreshPriority.Background && Parts[0].Kind is not null;
        public DateTimeOffset NotBefore => Parts.Min(p => p.NotBefore);
        public bool Failed { get; set; }
        public HashSet<string> Reasons { get; } = new(StringComparer.Ordinal);
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}

/// <summary>
/// GitHub #322: the work one consumed event handed to the refresh workers. The Kafka consumer opens one around each event and
/// commits the event's offset once its work is done; with no receipt (a direct call, a test) the poller handles the event inline.
/// </summary>
public sealed class ReviewTriggerReceipt
{
    private static readonly AsyncLocal<ReviewTriggerReceipt?> Ambient = new();
    private readonly List<Task> _work = [];

    public static ReviewTriggerReceipt? Current => Ambient.Value;

    public IDisposable Enter()
    {
        var previous = Ambient.Value;
        Ambient.Value = this;
        return new Restore(previous);
    }

    public void Add(Task work)
    {
        lock (_work)
            _work.Add(work);
    }

    /// <summary>Completes when every item the event handed over is done (at once when it handed over none).</summary>
    public Task Completion
    {
        get
        {
            lock (_work)
                return _work.Count == 0 ? Task.CompletedTask : Task.WhenAll(_work);
        }
    }

    private sealed class Restore(ReviewTriggerReceipt? previous) : IDisposable
    {
        public void Dispose() => Ambient.Value = previous;
    }
}
