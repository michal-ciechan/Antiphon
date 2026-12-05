using System.Collections.Concurrent;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>The trigger source's state (GitHub #100), for <c>GET /api/review-triggers</c>.</summary>
public sealed record ReviewTriggerStatusDto(
    bool Enabled,
    bool Healthy,
    string State,
    DateTime? LastMessageAt,
    DateTime? LastConsumeAt,
    long Lag,
    string? LastError,
    int DecodeFailures,
    IReadOnlyDictionary<int, long> PartitionLag,
    DateTime? LastCatchUpAt,
    string? LastCatchUpReason,
    IReadOnlyDictionary<string, int> Handled,
    IReadOnlyDictionary<string, int> Ignored,
    IReadOnlyDictionary<string, int> Failed,
    int PollingIntervalSeconds,
    int Unrecognised, int FallbackPolls, int Missed, int Late);

/// <summary>
/// GitHub #100: the Kafka trigger source's health, shared with the poller. Healthy means the consumer is running, has a
/// partition assignment, has consumed (or found nothing) within the last two minutes, has had no broker error since the
/// last message it consumed (CARD-2213: an unreachable broker or a SASL/TLS failure reaches only the error handler while
/// every empty <c>Consume</c> still beats), and is not lagging past <c>MaxLagSecondsBeforePollingFallback</c>. While
/// healthy, polling slows to <c>PollingWhenHealthySeconds</c>.
/// </summary>
public sealed class ReviewTriggerHealth(IOptions<ReviewTriggerSettings> settings, IOptions<ReviewPollingSettings> polling, TimeProvider time)
{
    private static readonly TimeSpan Heartbeat = TimeSpan.FromMinutes(2);

    private readonly ConcurrentDictionary<string, int> _handled = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _ignored = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _failed = new(StringComparer.Ordinal);
    private int _decodeFailures;
    private int _unrecognised, _fallbackPolls, _missed, _late;
    private long _generation;

    private long _startedAtTicks;
    public DateTimeOffset? StartedAt => Volatile.Read(ref _startedAtTicks) is var ticks && ticks != 0
        ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;
    internal long Generation => Volatile.Read(ref _generation);

    internal void CountCoverage(string kind)
    {
        switch (kind)
        {
            case "unrecognised": Interlocked.Increment(ref _unrecognised); break;
            case "fallback_poll": Interlocked.Increment(ref _fallbackPolls); break;
            case "missed": Interlocked.Increment(ref _missed); break;
            case "late": Interlocked.Increment(ref _late); break;
        }
    }

    public DateTime? LastMessageAt { get; private set; }
    public DateTime? LastMessageTimestamp { get; private set; }
    public DateTime? LastConsumeAt { get; private set; }
    public long Lag { get; private set; }
    public string? LastError { get; private set; }

    /// <summary>CARD-2213: when the broker last reported an error (connection, authentication, TLS).</summary>
    public DateTime? LastErrorAt { get; private set; }

    /// <summary>CARD-2213: when the consumer last consumed a message, with or without a timestamp.</summary>
    public DateTime? LastConsumedAt { get; private set; }

    /// <summary>CARD-2213: the partitions the consumer holds; none means no events can arrive.</summary>
    public int AssignedPartitions { get; private set; }
    public bool Running { get; private set; }
    public DateTime? LastCatchUpAt { get; private set; }
    public string? LastCatchUpReason { get; private set; }
    private readonly ConcurrentDictionary<int, long> _partitionLag = new();

    /// <summary>GitHub #100: messages waiting per assigned partition; the total is <see cref="Lag"/>.</summary>
    public void PartitionLag(IReadOnlyDictionary<int, long> lag)
    {
        _partitionLag.Clear();
        foreach (var (partition, waiting) in lag)
            _partitionLag[partition] = waiting;
    }

    /// <summary>GitHub #100: a full poll pass ran because events may have been lost (an offset aged out of retention).</summary>
    public void CaughtUp(string reason) => (LastCatchUpAt, LastCatchUpReason) = (Now, reason);

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    public void Started()
    {
        Volatile.Write(ref _startedAtTicks, time.GetUtcNow().UtcTicks);
        Interlocked.Increment(ref _generation);
        (Running, AssignedPartitions) = (true, 0);
    }
    public void Stopped(string? error) => (Running, AssignedPartitions, LastError) = (false, 0, error ?? LastError);
    public void Error(string error) => (LastError, LastErrorAt) = (error, Now);

    /// <summary>CARD-2213: the consumer's current partition assignment count.</summary>
    public void Assignment(int partitions) => AssignedPartitions = partitions;

    public void Consumed(DateTime? messageTimestamp, long lag)
    {
        LastConsumeAt = Now;
        LastConsumedAt = Now;
        Lag = lag;
        (LastMessageAt, LastMessageTimestamp, LastError) = (Now, messageTimestamp, null);
    }

    public void Idle(long lag) => (LastConsumeAt, Lag) = (Now, lag);

    public void DecodeFailed(string error)
    {
        Interlocked.Increment(ref _decodeFailures);
        LastError = $"decode: {error}";
    }

    public void Count(ReviewTriggerAction action, bool? ok)
    {
        var map = action.Kind == ReviewTriggerKind.Ignore ? _ignored : ok == false ? _failed : _handled;
        map.AddOrUpdate(action.EventType, 1, (_, n) => n + 1);
    }

    public bool Healthy
    {
        get
        {
            var kafka = settings.Value.Kafka;
            if (!kafka.Enabled || !Running || AssignedPartitions <= 0 || LastConsumeAt is not { } seen || Now - seen > Heartbeat)
                return false;
            if (LastErrorAt is { } failed && (LastConsumedAt is not { } consumed || failed >= consumed))
                return false;
            return Lag == 0 || LastMessageTimestamp is not { } newest || (Now - newest).TotalSeconds <= kafka.MaxLagSecondsBeforePollingFallback;
        }
    }

    /// <summary>How long the poller waits between passes: its interval, or the slow reconciliation while events flow.</summary>
    public TimeSpan PollingInterval
    {
        get
        {
            var normal = polling.Value.Interval;
            return Healthy ? TimeSpan.FromSeconds(Math.Max(normal.TotalSeconds, settings.Value.Kafka.PollingWhenHealthySeconds)) : normal;
        }
    }

    public ReviewTriggerStatusDto ToDto() => new(settings.Value.Kafka.Enabled, Healthy,
        !settings.Value.Kafka.Enabled ? "off" : !Running ? "stopped" : Healthy ? "healthy" : "unhealthy",
        LastMessageAt, LastConsumeAt, Lag, LastError, _decodeFailures, new Dictionary<int, long>(_partitionLag), LastCatchUpAt, LastCatchUpReason,
        new Dictionary<string, int>(_handled), new Dictionary<string, int>(_ignored), new Dictionary<string, int>(_failed),
        (int)PollingInterval.TotalSeconds, _unrecognised, _fallbackPolls, _missed, _late);
}

/// <summary>What the dispatcher does for an action (GitHub #100); the production one drives the poller and Refresh.</summary>
public interface IReviewTriggerActions
{
    /// <summary>The configured polling repo the event is for, or null when it is not allowlisted.</summary>
    ReviewPollingRepo? Allowlisted(string? fullName, long? repositoryId);

    Task PollRepositoryAsync(ReviewPollingRepo repo, CancellationToken ct);
    Task<ReviewPollingRepoPassDto> PollFallbackAsync(ReviewPollingRepo repo, CancellationToken ct);
    Task<int> RefreshPullRequestAsync(ReviewPollingRepo repo, int prNumber, CancellationToken ct);
    Task<int> BaseMovedAsync(ReviewPollingRepo repo, string branch, CancellationToken ct);

    /// <summary>A pass over every configured repository, to catch up after events may have been lost.</summary>
    Task PollAllAsync(CancellationToken ct);
}

/// <summary>
/// GitHub #100: applies trigger actions. The repo allowlist (<c>Review:Polling:Repos</c>, by name or repository id) is
/// checked before any code host call. A delivery seen recently is skipped; every action is idempotent anyway, because it
/// re-reads the code host and comment commands keep the poller's claim rows.
/// </summary>
public sealed class ReviewTriggerDispatcher(IReviewTriggerActions actions, ReviewTriggerHealth health,
    ILogger<ReviewTriggerDispatcher> logger, ReviewTriggerLedger? ledger = null, ReviewTriggerCoverage? coverage = null)
{
    private const int MaxRemembered = 10_000;
    private readonly ConcurrentDictionary<string, byte> _seen = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _order = new();

    internal Task DecodeFailedAsync(string reason, ReviewWebhookEvent? partial, CancellationToken ct)
    {
        health.DecodeFailed(reason);
        // A missing type can leave the configured payload and repository readable.
        var mapped = partial is not null && reason == "no event type in the message"
            ? ReviewWebhookEvents.Map(partial, "") : null;
        var action = new ReviewTriggerAction(ReviewTriggerKind.Unrecognised, partial?.EventType ?? "undecodable",
            mapped?.Repo, mapped?.RepositoryId, mapped?.PrNumber, null, reason, "", partial?.Action, partial?.DeliveryId);
        return UnrecognisedAsync(action, partial, actions.Allowlisted(action.Repo, action.RepositoryId), ct);
    }

    /// <summary>Whether the action was applied (false when ignored, filtered, a duplicate, or failed).</summary>
    public async Task<bool> HandleAsync(ReviewTriggerAction action, CancellationToken ct, ReviewWebhookEvent? evt = null)
    {
        var repo = actions.Allowlisted(action.Repo, action.RepositoryId);
        if (action.Kind == ReviewTriggerKind.Unrecognised)
        {
            var outsideScope = repo is null && (action.Repo is not null || action.RepositoryId is not null);
            if (outsideScope || (action.DeliveryId is not null && !Remember(action.DedupeKey)))
            {
                health.Count(action with { Kind = ReviewTriggerKind.Ignore }, null);
                return false;
            }
            await UnrecognisedAsync(action, evt, repo, ct);
            return false;
        }

        if (action.Kind == ReviewTriggerKind.Ignore)
        {
            health.Count(action, null);
            return false;
        }

        if (repo is null)
        {
            health.Count(action with { Kind = ReviewTriggerKind.Ignore }, null);
            return false;
        }

        if (!Remember(action.DedupeKey))
        {
            health.Count(action with { Kind = ReviewTriggerKind.Ignore }, null);
            return false;
        }

        if (evt is not null && ledger is not null)
            await ledger.EventAsync(repo.Repo.Trim(), evt, action, ct, repo.RequireLabel);

        try
        {
            switch (action.Kind)
            {
                case ReviewTriggerKind.PollRepository:
                    await actions.PollRepositoryAsync(repo, ct);
                    break;
                case ReviewTriggerKind.RefreshPullRequest when action.PrNumber is { } pr:
                    // A PR with no run yet is new to Antiphon: the poll pass decides whether it gets one.
                    if (await actions.RefreshPullRequestAsync(repo, pr, ct) == 0)
                        await actions.PollRepositoryAsync(repo, ct);
                    break;
                case ReviewTriggerKind.BaseMoved when action.Branch is { } branch:
                    await actions.BaseMovedAsync(repo, branch, ct);
                    break;
            }

            health.Count(action, true);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The polling fallback reconciles; a failed hint is counted, not retried here.
            _seen.TryRemove(action.DedupeKey, out _);
            health.Count(action, false);
            logger.LogWarning(ex, "Review trigger {EventType} for {Repo} failed: {Reason}", action.EventType, action.Repo, action.Reason);
            return false;
        }
    }

    private bool Remember(string key)
    {
        if (!_seen.TryAdd(key, 0))
            return false;
        _order.Enqueue(key);
        while (_order.Count > MaxRemembered && _order.TryDequeue(out var old))
            _seen.TryRemove(old, out _);
        return true;
    }

    private async Task UnrecognisedAsync(ReviewTriggerAction action, ReviewWebhookEvent? evt, ReviewPollingRepo? repo, CancellationToken ct)
    {
        if (coverage is null)
        {
            health.CountCoverage("unrecognised");
            return;
        }
        var name = repo?.Repo.Trim() ?? action.Repo;
        await coverage.RecordAsync(coverage.Note("unrecognised", action.EventType, action.Action, name, action.PrNumber,
            action.Reason, action.DeliveryId, new
            {
                repositoryId = action.RepositoryId,
                shape = evt is null || evt.Payload.ValueKind == System.Text.Json.JsonValueKind.Undefined
                    ? null : ReviewTriggerCoverage.Shape(evt.Payload),
            }), ct);

        if (repo is null || ledger?.TryStartFallback(repo.Repo.Trim()) != true)
            return;
        var result = await actions.PollFallbackAsync(repo, ct);
        await coverage.RecordAsync(coverage.Note("fallback_poll", action.EventType, action.Action, name, action.PrNumber,
            action.Reason, action.DeliveryId, new
            {
                changed = result.RunsStarted + result.RunsRefreshed + result.CommandsHandled > 0,
                succeeded = result.Error is null,
            }), ct);
    }
}

/// <summary>GitHub #100: the production trigger actions: the poller for a repository pass, Refresh for runs.</summary>
public sealed class ReviewTriggerActions(IServiceScopeFactory scopes, ReviewPoller poller, IOptions<ReviewPollingSettings> polling,
    ReviewTriggerLedger ledger) : IReviewTriggerActions
{
    public ReviewPollingRepo? Allowlisted(string? fullName, long? repositoryId) =>
        ReviewPollingState.ConfiguredRepositories(polling.Value).Where(r => r.Host == ReviewHost.GitHub).FirstOrDefault(r =>
            (fullName is not null && string.Equals(r.Repo.Trim(), fullName, StringComparison.OrdinalIgnoreCase))
            || (repositoryId is { } id && poller.KnownRepositoryId(r) == id));

    public Task PollRepositoryAsync(ReviewPollingRepo repo, CancellationToken ct) => poller.PollRepositoryAsync(repo, "event", ct);

    public Task<ReviewPollingRepoPassDto> PollFallbackAsync(ReviewPollingRepo repo, CancellationToken ct) =>
        poller.PollRepositoryAsync(repo, "fallback", ct);

    public Task PollAllAsync(CancellationToken ct) => poller.PollOnceAsync("catch-up", ct);

    public Task<int> RefreshPullRequestAsync(ReviewPollingRepo repo, int prNumber, CancellationToken ct) =>
        RefreshAsync(repo, r => r.Subject.PrNumber == prNumber, ct);

    public Task<int> BaseMovedAsync(ReviewPollingRepo repo, string branch, CancellationToken ct) =>
        RefreshAsync(repo, r => r.Subject.BaseRef == branch, ct);

    private async Task<int> RefreshAsync(ReviewPollingRepo repo, System.Linq.Expressions.Expression<Func<Domain.Entities.ReviewRun, bool>> which,
        CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var name = repo.Repo.Trim();
        var ids = await db.ReviewRuns.AsNoTracking()
            .Where(r => r.Subject.Repo == name && !r.DryRun && r.Status != ReviewRunStatus.Closed && r.Status != ReviewRunStatus.Merged)
            .Where(which)
            .Select(r => r.Id)
            .ToListAsync(ct);
        foreach (var id in ids)
        {
            await using var runScope = scopes.CreateAsyncScope();
            var service = ActivatorUtilities.CreateInstance<ReviewService>(runScope.ServiceProvider, new ReviewViewer(ReviewPoller.PollerActor, null, []));
            await service.RefreshAsync(id, null, ct, (pr, started, _) =>
            {
                if (pr.Number is { } number)
                    ledger.RecordSync(name, number, new DateTimeOffset(started));
            });
        }

        return ids.Count;
    }
}
