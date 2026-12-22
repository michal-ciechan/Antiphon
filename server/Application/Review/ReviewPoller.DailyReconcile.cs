using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Review;

/// <summary>GitHub #324: one daily reconcile pass: how many tracked pull requests it read, which had drifted, and what it did.</summary>
public sealed record ReviewPrReconcileReport(DateTimeOffset StartedAt, DateTimeOffset FinishedAt, string Trigger, int Tracked, int Checked,
    int Drifted, int Fixed, int Recorded, int Failed, int Left, IReadOnlyList<ReviewPrReconcileItem> Items);

/// <summary>
/// One pull request the pass found drifted, or failed to read: what differed (<see cref="ReviewPrStates.Drift"/>, plus <c>run head</c>
/// when the run is behind the pull request's head and <c>run state</c> when it is open on a closed one) and what it did about it.
/// </summary>
public sealed record ReviewPrReconcileItem(string Repo, int Pr, Guid RunId, IReadOnlyList<string> Drift, string Action, string? Error = null);

public sealed partial class ReviewPoller
{
    /// <summary>The store key of the last pass's report (namespace <c>pr-state</c>).</summary>
    internal const string ReconcileReportKey = "reconcile-report";

    /// <summary>At most this many items are kept in a report.</summary>
    private const int MaxReconcileItems = 200;

    private readonly SemaphoreSlim _dailyReconcile = new(1, 1);
    private ReviewPrReconcileReport? _lastReconcile;

    private ReviewCodeHostCallSettings CallSettings => callSettings?.Value ?? new ReviewCodeHostCallSettings();

    /// <summary>The last pass's report, or null before the first.</summary>
    public async Task<ReviewPrReconcileReport?> LastReconcileAsync(CancellationToken ct) =>
        _lastReconcile ??= prStates is null ? null : await prStates.ReadAsync<ReviewPrReconcileReport>(ReconcileReportKey, ct);

    /// <summary>
    /// GitHub #324: the daily reconcile. Repositories enrolled for events are not polled, so a missed event would leave a run behind for
    /// good. Each tracked pull request of those repositories is read again (a conditional request: an unchanged one costs a 304) under
    /// that pull request's own lease, never the repository's, compared with the state Antiphon holds, and, when anything drifted,
    /// decided and applied as a poll would. A pause between pull requests keeps the pass from bursting; the report is kept in the store.
    /// </summary>
    public async Task<ReviewPrReconcileReport> ReconcileDailyAsync(string trigger, CancellationToken ct)
    {
        await _dailyReconcile.WaitAsync(ct);
        try
        {
            var settings = CallSettings.Reconcile;
            var started = time.GetUtcNow();
            var items = new List<ReviewPrReconcileItem>();
            int tracked = 0, checkedCount = 0, drifted = 0, fixedCount = 0, recorded = 0, failed = 0;
            if (policy is not null)
            {
                var snapshot = await policy.GetAsync(ct);
                var runs = snapshot.TrackedRuns.Where(r => policy.IsEventEnrolled(snapshot, r.RepositoryId)).ToList();
                tracked = runs.Count;
                var first = true;
                foreach (var group in runs.Take(Math.Max(1, settings.MaxPullRequests)).GroupBy(r => (r.RepositoryId, r.Repo)))
                {
                    var repo = new ReviewPollingRepo { Repo = group.Key.Repo };
                    var tally = new Tally(repo.Repo, trigger, ledger);
                    Dictionary<int, ReviewPollingRunHead> latest;
                    await using (var repoScope = scopes.CreateAsyncScope())
                        latest = await repoScope.ServiceProvider.GetRequiredService<IReviewPollingStore>().LatestRunsAsync(repo.Host, group.Key.RepositoryId, ct);
                    foreach (var run in group)
                    {
                        if (!first && settings.PauseMs > 0)
                            await Task.Delay(TimeSpan.FromMilliseconds(settings.PauseMs), time, ct);
                        first = false;
                        try
                        {
                            var item = await ReconcileDailyOneAsync(repo, run, latest.GetValueOrDefault(run.Pr), tally, ct);
                            checkedCount++;
                            if (item is null)
                                continue;
                            if (item.Drift is ["missing"])
                            {
                                recorded++;
                                continue;
                            }

                            drifted++;
                            if (item.Action != "none")
                                fixedCount++;
                            if (items.Count < MaxReconcileItems)
                                items.Add(item);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                        {
                            failed++;
                            logger.LogWarning(ex, "The daily reconcile of {Repo}#{Pr} failed: {Error}", repo.Repo, run.Pr, Describe(ex));
                            if (items.Count < MaxReconcileItems)
                                items.Add(new ReviewPrReconcileItem(repo.Repo, run.Pr, run.RunId, [], "failed", Describe(ex)));
                        }
                    }
                }
            }

            var report = new ReviewPrReconcileReport(started, time.GetUtcNow(), trigger, tracked, checkedCount, drifted, fixedCount, recorded,
                failed, Math.Max(0, tracked - Math.Max(1, settings.MaxPullRequests)), items);
            logger.LogInformation(
                "Daily reconcile ({Trigger}): {Checked} of {Tracked} tracked pull requests read, {Drifted} drifted, {Fixed} repaired, "
                + "{Recorded} recorded for the first time, {Failed} failed.", trigger, checkedCount, tracked, drifted, fixedCount, recorded, failed);
            _lastReconcile = report;
            // The report outlives the namespace's 7 days: it decides when the next pass is due, across restarts.
            if (prStates is not null)
                await prStates.WriteAsync(ReconcileReportKey, report, TimeSpan.FromDays(3650), ct);
            return report;
        }
        finally
        {
            _dailyReconcile.Release();
        }
    }

    /// <summary>One pull request: null when the run was left alone, else what drifted and what was done.</summary>
    private async Task<ReviewPrReconcileItem?> ReconcileDailyOneAsync(ReviewPollingRepo repo, ReviewTrackedPr tracked, ReviewPollingRunHead? run,
        Tally tally, CancellationToken ct)
    {
        using var attribution = CodeHostCallContext.Reconcile(tracked.RunId);
        await using var deliveries = ReviewApprovalPublisher.Defer(ct);
        using var lease = await state.GateForIdentity(tracked.RepositoryId).EnterPrAsync(tracked.Pr, ct);
        var held = prStates is null ? null : await prStates.GetAsync(tracked.RepositoryId, tracked.Pr, ct);
        CodeHostPullRequest? pr;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var binding = scope.ServiceProvider.GetRequiredService<CodeHostRouter>().Resolve(repo.Host, repo.Repo, tracked.Pr, null, null);
            pr = await TryReadPrAsync(binding, tracked.RepositoryId, tracked.Pr, ct);
        }

        if (pr is null || run?.Id != tracked.RunId)
            return null;
        var fresh = prStates is null ? null : await prStates.RecordPullRequestAsync(tracked.RepositoryId, pr, "reconcile", ct);
        var drift = fresh is null ? [] : ReviewPrStates.Drift(held, fresh).ToList();
        if (pr.State == CodeHostPullRequestState.Open && tracked.State == ReviewTrackedState.Open && !SameHead(pr.HeadSha, run.HeadSha)
            && !SameHead(pr.HeadSha, run.BehindHeadSha))
            drift.Add("run head");
        if (pr.State != CodeHostPullRequestState.Open && tracked.State == ReviewTrackedState.Open
            || pr.State == CodeHostPullRequestState.Open && tracked.State == ReviewTrackedState.ClosedWithPr)
            drift.Add("run state");
        drift.Remove("missing");
        if (held is null && drift.Count == 0)
            return new ReviewPrReconcileItem(repo.Repo, tracked.Pr, tracked.RunId, ["missing"], "none");
        if (drift.Count == 0)
            return null;
        var acted = await ReconcileOneAsync(repo, tracked, run, tally, ct, pr);
        return new ReviewPrReconcileItem(repo.Repo, tracked.Pr, tracked.RunId, drift, acted ? "refreshed" : "none");
    }

    /// <summary>
    /// GitHub #324: when the next daily pass is due: the last pass's start plus the interval, else <c>FirstDelayMinutes</c> after
    /// <paramref name="startedAt"/> (a restart never starts a burst of reads).
    /// </summary>
    internal async Task<DateTimeOffset> NextReconcileAsync(DateTimeOffset startedAt, CancellationToken ct)
    {
        var settings = CallSettings.Reconcile;
        var last = await LastReconcileAsync(ct);
        return last is null
            ? startedAt + TimeSpan.FromMinutes(Math.Max(0, settings.FirstDelayMinutes))
            : last.StartedAt + TimeSpan.FromHours(Math.Max(1, settings.IntervalHours));
    }

}

/// <summary>
/// GitHub #324: runs <see cref="ReviewPoller.ReconcileDailyAsync"/> once every <c>Review:CodeHostCalls:Reconcile:IntervalHours</c>, off
/// the event consumer, while <c>Review:CodeHostCalls:Reconcile:Enabled</c> is on. Both are read on each check.
/// </summary>
public sealed class ReviewPrReconciler(ReviewPoller poller, Microsoft.Extensions.Options.IOptions<ReviewCodeHostCallSettings> settings,
    TimeProvider time, ILogger<ReviewPrReconciler> logger) : Microsoft.Extensions.Hosting.BackgroundService
{
    /// <summary>How often the loop looks at the clock and the settings.</summary>
    internal static readonly TimeSpan Tick = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var startedAt = time.GetUtcNow();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (settings.Value.Reconcile.Enabled && await poller.NextReconcileAsync(startedAt, stoppingToken) <= time.GetUtcNow())
                    await poller.ReconcileDailyAsync("daily", stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "The daily reconcile failed; it is tried again in {Minutes} minutes.", Tick.TotalMinutes);
            }

            try
            {
                await Task.Delay(Tick, time, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }
}

/// <summary>GitHub #324: <c>GET /api/review-stats/reconcile</c>: the last pass's report (null before the first).</summary>
public sealed record ReviewPrReconcileStatus(ReviewPrReconcileReport? Last);
