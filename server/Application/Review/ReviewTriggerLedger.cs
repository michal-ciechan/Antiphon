using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

internal enum ReviewTriggerChange { Open, Head, Close, Command, Threads, ReviewRequest }

/// <summary>Recent stream evidence and outstanding reconciliation observations, bounded per configured repository.</summary>
public sealed class ReviewTriggerLedger(
    IOptions<ReviewTriggerSettings> settings, ReviewTriggerHealth health, ReviewTriggerCoverage coverage, TimeProvider time)
{
    private const int Capacity = 2048;
    private readonly object _gate = new();
    private readonly Dictionary<string, RepositoryLedger> _repos = new(StringComparer.OrdinalIgnoreCase);
    private long _generation;

    private sealed record Key(int Pr, ReviewTriggerChange Change, string? Value);
    private sealed record Evidence(Key Key, DateTimeOffset At);
    private sealed record StreamState(bool Healthy, long Lag, DateTime? LastMessageAt, int AssignedPartitions,
        IReadOnlyDictionary<int, long> PartitionLag);
    private sealed record Pending(string Repo, Key Key, string? Value, DateTimeOffset Observed, DateTimeOffset? Changed,
        DateTimeOffset? Since, DateTimeOffset Deadline, StreamState Stream);
    private sealed class RepositoryLedger
    {
        public List<Evidence> Events { get; } = [];
        public List<Pending> Pending { get; } = [];
        public Dictionary<int, DateTimeOffset> Syncs { get; } = [];
        public DateTimeOffset? LastFallback { get; set; }
    }

    private bool Enabled => settings.Value.Kafka.Enabled && health.StartedAt is not null;

    private RepositoryLedger For(string repo)
    {
        if (!_repos.TryGetValue(repo, out var ledger))
            _repos.Add(repo, ledger = new RepositoryLedger());
        return ledger;
    }

    private void ResetIfRestarted()
    {
        if (_generation == health.Generation)
            return;
        foreach (var repo in _repos.Values)
        {
            repo.Events.Clear();
            repo.Syncs.Clear();
        }
        _generation = health.Generation;
    }

    internal bool TryStartFallback(string repo)
    {
        lock (_gate)
        {
            var ledger = For(repo);
            var now = time.GetUtcNow();
            if (ledger.LastFallback is { } last && now - last < TimeSpan.FromSeconds(Math.Max(1, settings.Value.Kafka.FallbackCoalescingSeconds)))
                return false;
            ledger.LastFallback = now;
            return true;
        }
    }

    internal async Task EventAsync(string repo, ReviewWebhookEvent evt, ReviewTriggerAction action, CancellationToken ct, string? requiredLabel = null)
    {
        if (!Enabled || action.Kind is ReviewTriggerKind.Ignore or ReviewTriggerKind.Unrecognised || action.PrNumber is not { } pr)
            return;
        var keys = new List<Key>(2);
        var source = evt.ProducedAt ?? time.GetUtcNow();
        switch (evt.EventType)
        {
            case "pull_request":
                if (action.Request is { } request)
                    keys.Add(new(pr, ReviewTriggerChange.ReviewRequest, request.ClaimId(pr)));
                if (ReviewWebhookEvents.CanStart(ReviewWebhookEvents.Trigger(action)) &&
                    (evt.Action != "labeled" || string.IsNullOrWhiteSpace(requiredLabel)
                        || string.Equals(requiredLabel.Trim(), ReviewWebhookEvents.Str(evt.Payload, "label", "name"), StringComparison.OrdinalIgnoreCase)))
                    keys.Add(new(pr, ReviewTriggerChange.Open, null));
                if (evt.Action is "opened" or "synchronize" && ReviewWebhookEvents.Str(evt.Payload, "pull_request", "head", "sha") is { } sha)
                    keys.Add(new(pr, ReviewTriggerChange.Head, sha.ToLowerInvariant()));
                if (evt.Action == "closed")
                    keys.Add(new(pr, ReviewTriggerChange.Close, null));
                break;
            case "issue_comment" when action.Kind == ReviewTriggerKind.Command:
                keys.Add(new(pr, ReviewTriggerChange.Command, ReviewWebhookEvents.Str(evt.Payload, "comment", "id")));
                break;
            case "pull_request_review" or "pull_request_review_comment" or "pull_request_review_thread":
                keys.Add(new(pr, ReviewTriggerChange.Threads, null));
                var timestamp = ReviewWebhookEvents.Str(evt.Payload, "comment", "updated_at")
                    ?? ReviewWebhookEvents.Str(evt.Payload, "comment", "created_at")
                    ?? ReviewWebhookEvents.Str(evt.Payload, "review", "updated_at")
                    ?? ReviewWebhookEvents.Str(evt.Payload, "review", "submitted_at");
                if (DateTimeOffset.TryParse(timestamp, out var at))
                    source = at;
                break;
        }
        if (keys.Count == 0)
            return;

        var notes = new List<ReviewTriggerCoverageNote>();
        lock (_gate)
        {
            ResetIfRestarted();
            var ledger = For(repo);
            var now = time.GetUtcNow();
            foreach (var key in keys)
            {
                var previous = ledger.Events.FindIndex(e => e.Key == key);
                if (previous >= 0 && ledger.Events[previous].At >= source)
                    continue;
                if (previous >= 0)
                    ledger.Events.RemoveAt(previous);
                ledger.Events.Add(new(key, source));
                if (ledger.Events.Count > Capacity)
                    ledger.Events.RemoveAt(0);
                for (var i = ledger.Pending.Count - 1; i >= 0; --i)
                {
                    var pending = ledger.Pending[i];
                    if (pending.Key != key || !Covers(source, pending.Since))
                        continue;
                    ledger.Pending.RemoveAt(i);
                    notes.Add(now <= pending.Deadline
                        ? MakeNote(pending, "late", evt.EventType, evt.Action, evt.DeliveryId, now - pending.Observed)
                        : MakeNote(pending, "missed"));
                }
            }
        }
        foreach (var note in notes)
            await coverage.RecordAsync(note, ct);
    }

    internal void Observe(string repo, string trigger, int pr, ReviewTriggerChange change,
        string? value, DateTime? changedAt, DateTimeOffset? since)
    {
        if (!Enabled || trigger == "event")
            return;
        lock (_gate)
        {
            ResetIfRestarted();
            var now = time.GetUtcNow();
            DateTimeOffset? changed = changedAt is { } at && at != DateTime.MinValue
                ? new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc)) : null;
            if (changed is { } changeTime && changeTime <= health.StartedAt)
                return;

            var key = new Key(pr, change, change switch
            {
                ReviewTriggerChange.Head => value?.ToLowerInvariant(),
                ReviewTriggerChange.Command or ReviewTriggerChange.ReviewRequest => value,
                _ => null,
            });
            var ledger = For(repo);
            if (ledger.Events.Any(e => e.Key == key && Covers(e.At, since))
                || ledger.Pending.Any(p => p.Key == key && p.Since == since))
                return;

            if (ledger.Pending.Count == Capacity)
                ledger.Pending.RemoveAt(0);
            var status = health.ToDto();
            ledger.Pending.Add(new(repo, key, value, now, changed, since, now.AddSeconds(Math.Max(0, settings.Value.Kafka.MissGraceSeconds)),
                new(status.Healthy, status.Lag, status.LastMessageAt, health.AssignedPartitions, status.PartitionLag)));
        }
    }

    private static bool Covers(DateTimeOffset at, DateTimeOffset? since) => since is null || at >= since;

    internal DateTimeOffset? RecordSync(string repo, int pr, DateTimeOffset started)
    {
        if (!Enabled)
            return null;
        lock (_gate)
        {
            ResetIfRestarted();
            var syncs = For(repo).Syncs;
            var previous = syncs.Remove(pr, out var last) ? last : health.StartedAt;
            syncs.Add(pr, started);
            if (syncs.Count > Capacity)
                syncs.Remove(syncs.MinBy(pair => pair.Value).Key);
            return previous;
        }
    }

    internal async Task FlushAsync(CancellationToken ct)
    {
        if (!Enabled)
            return;
        var notes = new List<ReviewTriggerCoverageNote>();
        lock (_gate)
        {
            var now = time.GetUtcNow();
            foreach (var ledger in _repos.Values)
            {
                var expired = ledger.Pending.Where(p => p.Deadline < now).ToList();
                notes.AddRange(expired.Select(p => MakeNote(p, "missed")));
                ledger.Pending.RemoveAll(p => p.Deadline < now);
            }
        }
        foreach (var note in notes)
            await coverage.RecordAsync(note, ct);
    }

    private ReviewTriggerCoverageNote MakeNote(Pending pending, string kind, string? eventType = null,
        string? action = null, string? deliveryId = null, TimeSpan? delay = null)
    {
        var expected = pending.Key.Change switch
        {
            ReviewTriggerChange.Open => ("pull_request", "opened", "run started"),
            ReviewTriggerChange.Head => ("pull_request", "synchronize", "head moved"),
            ReviewTriggerChange.Close => ("pull_request", "closed", "PR closed or merged"),
            ReviewTriggerChange.Command => ("issue_comment", "created", "command handled"),
            ReviewTriggerChange.ReviewRequest => ("pull_request", "review_requested", "review requested"),
            _ => ("pull_request_review", (string?)null, "threads changed"),
        };
        return coverage.Note(kind, eventType ?? expected.Item1, action ?? expected.Item2, pending.Repo,
            pending.Key.Pr, expected.Item3, deliveryId, new
            {
                headSha = pending.Key.Change is ReviewTriggerChange.Open or ReviewTriggerChange.Head or ReviewTriggerChange.Close
                    ? ReviewTriggerCoverage.Identifier(pending.Value) : null,
                commentId = pending.Key.Change == ReviewTriggerChange.Command ? ReviewTriggerCoverage.Identifier(pending.Key.Value) : null,
                observedAt = pending.Observed,
                changedAt = pending.Changed,
                since = pending.Since,
                delaySeconds = delay?.TotalSeconds,
                stream = pending.Stream,
            });
    }
}

public sealed class ReviewTriggerCoverageWorker(
    ReviewTriggerLedger ledger, IServiceScopeFactory scopes, TimeProvider time, ILogger<ReviewTriggerCoverageWorker> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5), time);
        var pruneAt = time.GetUtcNow();
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await ledger.FlushAsync(stoppingToken);
            var now = time.GetUtcNow();
            if (now < pruneAt)
                continue;
            pruneAt = now.AddHours(1);
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                using var passCost = BackgroundCosts.Start(scope.ServiceProvider, nameof(ReviewTriggerCoverageWorker));
                var store = scope.ServiceProvider.GetRequiredService<IReviewTriggerCoverageStore>();
                while (await store.PruneBatchAsync(now - ReviewTriggerCoverage.Retention, stoppingToken) > 0)
                    stoppingToken.ThrowIfCancellationRequested();
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                logger.LogError("Review trigger coverage retention failed ({ErrorType})", ex.GetType().Name);
            }
        }
    }
}
