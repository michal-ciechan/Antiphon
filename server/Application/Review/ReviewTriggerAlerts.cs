using System.Globalization;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Chasers;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>GitHub #321: a notice the trigger watch sends: review triggers fell behind, or caught up again.</summary>
public sealed record ReviewTriggerAlert(bool Recovered, string Text, DateTime BehindSince, IReadOnlyList<string> Reasons);

/// <summary>
/// GitHub #321: tells the operator when review triggers fall behind, which before only shortened the polling interval (nothing at
/// all with polling off). Behind is any of: the Kafka consumer is not healthy; more than <c>Review:Triggers:Alert:LagMessages</c>
/// messages wait; the newest message consumed was produced more than <c>NewestMessageMinutes</c> ago while messages wait; or (GitHub
/// #322) a refresh has waited past <c>RefreshBacklogWarnSeconds</c>. Once that has held for <c>ForMinutes</c>, one notice; when it
/// clears after a notice, one recovery notice. With Kafka triggers off, nothing is watched.
/// </summary>
public sealed class ReviewTriggerAlerts
{
    private DateTime? _behindSince;
    private bool _alerted;

    /// <summary>The notice due now, if any, for <paramref name="status"/> as seen at <paramref name="now"/>.</summary>
    public ReviewTriggerAlert? Observe(ReviewTriggerStatusDto status, ReviewTriggerAlertSettings settings, DateTime now)
    {
        var reasons = status.Enabled && settings.Enabled ? Reasons(status, settings, now) : [];
        if (reasons.Count == 0)
        {
            var (since, alerted) = (_behindSince, _alerted);
            (_behindSince, _alerted) = (null, false);
            return alerted && since is { } start
                ? new ReviewTriggerAlert(true, $"Review triggers caught up after {Minutes(now - start)}: {Summary(status)}.", start, [])
                : null;
        }

        _behindSince ??= now;
        if (_alerted || now - _behindSince.Value < TimeSpan.FromMinutes(Math.Max(1, settings.ForMinutes)))
            return null;
        _alerted = true;
        return new ReviewTriggerAlert(false,
            $"Review triggers are behind (for {Minutes(now - _behindSince.Value)}): {string.Join("; ", reasons)}. New PRs and pushes are picked up late until this clears.",
            _behindSince.Value, reasons);
    }

    internal static IReadOnlyList<string> Reasons(ReviewTriggerStatusDto status, ReviewTriggerAlertSettings settings, DateTime now)
    {
        var reasons = new List<string>();
        if (!status.Healthy)
            reasons.Add($"the Kafka consumer is {status.State}" + (status.LastError is { Length: > 0 } error ? $" ({error})" : ""));
        if (status.Lag > Math.Max(0, settings.LagMessages))
            reasons.Add($"{status.Lag.ToString("N0", CultureInfo.InvariantCulture)} messages waiting");
        if (status.Lag > 0 && status.LastMessageProducedAt is { } produced && now - produced > TimeSpan.FromMinutes(Math.Max(1, settings.NewestMessageMinutes)))
            reasons.Add($"the newest message consumed is {Minutes(now - produced)} old");
        if (status.Refresh is { Backlogged: true } refresh)
            reasons.Add($"{refresh.Waiting} refreshes waiting, the oldest {Minutes(TimeSpan.FromSeconds(refresh.OldestWaitingSeconds ?? 0))}");
        return reasons;
    }

    private static string Summary(ReviewTriggerStatusDto status) =>
        $"{status.Lag.ToString("N0", CultureInfo.InvariantCulture)} messages waiting, consumer {status.State}"
        + (status.Refresh is { } refresh ? $", {refresh.Waiting} refreshes waiting" : "");

    private static string Minutes(TimeSpan span) =>
        span.TotalMinutes < 1 ? "under a minute" : $"{(int)span.TotalMinutes} min";
}

/// <summary>
/// GitHub #321: runs the trigger watch every minute and sends what it says: a <c>review.triggers.behind</c> or
/// <c>review.triggers.recovered</c> event, and the text to <c>Review:Triggers:Alert:Channel</c> and each of <c>Alert:Users</c> through
/// the chaser channels (as the cap notices in #303).
/// </summary>
public sealed class ReviewTriggerAlertWorker(
    ReviewTriggerHealth health,
    IOptions<ReviewTriggerSettings> settings,
    IOptions<ReviewSettings> review,
    IServiceScopeFactory scopes,
    TimeProvider time,
    ILogger<ReviewTriggerAlertWorker> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    private readonly ReviewTriggerAlerts _alerts = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        ReviewTriggerMetrics.Watch(health);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await TickAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "The review trigger health watch failed; the next minute tries again");
            }

            try
            {
                await Task.Delay(Interval, time, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    internal async Task<ReviewTriggerAlert?> TickAsync(CancellationToken ct)
    {
        var current = settings.Value.Alert;
        if (_alerts.Observe(health.ToDto(), current, time.GetUtcNow().UtcDateTime) is not { } alert)
            return null;
        var link = (review.Value.PublicBaseUrl?.TrimEnd('/') ?? "") + "/reviews/coverage";
        var text = $"{alert.Text} {link}";
        if (alert.Recovered)
            logger.LogInformation("Review triggers caught up: {Text}", alert.Text);
        else
            logger.LogWarning("Review triggers are behind: {Text}", alert.Text);

        await using var scope = ReviewSystemViewer.CreateScope(scopes, "system:triggers");
        var services = scope.ServiceProvider;
        if (services.GetService<IReviewTriggerStore>() is { } store)
            await store.RecordTriggerHealthAsync(alert.Recovered ? "review.triggers.recovered" : "review.triggers.behind", new
            {
                behindSince = alert.BehindSince,
                at = time.GetUtcNow().UtcDateTime,
                reasons = alert.Reasons,
                text = alert.Text,
            }, ct);
        if (services.GetService<ReviewChaserService>() is not { } chasers)
            return alert;
        try
        {
            if (!string.IsNullOrWhiteSpace(current.Channel))
                await chasers.DeliverToAsync(ReviewChasers.TeamKind, "triggers", current.Channel, text, ct);
            foreach (var login in current.Users)
                await chasers.DeliverToAsync(ReviewChasers.PersonalKind, login.Trim().ToLowerInvariant(), null, text, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "A review trigger health notice could not be sent to its chat targets");
        }

        return alert;
    }
}
