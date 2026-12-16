using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Review;

public sealed partial class ReviewPoller
{
    private readonly object _debounceGate = new();
    private readonly Dictionary<Guid, PendingRefresh> _pendingRefreshes = [];
    private readonly CancellationTokenSource _refreshLifetime = new();

    /// <summary>A debounced refresh. <paramref name="RepositoryKey"/> names the event gate its failure fallback takes (CARD-2479).</summary>
    private sealed record PendingRefresh(DateTimeOffset Due, string Head, string? RepositoryKey, Func<CancellationToken, Task> Refresh,
        CancellationTokenSource Timer);

    public override void Dispose()
    {
        if (!_refreshLifetime.IsCancellationRequested)
            _refreshLifetime.Cancel();
        base.Dispose();
    }

    internal async Task ApplyEventAsync(ReviewTriggerRoute route, ReviewTriggerAction action, ReviewWebhookEvent? evt, CancellationToken ct)
    {
        var gate = state.GateForIdentity(route.RepositoryId);
        await gate.WaitAsync(ct);
        try
        {
            if (policy is not null)
            {
                var current = await policy.GetAsync(ct);
                route = route with
                {
                    Enrolled = policy.IsEventEnrolled(current, route.RepositoryId),
                    Tracked = current.RelevantRuns(route.RepositoryId, action.PrNumber, action.Branch, action.HeadSha),
                };
            }
            var tally = new Tally(route.Repo.Repo, "event", ledger);
            foreach (var tracked in route.Tracked)
                await ApplyPrEventAsync(route, tracked.Pr, tracked, action, evt, tally, ct);

            if (route.Tracked.Count == 0 && action.PrNumber is { } number)
                await ApplyPrEventAsync(route, number, null, action, evt, tally, ct);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task ApplyPrEventAsync(ReviewTriggerRoute route, int number, ReviewTrackedPr? tracked,
        ReviewTriggerAction action, ReviewWebhookEvent? evt, Tally tally, CancellationToken ct, bool afterDebounce = false)
    {
        // GitHub #282: a finished check never starts a run; a tracked run reads its checks again (its await-checks wait goes on when they
        // passed). Any other run takes the refresh as a no-op.
        if (action.EventType is "check_run" or "check_suite" or "status")
        {
            if (tracked is { State: ReviewTrackedState.Open })
                await WithServiceAsync(PollerActor, async service =>
                {
                    await service.RefreshAsync(tracked.RunId, latest => ObserveChange(tally, number, latest), ct);
                    return true;
                });
            return;
        }

        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var decisions = services.GetRequiredService<IReviewTriggerStore>();
        var repo = route.Repo;
        var router = services.GetRequiredService<CodeHostRouter>();
        var binding = router.Resolve(repo.Host, repo.Repo, number, null, null);
        if (action.Request is { } request)
        {
            var live = await ReadPrAsync(binding, route.RepositoryId, number, ct);
            await HandleRequestAsync(services.GetRequiredService<IReviewPollingStore>(), decisions, services.GetRequiredService<IUnitOfWork>(),
                router.AuditWrites(binding with { Target = binding.Target with { Repository = live.Repository } }),
                repo, route.RepositoryId, live, request, route.Enrolled, tally, ct);
            return;
        }
        var trigger = ReviewWebhookEvents.Trigger(action);
        var trackedState = tracked?.State ?? ReviewTrackedState.None;
        var hint = ReviewWebhookEvents.Facts(evt);
        if (hint.AuthorLogin.Length == 0 && tracked is not null)
            hint = hint with { AuthorLogin = tracked.AuthorLogin };
        var comment = ReviewWebhookEvents.Comment(evt, number);
        var command = comment is null ? null : ReviewCommand.Parse(comment.Body, options.Value.Prefix);
        if (command is { IsPolicyCommand: false, IsFindingCommand: false } && !TrustedAssociations.Contains(comment!.AuthorAssociation))
            return;

        var rules = await RulesAsync(repo, route.RepositoryId, hint.AuthorLogin, ct);
        var overrides = await ActiveOverridesAsync(decisions, route.RepositoryId, number, ct);
        var outcome = Decide(route.Enrolled, trackedState, hint, trigger, rules, overrides: overrides);
        if (!outcome.NeedsFilePolicyFacts && await DeferEventRefreshAsync(hint.HeadSha))
            return;

        // Evaluate incomplete hints against the live PR only when this is a start candidate.
        if (command is null && !outcome.NeedsFilePolicyFacts && !outcome.NeedsSkipReason && outcome.Result == ReviewTriggerResult.Ignore
            && (trackedState != ReviewTrackedState.None || !route.Enrolled || !ReviewWebhookEvents.CanStart(trigger)
                || outcome.Effective.Start is ReviewStartMode.Off or ReviewStartMode.Command
                || (ReviewWebhookEvents.HasStartFacts(evt) && !outcome.NeedsChangedPaths)))
        {
            await RecordDecisionAsync(decisions, repo, route.RepositoryId, number, hint.HeadSha, trigger, outcome, ct);
            return;
        }

        var pr = await ReadPrAsync(binding, route.RepositoryId, number, ct);
        var open = OpenPr(number, pr);
        if (command is not null)
        {
            var store = services.GetRequiredService<IReviewPollingStore>();
            await TryHandleCommandAsync(store, decisions, services.GetRequiredService<IUnitOfWork>(),
                router.AuditWrites(binding with { Target = binding.Target with { Repository = pr.Repository } }), repo,
                repo.Repo, route.RepositoryId, pr.State == CodeHostPullRequestState.Open ? new Dictionary<int, CodeHostOpenPullRequest> { [number] = open } : new(),
                comment!, command, ReviewCommand.Marker(comment!.Id), tally, ct, route.Enrolled, pr);
            return;
        }

        if (pr.State != CodeHostPullRequestState.Open)
            trigger = ReviewTriggerEvent.Closed;
        else if (tracked is { State: ReviewTrackedState.Open } && trigger == ReviewTriggerEvent.Other
                 && action.EventType == "pull_request" && !SameHead(pr.HeadSha, tracked.HeadSha))
            trigger = ReviewTriggerEvent.Synchronize;

        rules = await RulesAsync(repo, route.RepositoryId, pr.AuthorLogin, ct);
        var facts = await FileFactsAsync(binding, route.RepositoryId, number, Facts(pr), route.Enrolled, trackedState, rules, pr, ct);
        outcome = Decide(route.Enrolled, trackedState, facts, trigger, rules, overrides: overrides);
        if (await DeferEventRefreshAsync(pr.HeadSha))
            return;
        if (outcome.NeedsSkipReason && pr.State == CodeHostPullRequestState.Open)
            await RequestSkipReasonAsync(services.GetRequiredService<IReviewPollingStore>(), services.GetRequiredService<IUnitOfWork>(),
                router.AuditWrites(binding with { Target = binding.Target with { Repository = pr.Repository } }),
                route.RepositoryId, number, pr.HeadSha, outcome, ct);
        if (outcome.NeedsChangedPaths)
        {
            var filter = new ReviewPollingRepo
            {
                IncludePaths = outcome.Effective.IncludePaths!.ToList(),
                ExcludePaths = outcome.Effective.ExcludePaths!.ToList(),
                PathMatch = outcome.Effective.PathMatch!,
            };
            binding = binding with { Target = binding.Target with { Repository = pr.Repository } };
            var passes = await PassesPathFilterAsync(binding, filter, state.For(repo), open, ct);
            outcome = Decide(route.Enrolled, trackedState, facts, trigger, rules, passes, overrides);
        }

        if (outcome.Result == ReviewTriggerResult.StartRun)
        {
            var store = services.GetRequiredService<IReviewPollingStore>();
            var work = services.GetRequiredService<IUnitOfWork>();
            Guid? runId = null;
            await using (var transaction = await work.BeginAsync(ct, joinExisting: false))
            {
                var budgets = ReviewTriggerBudgets.For(outcome, route.RepositoryId, repo.Repo);
                if (await decisions.ReserveRunAsync(budgets, DateOnly.FromDateTime(Now()), ct) is { } spent)
                {
                    if ((await store.LatestRunsAsync(repo.Host, route.RepositoryId, ct)).GetValueOrDefault(number) is
                        { Status: not (ReviewRunStatus.Closed or ReviewRunStatus.Merged) })
                        return;
                    outcome = ReviewTriggerBudgets.Reached(outcome, spent);
                }
                else
                {
                    var run = await WithClaimedServiceAsync(store, PollerActor, s => s.CreateRunAsync(
                        new CreateReviewRunRequest(repo.Host, repo.Repo, number), "opened", null, route.RepositoryId, ct, fresh: pr,
                        triggerSource: "kafka"), ct);
                    if (run.Existing)
                        return;
                    runId = run.Id;
                    await decisions.LinkRunBudgetsAsync(run.Id, budgets, time.GetUtcNow(), ct);
                }
                await RecordDecisionAsync(decisions, repo, route.RepositoryId, number, pr.HeadSha, trigger, outcome, ct);
                await transaction.CommitAsync(ct);
            }
            if (runId is { } started)
                await AnnounceAsync(started, repo.Repo, ct);
            else
                await PostBudgetNoticeAsync(store, work, router.AuditWrites(binding with
                    { Target = binding.Target with { Repository = pr.Repository } }), route.RepositoryId, number, pr.HeadSha, outcome, ct);
            return;
        }

        await RecordDecisionAsync(decisions, repo, route.RepositoryId, number, pr.HeadSha, trigger, outcome, ct);
        if (tracked is null || outcome.Result == ReviewTriggerResult.Ignore)
            return;

        await WithServiceAsync(PollerActor, async service =>
        {
            if (tracked.State == ReviewTrackedState.ClosedWithPr)
            {
                if (outcome.Result == ReviewTriggerResult.NewRound && trigger == ReviewTriggerEvent.Reopened)
                    await service.RequestRoundAsync(tracked.RunId, null, PollerActor, null, ct, pr, reopen: true);
            }
            else
            {
                await ApplyTrackedAsync(service, repo, route.RepositoryId, tracked.RunId, number, pr, trigger, outcome, tally, fromEvent: true, ct,
                    afterDebounce);
            }
            return true;
        });

        async Task<bool> DeferEventRefreshAsync(string head)
        {
            if (afterDebounce || tracked is not { State: ReviewTrackedState.Open } || trigger != ReviewTriggerEvent.Synchronize
                || outcome.Result != ReviewTriggerResult.NewRound || outcome.Effective.UpdateDebounceSeconds is not (> 0 and var seconds))
                return false;

            await RecordDecisionAsync(decisions, repo, route.RepositoryId, number, head, trigger, outcome, ct);
            QueueRefresh(tracked.RunId, head, route.RepositoryId, seconds, fromEvent: true, async token =>
            {
                var gate = state.GateForIdentity(route.RepositoryId);
                await gate.WaitAsync(token);
                try
                {
                    await ApplyPrEventAsync(route, number, tracked, action, evt, tally, token, afterDebounce: true);
                }
                finally
                {
                    gate.Release();
                }
            });
            return true;
        }
    }

    private async Task ReconcileTrackedAsync(ReviewTriggerSnapshot.Snapshot snapshot, string trigger,
        List<ReviewPollingRepoPassDto> results, CancellationToken ct)
    {
        foreach (var group in snapshot.TrackedRuns.Where(r => !policy!.IsEventEnrolled(snapshot, r.RepositoryId)).GroupBy(r => (r.RepositoryId, r.Repo)))
        {
            var repo = new ReviewPollingRepo { Repo = group.Key.Repo };
            var tally = new Tally(repo.Repo, trigger, ledger);
            await using var repoScope = scopes.CreateAsyncScope();
            var latest = await repoScope.ServiceProvider.GetRequiredService<IReviewPollingStore>().LatestRunsAsync(repo.Host, group.Key.RepositoryId, ct);
            foreach (var tracked in group)
            {
                await ActAsync(tally, $"#{tracked.Pr}", async () =>
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var binding = scope.ServiceProvider.GetRequiredService<CodeHostRouter>()
                        .Resolve(repo.Host, repo.Repo, tracked.Pr, null, null);
                    if (await TryReadPrAsync(binding, tracked.RepositoryId, tracked.Pr, ct) is not { } pr)
                    {
                        // The name now resolves to a different repository (deleted and recreated, or transferred): the
                        // run's own repository is gone, so say so once and leave the run alone rather than fail every pass.
                        if (_reportedUnboundRuns.TryAdd(tracked.RunId, 0))
                            logger.LogInformation("Reconciliation skipped tracked review {RunId} for {Repo}#{Pr}: the name now belongs to a different repository.",
                                tracked.RunId, repo.Repo, tracked.Pr);
                        return;
                    }
                    var run = latest.GetValueOrDefault(tracked.Pr);
                    if (run?.Id != tracked.RunId)
                        return;
                    if (tracked.State == ReviewTrackedState.ClosedWithPr && pr.State != CodeHostPullRequestState.Open)
                        return;
                    if (pr.State == CodeHostPullRequestState.Open && pr.RequestedReviewers.Count > 0)
                    {
                        var services = scope.ServiceProvider;
                        var audited = services.GetRequiredService<CodeHostRouter>().AuditWrites(
                            binding with { Target = binding.Target with { Repository = pr.Repository } });
                        var gate = state.GateForIdentity(tracked.RepositoryId);
                        await gate.WaitAsync(ct);
                        try
                        {
                            if (await ReconcileRequestAsync(services.GetRequiredService<IReviewPollingStore>(),
                                services.GetRequiredService<IReviewTriggerStore>(), services.GetRequiredService<IUnitOfWork>(),
                                audited, repo, tracked.RepositoryId, OpenPr(tracked.Pr, pr), run, tally, ct, enrolled: false))
                                return;
                        }
                        finally
                        {
                            gate.Release();
                        }
                    }
                    var evt = pr.State != CodeHostPullRequestState.Open ? ReviewTriggerEvent.Closed
                        : tracked.State == ReviewTrackedState.ClosedWithPr ? ReviewTriggerEvent.Reopened
                        : SameHead(pr.HeadSha, run.HeadSha) ? ReviewTriggerEvent.Other : ReviewTriggerEvent.Synchronize;
                    var rules = await RulesAsync(repo, tracked.RepositoryId, pr.AuthorLogin, ct);
                    var facts = await FileFactsAsync(binding, tracked.RepositoryId, tracked.Pr, Facts(pr), false, tracked.State, rules, pr, ct);
                    var outcome = Decide(false, tracked.State, facts, evt, rules,
                        overrides: await ActiveOverridesAsync(scope.ServiceProvider.GetRequiredService<IReviewTriggerStore>(),
                            tracked.RepositoryId, tracked.Pr, ct));
                    await RecordDecisionAsync(scope.ServiceProvider.GetRequiredService<IReviewTriggerStore>(), repo, tracked.RepositoryId,
                        tracked.Pr, pr.HeadSha, evt, outcome, ct);
                    await WithServiceAsync(PollerActor, async service =>
                    {
                        if (tracked.State == ReviewTrackedState.Open)
                            await ApplyTrackedAsync(service, repo, tracked.RepositoryId, tracked.RunId, tracked.Pr, pr, evt, outcome, tally,
                                fromEvent: false, ct);
                        else if (evt == ReviewTriggerEvent.Reopened && outcome.Result == ReviewTriggerResult.NewRound)
                            await service.RequestRoundAsync(tracked.RunId, null, PollerActor, null, ct, pr, reopen: true);
                        return true;
                    });
                    tally.Refreshed++;
                }, ct);
            }
            // A group whose runs were all skipped (their repository is gone) did nothing worth reporting per pass.
            if (tally.Refreshed > 0 || tally.Commands > 0 || tally.Error is not null)
                results.Add(tally.ToDto());
        }
    }

    private static async Task<CodeHostPullRequest> ReadPrAsync(CodeHostBinding binding, string repositoryId, int number, CancellationToken ct)
    {
        var identity = CodeHostRepositoryIdentity.Parse(repositoryId);
        var pr = await binding.Host.GetPullRequestAsync(binding.Target with { PrNumber = number, Repository = identity }, ct);
        if (pr.Repository != identity)
            throw new CodeHostException(CodeHostFailureKind.NotFound, "The pull request belongs to a different repository identity.");
        return pr;
    }

    /// <summary>The PR, or null when the repository name now resolves to a different repository identity.</summary>
    private static async Task<CodeHostPullRequest?> TryReadPrAsync(CodeHostBinding binding, string repositoryId, int number, CancellationToken ct)
    {
        var identity = CodeHostRepositoryIdentity.Parse(repositoryId);
        var pr = await binding.Host.GetPullRequestAsync(binding.Target with { PrNumber = number, Repository = identity }, ct);
        return pr.Repository == identity ? pr : null;
    }

    private static CodeHostOpenPullRequest OpenPr(int number, CodeHostPullRequest pr) =>
        new(number, pr.Title, pr.AuthorLogin, pr.IsDraft, pr.BaseRef, pr.HeadSha, pr.Labels ?? [], pr.UpdatedAt ?? DateTime.MinValue)
            { AuthorAssociation = pr.AuthorAssociation, RequestedReviewers = pr.RequestedReviewers };

    private static ReviewTriggerFacts Facts(CodeHostPullRequest pr) =>
        new(pr.AuthorLogin, pr.IsDraft, pr.BaseRef, pr.Labels ?? [], pr.HeadSha, AuthorAssociation: pr.AuthorAssociation);

    private static bool SameHead(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static void ObserveChange(Tally tally, int number, CodeHostPullRequest pr, DateTime? fallback = null)
    {
        var closed = pr.State != CodeHostPullRequestState.Open;
        tally.Observe(number, closed ? ReviewTriggerChange.Close : ReviewTriggerChange.Head,
            pr.HeadSha, closed ? pr.ClosedAt ?? pr.UpdatedAt : pr.UpdatedAt ?? fallback);
    }

    private Task ApplyTrackedAsync(ReviewService service, ReviewPollingRepo repo, string repositoryId, Guid id, int number,
        CodeHostPullRequest pr, ReviewTriggerEvent evt, ReviewTriggerOutcome outcome, Tally tally, bool fromEvent, CancellationToken ct,
        bool afterDebounce = false)
    {
        var round = outcome.Result == ReviewTriggerResult.NewRound;
        var seconds = outcome.Effective.UpdateDebounceSeconds ?? 0;
        if (!afterDebounce && round && evt == ReviewTriggerEvent.Synchronize && seconds > 0)
        {
            if (!fromEvent && pr.UpdatedAt is { } updated && updated.AddSeconds(seconds) <= Now())
            {
                lock (_debounceGate)
                {
                    if (_pendingRefreshes.ContainsKey(id))
                        return Task.CompletedTask;
                }
            }
            else
            {
                if (!fromEvent)
                    ObserveChange(tally, number, pr);
                QueueRefresh(id, pr.HeadSha, pr.Repository?.Key, seconds, fromEvent, async token =>
                {
                    var repository = pr.Repository;
                    if (repository is null)
                        return;
                    var gate = state.GateForIdentity(repository.Key);
                    await gate.WaitAsync(token);
                    try
                    {
                        await using var scope = scopes.CreateAsyncScope();
                        var decisions = scope.ServiceProvider.GetRequiredService<IReviewTriggerStore>();
                        var overrides = await decisions.ActiveOverridesAsync(repository.Key, number, token);
                        var startRound = overrides.Count == 0;
                        await WithServiceAsync(PollerActor, async delayed =>
                        {
                            await Refresh(delayed, token, startRound, startRound ? null : ReviewBehindNotice.Overrides(overrides));
                            return true;
                        });
                    }
                    finally
                    {
                        gate.Release();
                    }
                });
                return Task.CompletedTask;
            }
        }

        return Refresh(service, ct, round);

        // CARD-2479 (GitHub #277): an update-only refresh while a debounced NewRound refresh for this head is queued tells the
        // service the round is coming, so it posts no "comment /antiphon recheck" notice. Otherwise it is told why no round
        // starts by itself, when the trigger policy says, so the notice can name the rule.
        async Task Refresh(ReviewService current, CancellationToken token, bool startRound, string? refusal = null)
        {
            // GitHub #273: an automatic round is budgeted like a start; past a round or spend budget the push only updates the run
            // (it shows as behind, and /antiphon recheck starts the round).
            if (startRound && evt is ReviewTriggerEvent.Synchronize or ReviewTriggerEvent.BaseMoved
                && await RoundBudgetReachedAsync(repo, repositoryId, id, number, pr.HeadSha, pr.BaseSha, evt, outcome, token) is { } budget)
                (startRound, refusal) = (false, budget);
            var startsIn = startRound ? null : PendingRoundStartsIn(id, pr.HeadSha);
            if (!startRound && startsIn is null)
                refusal ??= await RefusalAsync(repositoryId, number, pr.HeadSha, evt, outcome, token);
            await current.RefreshAsync(id, latest => ObserveChange(tally, number, latest), token,
                (_, started, sync) => tally.ObserveSync(number, new DateTimeOffset(started), sync),
                fresh: pr, updateOnly: !startRound, baseMoved: evt == ReviewTriggerEvent.BaseMoved, roundStartsIn: startsIn,
                refusal: startRound ? null : refusal);
        }
    }

    /// <summary>
    /// GitHub #277: why an update-only refresh starts no round, for the "behind" notice. A push or base-move decision that only updates
    /// the run is the refusal itself; for any other event of the tracked PR (a review, a comment) the head's recorded push decision
    /// says. Null when a round is coming for the head (the service sees that itself) or nothing is recorded.
    /// </summary>
    private async Task<string?> RefusalAsync(string repositoryId, int number, string head, ReviewTriggerEvent evt, ReviewTriggerOutcome outcome,
        CancellationToken ct)
    {
        if (evt is ReviewTriggerEvent.Synchronize or ReviewTriggerEvent.BaseMoved)
            return outcome.Result == ReviewTriggerResult.NewRound ? null : ReviewBehindNotice.Refusal(outcome);

        await using var scope = scopes.CreateAsyncScope();
        if (scope.ServiceProvider.GetService<IReviewTriggerStore>() is not { } decisions)
            return null;
        var recorded = await decisions.DecisionsAsync(ReviewRunScope.Instance, repositoryId, number, null, 20, ct);
        var push = recorded.FirstOrDefault(d => SameHead(d.HeadSha, head) && d.Event == nameof(ReviewTriggerEvent.Synchronize));
        return push is null || push.Result == nameof(ReviewTriggerResult.NewRound) ? null : push.Reason;
    }

    private async Task<string?> RoundBudgetReachedAsync(ReviewPollingRepo repo, string repositoryId, Guid runId, int number, string head,
        string baseSha, ReviewTriggerEvent evt, ReviewTriggerOutcome outcome, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        if (scope.ServiceProvider.GetService<IReviewTriggerStore>() is not { } decisions)
            return null;
        var work = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        await using var transaction = await work.BeginAsync(ct, joinExisting: false);
        var spent = await decisions.ReserveRoundAsync(ReviewTriggerBudgets.For(outcome, repositoryId, repo.Repo),
            DateOnly.FromDateTime(Now()), runId, evt == ReviewTriggerEvent.BaseMoved ? $"{head}@{baseSha}" : head, time.GetUtcNow(), ct);
        var reached = spent is null ? null : ReviewTriggerBudgets.RoundReached(outcome, spent);
        if (reached is not null)
            await RecordDecisionAsync(decisions, repo, repositoryId, number, head, evt, reached, ct);
        await transaction.CommitAsync(ct);
        return reached?.Reason;
    }

    /// <summary>
    /// CARD-2479: the time left before the queued debounced refresh for <paramref name="head"/> runs, or null when none is queued.
    /// Only a push that resolved <c>NewRound</c> queues one, so a queued refresh for the same head is a decided round.
    /// </summary>
    private TimeSpan? PendingRoundStartsIn(Guid id, string head)
    {
        lock (_debounceGate)
        {
            if (!_pendingRefreshes.TryGetValue(id, out var pending) || !SameHead(pending.Head, head))
                return null;
            var left = pending.Due - time.GetUtcNow();
            return left > TimeSpan.Zero ? left : TimeSpan.Zero;
        }
    }

    private void QueueRefresh(Guid id, string head, string? repositoryKey, int seconds, bool fromEvent, Func<CancellationToken, Task> refresh)
    {
        lock (_debounceGate)
        {
            var running = _pendingRefreshes.TryGetValue(id, out var previous);
            if (running && !fromEvent && SameHead(previous!.Head, head))
                return;
            var timer = previous?.Timer ?? CancellationTokenSource.CreateLinkedTokenSource(_refreshLifetime.Token);
            _pendingRefreshes[id] = new(time.GetUtcNow().AddSeconds(seconds), head, repositoryKey, refresh, timer);
            if (!running)
                _ = RunPendingRefreshAsync(id, timer);
        }
    }

    private void CancelPendingRefresh(Guid id)
    {
        lock (_debounceGate)
            if (_pendingRefreshes.Remove(id, out var pending))
                pending.Timer.Cancel();
    }

    private async Task RunPendingRefreshAsync(Guid id, CancellationTokenSource timer)
    {
        var ct = timer.Token;
        PendingRefresh? ran = null;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                PendingRefresh pending;
                TimeSpan delay;
                lock (_debounceGate)
                {
                    ct.ThrowIfCancellationRequested();
                    pending = _pendingRefreshes[id];
                    delay = pending.Due - time.GetUtcNow();
                    if (delay <= TimeSpan.Zero)
                        _pendingRefreshes.Remove(id);
                }

                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, time, ct);
                    continue;
                }

                ct.ThrowIfCancellationRequested();
                ran = pending;
                await pending.Refresh(ct);
                return;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Debounced refresh failed for review run {RunId}; announcing its head as behind, and the next pass retries", id);
            if (ran is not null)
                await AnnounceMissedRoundAsync(id, ran, ct);
        }
        finally
        {
            lock (_debounceGate)
                if (_pendingRefreshes.GetValueOrDefault(id)?.Timer == timer)
                    _pendingRefreshes.Remove(id);
            timer.Dispose();
        }
    }

    /// <summary>
    /// CARD-2479 (Review D-1): the debounced round for <paramref name="missed"/>'s head failed (not stopped by shutdown). An
    /// update-only refresh inside the debounce posted only a "round starts in" status for that head, so post the normal behind
    /// announcement now: the recheck notice (once, on first falling behind) and the behind status. A newer debounced refresh
    /// already queued for the run, or a round under way, keeps its own announcement. The poller's next pass retries the round.
    /// Shutdown posts nothing; the restarted poller's first pass refreshes the moved head.
    /// </summary>
    private async Task AnnounceMissedRoundAsync(Guid id, PendingRefresh missed, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || missed.Head.Length == 0)
            return;
        try
        {
            var gate = missed.RepositoryKey is { } key ? state.GateForIdentity(key) : null;
            if (gate is not null)
                await gate.WaitAsync(ct);
            try
            {
                lock (_debounceGate)
                {
                    if (_pendingRefreshes.ContainsKey(id))
                        return;
                }
                await WithServiceAsync(PollerActor, async service =>
                {
                    await service.AnnounceMissedRoundAsync(id, missed.Head, ct);
                    return true;
                });
            }
            finally
            {
                gate?.Release();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not announce the missed debounced round for review run {RunId}", id);
        }
    }
}
