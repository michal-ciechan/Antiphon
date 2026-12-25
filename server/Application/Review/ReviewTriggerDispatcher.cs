using System.Collections.Concurrent;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// The trigger source's state (GitHub #100), for <c>GET /api/review-triggers</c>. GitHub #322: <c>Lag</c> is the consumer's (messages not
/// yet read); <c>Refresh</c> is the work it handed to the refresh workers, apart from it.
/// </summary>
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
    int Unrecognised, int FallbackPolls, int Missed, int Late, ReviewRefreshQueueDto? Refresh = null,
    DateTime? LastMessageProducedAt = null);

/// <summary>
/// GitHub #100: the Kafka trigger source's health, shared with the poller. Healthy means the consumer is running, has a
/// partition assignment, has consumed (or found nothing) within the last two minutes, has had no broker error since the
/// last message it consumed (CARD-2213: an unreachable broker or a SASL/TLS failure reaches only the error handler while
/// every empty <c>Consume</c> still beats), and is not lagging past <c>MaxLagSecondsBeforePollingFallback</c>. While
/// healthy, polling slows to <c>PollingWhenHealthySeconds</c>.
/// </summary>
public sealed class ReviewTriggerHealth(IOptions<ReviewTriggerSettings> settings, IOptions<ReviewPollingSettings> polling, TimeProvider time,
    ReviewRefreshQueue? refreshes = null)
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

    /// <summary>CARD-2493: the trigger source's clock; the consumer waits on it between settings checks and reconnects.</summary>
    internal TimeProvider Clock => time;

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
        var key = action is { EventType: "pull_request", Action: "review_requested" } ? "pull_request/review_requested" : action.EventType;
        map.AddOrUpdate(key, 1, (_, n) => n + 1);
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
        (int)PollingInterval.TotalSeconds, _unrecognised, _fallbackPolls, _missed, _late, refreshes?.ToDto(), LastMessageTimestamp);

    /// <summary>GitHub #321: the refresh workers this health reports, for the meter.</summary>
    internal ReviewRefreshQueue? Refreshes => refreshes;
}

public sealed record ReviewTriggerRoute(ReviewPollingRepo Repo, string RepositoryId, bool Enrolled, IReadOnlyList<ReviewTrackedPr> Tracked)
{
    /// <summary>CARD-2575: a push to the default branch that may have changed CODEOWNERS (the stored copy was dropped when it was routed).</summary>
    public bool CodeOwnersChanged { get; init; }
}

public interface IReviewTriggerActions
{
    void MembershipChanged(ReviewWebhookEvent evt) { }
    Task<ReviewTriggerRoute?> RouteAsync(ReviewTriggerAction action, ReviewWebhookEvent? evt, CancellationToken ct);
    Task ApplyAsync(ReviewTriggerRoute route, ReviewTriggerAction action, ReviewWebhookEvent? evt, CancellationToken ct);
    Task<ReviewPollingRepoPassDto> PollFallbackAsync(ReviewPollingRepo repo, CancellationToken ct);
    Task PollAllAsync(CancellationToken ct);

    /// <summary>GitHub #351: the handles a PR comment on the action's repository addresses the bot by.</summary>
    Task<IReadOnlyList<string>> MentionHandlesAsync(ReviewTriggerAction action, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<string>>([]);
}

public sealed class ReviewTriggerDispatcher(IReviewTriggerActions actions, ReviewTriggerHealth health,
    ILogger<ReviewTriggerDispatcher> logger, ReviewTriggerLedger? ledger = null, ReviewTriggerCoverage? coverage = null,
    IScheduleEventSink? scheduleEvents = null, TimeProvider? time = null, ReviewPrStates? prStates = null)
{
    private const int MaxRemembered = 10_000;
    private sealed class Delivery
    {
        public Task Completion { get; set; } = Task.CompletedTask;
    }

    private readonly ConcurrentDictionary<string, Delivery> _seen = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<KeyValuePair<string, Delivery>> _order = new();

    internal async Task DecodeFailedAsync(string reason, ReviewWebhookEvent? partial, CancellationToken ct)
    {
        health.DecodeFailed(reason);
        // A missing type can leave the configured payload and repository readable.
        var mapped = partial is not null && reason == "no event type in the message"
            ? ReviewWebhookEvents.Map(partial, "") : null;
        var action = new ReviewTriggerAction(ReviewTriggerKind.Unrecognised, partial?.EventType ?? "undecodable",
            mapped?.Repo, mapped?.RepositoryId, mapped?.PrNumber, null, reason, "", partial?.Action, partial?.DeliveryId);
        var route = await actions.RouteAsync(action, partial, ct);
        await UnrecognisedAsync(action, partial, route is { Enrolled: true } ? route.Repo : null, ct);
    }

    /// <summary>Whether the action was applied (false when ignored, filtered, a duplicate, or failed).</summary>
    public async Task<bool> HandleAsync(ReviewTriggerAction action, CancellationToken ct, ReviewWebhookEvent? evt = null)
    {
        using var attribution = CodeHostCallContext.Trigger(action);
        var delivery = new Delivery();
        var prior = _seen.GetOrAdd(action.DedupeKey, delivery);
        if (prior != delivery)
        {
            // Reassignment can replay a delivery while this process still owns its workers.
            if (!prior.Completion.IsCompleted)
                ReviewTriggerReceipt.Current?.Add(prior.Completion);
            health.Count(action with { Kind = ReviewTriggerKind.Ignore }, null);
            return false;
        }

        var entry = KeyValuePair.Create(action.DedupeKey, delivery);
        _order.Enqueue(entry);
        while (_order.Count > MaxRemembered && _order.TryDequeue(out var old))
            _seen.TryRemove(old);

        try
        {
            // GitHub #321: time the routing decision and ledger write through handoff to the refresh workers.
            var clock = time ?? TimeProvider.System;
            var started = clock.GetTimestamp();

            // GitHub #185: a pull request's new push is a schedule event too (enrolled for review or not).
            RaisePrPushed(action, evt);
            // GitHub #351: a PR comment that addresses the bot by name is a command, so it routes on an unenrolled repo like one.
            if (evt is not null && ReviewWebhookEvents.MayMention(action, evt))
                action = ReviewWebhookEvents.AsMention(action, evt, await actions.MentionHandlesAsync(action, ct));
            if (action.Kind == ReviewTriggerKind.TeamMembershipChanged && evt is not null)
            {
                actions.MembershipChanged(evt);
                health.Count(action, true);
                return true;
            }
            var route = await actions.RouteAsync(action, evt, ct);
            if (route is null && (action.Repo is not null || action.RepositoryId is not null))
            {
                health.Count(action with { Kind = ReviewTriggerKind.Ignore, EventType = action.Request is null ? "not-enrolled" : action.EventType }, null);
                return false;
            }

            if (action.Kind == ReviewTriggerKind.Unrecognised)
            {
                await UnrecognisedAsync(action, evt, route is { Enrolled: true } ? route.Repo : null, ct);
                return false;
            }

            if (action.Kind == ReviewTriggerKind.Ignore || route is null)
            {
                health.Count(action, null);
                return false;
            }

            if (evt is not null && ledger is not null)
                await ledger.EventAsync(route.Repo.Repo, evt, action, ct, route.Repo.RequireLabel);
            // GitHub #324: the event's payload updates the tracked pull requests' state, with no API call.
            if (evt is not null && prStates is not null)
                await prStates.RecordEventAsync(route.RepositoryId, evt, ct);

            await actions.ApplyAsync(route, action, evt, ct);
            // The consume loop awaits this handoff before dispatching again. Cache only the completion.
            if (ReviewTriggerReceipt.Current is { } receipt)
                delivery.Completion = receipt.Completion;
            var elapsed = clock.GetElapsedTime(started);
            ReviewTriggerMetrics.HandleDuration.Record(elapsed.TotalSeconds, new KeyValuePair<string, object?>("event", action.EventType));
            logger.Log(elapsed > TimeSpan.FromSeconds(1) ? LogLevel.Information : LogLevel.Debug,
                "Review trigger {EventType} for {Repo} handled in {Milliseconds} ms ({Tracked} tracked runs)",
                action.EventType, route.Repo.Repo, (long)elapsed.TotalMilliseconds, route.Tracked.Count);
            health.Count(action, true);
            return true;
        }
        catch (Exception ex)
        {
            _seen.TryRemove(entry);
            if (ex is OperationCanceledException)
                throw;
            // Polling reconciles ordinary failed hints.
            health.Count(action, false);
            logger.LogWarning(ex, "Review trigger {EventType} for {Repo} failed: {Reason}", action.EventType, action.Repo, action.Reason);
            return false;
        }
    }

    private void RaisePrPushed(ReviewTriggerAction action, ReviewWebhookEvent? evt)
    {
        if (scheduleEvents is null || action.EventType != "pull_request" || action.Action != "synchronize"
            || action.PrNumber is not int pr || string.IsNullOrWhiteSpace(action.Repo))
            return;
        var head = evt is null ? null : ReviewWebhookEvents.Str(evt.Payload, "pull_request", "head", "sha");
        scheduleEvents.Raise(new ScheduleEvent(ScheduleTriggerEvent.PrPushed, $"{action.Repo}#{pr}", new Dictionary<string, string?>
        {
            ["pr.repo"] = action.Repo,
            ["pr.number"] = pr.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["pr.head"] = head,
        }, (time ?? TimeProvider.System).GetUtcNow().UtcDateTime));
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

public sealed class ReviewTriggerActions(ReviewPoller poller, ReviewTriggerSnapshot snapshot,
    IOptions<ReviewCodeHostSettings> codeHosts, ITeamSyncTrigger? teamSync = null) : IReviewTriggerActions
{
    public async Task<ReviewTriggerRoute?> RouteAsync(ReviewTriggerAction action, ReviewWebhookEvent? evt, CancellationToken ct)
    {
        if (action.RepositoryId is not > 0)
        {
            // A malformed event can still produce coverage and fallback for a known enrolled repo.
            if (action.Kind != ReviewTriggerKind.Unrecognised || action.Repo is not { } repo)
                return null;
            var fallback = snapshot.FindByName(await snapshot.GetAsync(ct), ReviewHost.GitHub, repo);
            return fallback is { Enrolled: true }
                ? new(new ReviewPollingRepo { Repo = fallback.FullName }, fallback.RepositoryId, true, []) : null;
        }

        var current = await snapshot.GetAsync(ct);
        var hosts = codeHosts.Value;
        var hostId = hosts.FindRepo(action.Repo ?? "")?.Host ?? ReviewCodeHostSettings.DefaultGitHubHostId;
        var url = hosts.Hosts.GetValueOrDefault(hostId)?.BaseUrl;
        var issuer = new Uri((string.IsNullOrWhiteSpace(url) ? "https://api.github.com" : url).TrimEnd('/') + "/");
        var id = new CodeHostRepositoryIdentity(issuer, action.RepositoryId.Value).Key;
        if (evt is { Redacted: false } && action.Kind != ReviewTriggerKind.Unrecognised && action.Repo is { } observedName)
        {
            var owner = ReviewWebhookEvents.Str(evt.Payload, "repository", "owner", "login") ?? ReviewTriggerSnapshot.Owner(observedName);
            current = await snapshot.ObserveMetadataAsync(current, new(ReviewHost.GitHub, id, observedName, owner, false,
                Metadata: ReviewWebhookEvents.Metadata(evt)), ct);
        }
        var tracked = current.RelevantRuns(id, action.PrNumber, action.Branch, action.HeadSha);
        var enrolled = snapshot.IsEventEnrolled(current, id);
        var name = tracked.FirstOrDefault()?.Repo ?? current.ById(id)?.FullName ?? snapshot.ConfiguredName(id) ?? action.Repo;
        // CARD-2575: decided once per push, before the route filter, so an unrouted repo's copy goes too.
        var codeOwnersChanged = action is { EventType: "push", Kind: ReviewTriggerKind.BaseMoved } && evt is { Redacted: false }
            && action.Branch == ReviewWebhookEvents.Str(evt.Payload, "repository", "default_branch")
            && await snapshot.CodeOwnersChangedAsync(current, id, name, evt.Payload, ct);
        if (codeOwnersChanged)
            await snapshot.InvalidateOwnerFilesAsync(id, ct);
        var command = action.Kind == ReviewTriggerKind.Command
            && snapshot.CommandsOnUnenrolledRepos(current);

        if (enrolled || tracked.Count > 0 || command || action.Kind == ReviewTriggerKind.RepositoryMetadataChanged
            || action.Kind == ReviewTriggerKind.BaseMoved && current.HasTrackedRuns(id))
        {
            if (name is null)
                return null;
            var repo = new ReviewPollingRepo { Repo = name };
            if (action.Request is { } request && !await poller.IsReviewTargetAsync(repo, id, request.Reviewer, ct))
                return null;
            return new(repo, id, enrolled, tracked) { CodeOwnersChanged = codeOwnersChanged };
        }

        if (action.Repo is { } seen)
            snapshot.ObserveSeen(id, seen, evt is null ? null : ReviewWebhookEvents.Str(evt.Payload, "repository", "owner", "login"),
                action.PrNumber is not null && (action.EventType.StartsWith("pull_request", StringComparison.Ordinal) || action.EventType == "issue_comment"));
        return null;
    }

    public void MembershipChanged(ReviewWebhookEvent evt)
    {
        snapshot.MembershipChanged(evt);
        // GitHub #235: membership webhooks keep the synced teams current between the daily syncs.
        teamSync?.RequestSync();
    }

    public async Task ApplyAsync(ReviewTriggerRoute route, ReviewTriggerAction action, ReviewWebhookEvent? evt, CancellationToken ct)
    {
        if (action.Kind == ReviewTriggerKind.RepositoryMetadataChanged)
            return;
        if (action.EventType == "push" && evt is not null)
        {
            if (action.Branch is { } branch && ReviewWebhookEvents.TouchesAntiphon(evt.Payload))
                await snapshot.RefreshRepoFileAsync(await snapshot.GetAsync(ct), route.Repo, route.RepositoryId, ct, branch);
            await snapshot.RefreshLayerTeamAsync(route, ct);
        }
        await poller.ApplyEventAsync(route, action, evt, ct);
    }

    public Task<ReviewPollingRepoPassDto> PollFallbackAsync(ReviewPollingRepo repo, CancellationToken ct) =>
        poller.PollRepositoryAsync(repo, "fallback", ct);

    public Task PollAllAsync(CancellationToken ct) => poller.PollOnceAsync("catch-up", ct);

    public Task<IReadOnlyList<string>> MentionHandlesAsync(ReviewTriggerAction action, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(action.Repo))
            return Task.FromResult<IReadOnlyList<string>>([]);
        return poller.MentionHandlesAsync(new ReviewPollingRepo { Repo = action.Repo }, ct);
    }
}
