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

    /// <summary>
    /// A debounced refresh. <paramref name="RepositoryKey"/> and <paramref name="Pr"/> name the lock its failure fallback takes (CARD-2479;
    /// GitHub #322: that PR's).
    /// </summary>
    private sealed record PendingRefresh(DateTimeOffset Due, string Head, string? RepositoryKey, int Pr, Func<CancellationToken, Task> Refresh,
        CancellationTokenSource Timer)
    {
        // A later delivery may replace the work while the first delivery's timer is still waiting.
        public CodeHostCallContext Calls { get; } = CodeHostCallContext.Current;
    }

    public override void Dispose()
    {
        if (!_refreshLifetime.IsCancellationRequested)
            _refreshLifetime.Cancel();
        base.Dispose();
    }

    /// <summary>
    /// An event for the tracked runs it touches (or its PR). GitHub #322: from the Kafka consumer (a <see cref="ReviewTriggerReceipt"/> is
    /// open) each affected PR's work goes to the refresh workers, under that PR's lock, and the consumer moves on; otherwise the event is
    /// handled here, holding the repository.
    /// </summary>
    internal async Task ApplyEventAsync(ReviewTriggerRoute route, ReviewTriggerAction action, ReviewWebhookEvent? evt, CancellationToken ct)
    {
        if (refreshes is not null && ReviewTriggerReceipt.Current is { } receipt)
        {
            // RouteAsync already selected the fan-out. Recheck each member only after acquiring its PR lease.
            var prs = route.Tracked.Select(tracked => tracked.Pr).Distinct().ToList();
            if (prs.Count == 0 && action.HeadSha is null && action.PrNumber is { } only)
                prs.Add(only);
            var (priority, coalesce) = RefreshLane(action);
            var reason = action.Action is { Length: > 0 } verb ? $"{action.EventType}.{verb}" : action.EventType;
            foreach (var pr in prs)
                receipt.Add(refreshes.EnqueueAsync(new ReviewRefreshKey(route.Repo.Host, route.RepositoryId, pr), priority, reason, coalesce,
                    token => ApplyQueuedEventAsync(route, pr, action, evt, token)));
            return;
        }

        await using var deliveries = ReviewApprovalPublisher.Defer(ct);
        using var repository = await state.GateForIdentity(route.RepositoryId).EnterAllAsync(ct);
        route = await CurrentRouteAsync(route, action, null, ct);
        var tally = new Tally(route.Repo.Repo, "event", ledger);
        foreach (var tracked in route.Tracked)
            await ApplyPrEventAsync(route, tracked.Pr, tracked, action, evt, tally, ct);

        if (route.Tracked.Count == 0 && action.HeadSha is null && action.PrNumber is { } number)
            await ApplyPrEventAsync(route, number, null, action, evt, tally, ct);
    }

    /// <summary>GitHub #322: one PR's share of an event, on its worker: the runs it touches are read again under the PR's lock.</summary>
    private async Task ApplyQueuedEventAsync(ReviewTriggerRoute route, int pr, ReviewTriggerAction action, ReviewWebhookEvent? evt,
        CancellationToken ct)
    {
        await using var deliveries = ReviewApprovalPublisher.Defer(ct);
        using var lease = await state.GateForIdentity(route.RepositoryId).EnterPrAsync(pr, ct);
        route = await CurrentRouteAsync(route, action, pr, ct);
        var tally = new Tally(route.Repo.Repo, "event", ledger);
        foreach (var run in route.Tracked)
            await ApplyPrEventAsync(route, pr, run, action, evt, tally, ct);
        if (route.Tracked.Count == 0 && action.HeadSha is null && action.PrNumber == pr)
            await ApplyPrEventAsync(route, pr, null, action, evt, tally, ct);
    }

    private async Task<ReviewTriggerRoute> CurrentRouteAsync(ReviewTriggerRoute route, ReviewTriggerAction action,
        int? workerPr, CancellationToken ct)
    {
        if (policy is null)
            return workerPr is null ? route : route with { Tracked = route.Tracked.Where(r => r.Pr == workerPr).ToArray() };
        var current = await policy.GetAsync(ct);
        return route with
        {
            Enrolled = policy.IsEventEnrolled(current, route.RepositoryId),
            Tracked = current.RelevantRuns(route.RepositoryId, action.PrNumber, action.Branch, action.HeadSha, workerPr),
        };
    }

    /// <summary>
    /// GitHub #322: a base-branch push and a completed check are background work, sharing one waiting item on the
    /// PR's lane (a burst leaves one); a PR event, a comment or command and a review go first, in order.
    /// </summary>
    internal static (ReviewRefreshPriority Priority, string? Coalesce) RefreshLane(ReviewTriggerAction action) => action.EventType switch
    {
        "push" => (ReviewRefreshPriority.Background, "base"),
        "check_run" or "check_suite" or "status" => (ReviewRefreshPriority.Background, "checks"),
        _ => (ReviewRefreshPriority.Foreground, null),
    };

    private async Task ApplyPrEventAsync(ReviewTriggerRoute route, int number, ReviewTrackedPr? tracked,
        ReviewTriggerAction action, ReviewWebhookEvent? evt, Tally tally, CancellationToken ct, bool afterDebounce = false)
    {
        // GitHub #324: one pull request's share of an event reads through one scope (a refresh it starts shares it), and a fresh
        // pull_request event's payload answers that pull request's read, with no API call.
        using var reads = CodeHostCallContext.Current.Reads is null ? CodeHostCallContext.PullRequestReads() : null;
        if (prStates?.FreshPayload(evt, number) is { } payload)
            CodeHostCallContext.Current.Reads?.Remember(CodeHostReadScope.PayloadKey(route.RepositoryId, number), payload, time.GetUtcNow());
        await ApplyPrEventCoreAsync(route, number, tracked, action, evt, tally, ct, afterDebounce);
        // GitHub #334: an approval (or a dismissed review) on the code host is a gate input as well as a thread refresh. It is recorded as its
        // own trigger decision, so the head's UpdateRun row does not swallow it.
        if (action.HostReview is { } review && tracked is { State: ReviewTrackedState.Open })
        {
            using var attribution = CodeHostCallContext.Trigger(action, tracked.RunId);
            await ApplyHostReviewAsync(route, number, tracked, review, ct);
        }
    }

    /// <summary>
    /// GitHub #334: plans what the approval does (as the poller), approves the gate as the approver when it decides it (the decision API's
    /// checks apply: not the author, the repo permission, a moved head at the bot-round-limit gate), and shows it on the gate instead when
    /// the decision is refused.
    /// </summary>
    private async Task ApplyHostReviewAsync(ReviewTriggerRoute route, int number, ReviewTrackedPr tracked, ReviewHostReviewHint review,
        CancellationToken ct)
    {
        var plan = await WithServiceAsync(PollerActor, service => service.PlanHostApprovalAsync(tracked.RunId, review, ct));
        var reason = plan.Reason;
        if (plan is { ApproveGate: { } gateId, Note: { } note })
        {
            try
            {
                await WithServiceAsync(note.Login, service => service.DecideAsync(gateId, new GateDecisionRequest(ReviewGateDecision.Approve), note, ct));
            }
            catch (Exceptions.HttpException ex) when (ex.Code == "review_gate_decided")
            {
                reason = $"{plan.Reason}; the gate was already decided";
            }
            catch (Exceptions.HttpException ex)
            {
                var flagged = await WithServiceAsync(PollerActor, service => service.FlagHostApprovalAsync(gateId,
                    note with { Action = ReviewHostApproval.Flagged }, $"It could not decide the gate: {ex.Message}", ct));
                reason = $"{flagged.Reason} (approving was refused: {ex.Code})";
            }
        }

        await using var scope = scopes.CreateAsyncScope();
        var outcome = new ReviewTriggerOutcome(plan.Changed ? ReviewTriggerResult.UpdateRun : ReviewTriggerResult.Ignore, reason, null,
            new ReviewTriggerRuleSettings(), new Dictionary<string, ReviewRuleOrigin>(), []);
        await RecordDecisionAsync(scope.ServiceProvider.GetRequiredService<IReviewTriggerStore>(), route.Repo, route.RepositoryId, number,
            review.CommitSha ?? tracked.HeadSha, ReviewTriggerEvent.Approval, outcome, ct);
    }

    private async Task ApplyPrEventCoreAsync(ReviewTriggerRoute route, int number, ReviewTrackedPr? tracked,
        ReviewTriggerAction action, ReviewWebhookEvent? evt, Tally tally, CancellationToken ct, bool afterDebounce)
    {
        using var attribution = CodeHostCallContext.Trigger(action, tracked?.RunId);
        // A completed check reads the live PR. Refresh resolves the update policy if the head moved since this delivery.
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
        // GitHub #351: a comment that addresses the bot by name is a review request.
        if (comment is not null && command is null && comment.Body.Contains('@'))
            command = ReviewCommand.Parse(comment.Body, options.Value.Prefix, await MentionHandlesAsync(binding, ct), comment.AuthorLogin);
        if (command is { IsPolicyCommand: false, IsFindingCommand: false, IsMention: false } && !TrustedAssociations.Contains(comment!.AuthorAssociation))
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

        var original = trigger;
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

        // GitHub #354: an opened (or ready, reopened, labeled) event handled after the PR closed keeps its own event when the rules would
        // have started a review, so the decision shows the review the lag cost.
        if (pr.State != CodeHostPullRequestState.Open && trackedState == ReviewTrackedState.None && ReviewLateEvents.StartCapable(original))
        {
            var would = Decide(route.Enrolled, trackedState, facts, original, rules, overrides: overrides);
            if (would.NeedsChangedPaths)
            {
                var filter = new ReviewPollingRepo
                {
                    IncludePaths = would.Effective.IncludePaths!.ToList(),
                    ExcludePaths = would.Effective.ExcludePaths!.ToList(),
                    PathMatch = would.Effective.PathMatch!,
                };
                var passes = await PassesPathFilterAsync(binding with { Target = binding.Target with { Repository = pr.Repository } },
                    filter, state.For(repo), open, ct);
                would = Decide(route.Enrolled, trackedState, facts, original, rules, passes, overrides);
            }
            if (would.Result == ReviewTriggerResult.StartRun)
            {
                trigger = original;
                outcome = would with
                {
                    Result = ReviewTriggerResult.Ignore,
                    Reason = ReviewLateEvents.Reason(original, pr.State, evt?.ProducedAt, pr.ClosedAt is { } closedAt
                        ? new DateTimeOffset(DateTime.SpecifyKind(closedAt, DateTimeKind.Utc)) : null, time.GetUtcNow()),
                };
            }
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

            // GitHub #308: the hold is kept on the run; past the maximum wait (or with the run gone) the round starts now.
            var now = Now();
            if (await HoldRoundAsync(tracked.RunId, head, now, PushedBy(evt), seconds, outcome.Effective.UpdateDebounceMaxSeconds, ct) is not { } due
                || due <= now)
                return false;
            await RecordDecisionAsync(decisions, repo, route.RepositoryId, number, head, trigger, outcome, ct);
            QueueRefresh(tracked.RunId, head, route.RepositoryId, number, new DateTimeOffset(due, TimeSpan.Zero), reset: true, async token =>
            {
                await using var deliveries = ReviewApprovalPublisher.Defer(token);
                using var lease = await state.GateForIdentity(route.RepositoryId).EnterPrAsync(number, token);
                try
                {
                    if (await RoundStillPendingAsync(tracked.RunId, head, token))
                        await ApplyPrEventAsync(route, number, tracked, action, evt, tally, token, afterDebounce: true);
                }
                finally
                {
                    await ReleaseRoundAsync(tracked.RunId, head, token);
                }
            });
            // The pushed head gets its pending status now ("starts at 15:20 UTC"), not only when another event refreshes the run.
            await WithServiceAsync(PollerActor, async service =>
            {
                await service.RefreshAsync(tracked.RunId, latest => ObserveChange(tally, number, latest), ct, updateOnly: true,
                    roundStartsIn: PendingRoundStartsIn(tracked.RunId, head));
                return true;
            });
            return true;
        }
    }

    private async Task ReconcileTrackedAsync(ReviewTriggerSnapshot.Snapshot snapshot, string trigger,
        List<ReviewPollingRepoPassDto> results, CancellationToken ct)
    {
        foreach (var group in snapshot.TrackedRuns.Where(r => !policy!.IsEventEnrolled(snapshot, r.RepositoryId)).GroupBy(r => (r.RepositoryId, r.Repo)))
        {
            // Configured polling has released its gates. Order this group's reads and notice edits with manual rounds.
            await using var deliveries = ReviewApprovalPublisher.Defer(ct);
            using var lease = await state.GateForIdentity(group.Key.RepositoryId).EnterAllAsync(ct);
            var repo = new ReviewPollingRepo { Repo = group.Key.Repo };
            var tally = new Tally(repo.Repo, trigger, ledger);
            await using var repoScope = scopes.CreateAsyncScope();
            var latest = await repoScope.ServiceProvider.GetRequiredService<IReviewPollingStore>().LatestRunsAsync(repo.Host, group.Key.RepositoryId, ct);
            foreach (var tracked in group)
            {
                await ActAsync(tally, $"#{tracked.Pr}", async () =>
                {
                    // GitHub #324: each pull request reads through its own scope.
                    using var reads = CodeHostCallContext.PullRequestReads();
                    using var runCalls = CodeHostCallContext.Poll(tracked.RunId);
                    if (await ReconcileOneAsync(repo, tracked, latest.GetValueOrDefault(tracked.Pr), tally, ct))
                        tally.Refreshed++;
                }, ct);
            }
            // A group whose runs were all skipped (their repository is gone) did nothing worth reporting per pass.
            if (tally.Refreshed > 0 || tally.Commands > 0 || tally.Error is not null)
                results.Add(tally.ToDto());
        }
    }

    /// <summary>
    /// One tracked pull request's reconcile: read it (or take <paramref name="known"/>), then decide and apply as an event would. False
    /// when it was left alone (its repository is gone, the run is no longer the latest, a closed run's PR is still closed).
    /// GitHub #324: shared by the poll pass and the daily reconcile.
    /// </summary>
    private async Task<bool> ReconcileOneAsync(ReviewPollingRepo repo, ReviewTrackedPr tracked, ReviewPollingRunHead? run, Tally tally,
        CancellationToken ct, CodeHostPullRequest? known = null)
    {
        await using var scope = scopes.CreateAsyncScope();
        var binding = scope.ServiceProvider.GetRequiredService<CodeHostRouter>()
            .Resolve(repo.Host, repo.Repo, tracked.Pr, null, null);
        if ((known ?? await TryReadPrAsync(binding, tracked.RepositoryId, tracked.Pr, ct)) is not { } pr)
        {
            // The name now resolves to a different repository (deleted and recreated, or transferred): the
            // run's own repository is gone, so say so once and leave the run alone rather than fail every pass.
            if (_reportedUnboundRuns.TryAdd(tracked.RunId, 0))
                logger.LogInformation("Reconciliation skipped tracked review {RunId} for {Repo}#{Pr}: the name now belongs to a different repository.",
                    tracked.RunId, repo.Repo, tracked.Pr);
            return false;
        }
        if (run?.Id != tracked.RunId)
            return false;
        if (tracked.State == ReviewTrackedState.ClosedWithPr && pr.State != CodeHostPullRequestState.Open)
            return false;
        if (pr.State == CodeHostPullRequestState.Open && pr.RequestedReviewers.Count > 0)
        {
            var services = scope.ServiceProvider;
            var audited = services.GetRequiredService<CodeHostRouter>().AuditWrites(
                binding with { Target = binding.Target with { Repository = pr.Repository } });
            // The group's repository lease (above) already orders this with commands and manual rounds.
            if (await ReconcileRequestAsync(services.GetRequiredService<IReviewPollingStore>(),
                services.GetRequiredService<IReviewTriggerStore>(), services.GetRequiredService<IUnitOfWork>(),
                audited, repo, tracked.RepositoryId, OpenPr(tracked.Pr, pr), run, tally, ct, enrolled: false))
                return false;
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
        return true;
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

    // Lets an interleaving test release the in-flight host write once a second request is waiting.
    internal Action<string>? BeforeSyncWait { get; set; }

    // Sync and catch-up join the same critical section as a pause (GitHub #322: the PR's lock; the whole repository when the PR is
    // unknown). Polling and check deliveries already hold it.
    internal Task<IDisposable> EnterSyncAsync(string repositoryId, int? pr, CancellationToken ct)
    {
        var gate = state.GateForIdentity(repositoryId);
        var lease = pr is { } number ? gate.EnterPrAsync(number, ct) : gate.EnterAllAsync(ct);
        if (!lease.IsCompleted)
            BeforeSyncWait?.Invoke(repositoryId);
        return lease;
    }

    /// <summary>
    /// CARD-2554: a refresh that discovers a push or base move during intake has no prior trigger decision.
    /// Resolve the same tracked-PR rules, file facts, overrides and round budgets as a push delivery.
    /// Retrying a failure needs automatic updates enabled but spends no new round.
    /// </summary>
    internal async Task<string?> RefreshRefusalAsync(Guid runId, string repositoryId, int number, CodeHostBinding binding,
        CodeHostPullRequest pr, ReviewTriggerEvent trigger, bool retry, CancellationToken ct)
    {
        var repo = new ReviewPollingRepo { Host = binding.Target.Kind, Repo = binding.Target.Repo };
        var enrolled = policy is null || policy.IsEnrolled(await policy.GetAsync(ct), repositoryId, repo);
        var rules = await RulesAsync(repo, repositoryId, pr.AuthorLogin, ct);
        var facts = await FileFactsAsync(binding, repositoryId, number, Facts(pr), enrolled, ReviewTrackedState.Open, rules, pr, ct);
        await using var scope = scopes.CreateAsyncScope();
        var decisions = scope.ServiceProvider.GetRequiredService<IReviewTriggerStore>();
        var overrides = await decisions.ActiveOverridesAsync(repositoryId, number, ct);
        var outcome = Decide(enrolled, ReviewTrackedState.Open, facts, trigger, rules, overrides: overrides);
        if (!retry)
            await RecordDecisionAsync(decisions, repo, repositoryId, number, pr.HeadSha, trigger, outcome, ct);
        if (outcome.Result != ReviewTriggerResult.NewRound)
            return ReviewBehindNotice.Refusal(outcome);
        return retry ? null : await RoundBudgetReachedAsync(repo, repositoryId, runId, number, pr.HeadSha, pr.BaseSha, trigger, outcome, ct);
    }

    private async Task ApplyTrackedAsync(ReviewService service, ReviewPollingRepo repo, string repositoryId, Guid id, int number,
        CodeHostPullRequest pr, ReviewTriggerEvent evt, ReviewTriggerOutcome outcome, Tally tally, bool fromEvent, CancellationToken ct,
        bool afterDebounce = false)
    {
        var round = outcome.Result == ReviewTriggerResult.NewRound;
        var seconds = outcome.Effective.UpdateDebounceSeconds ?? 0;
        if (!afterDebounce && round && evt == ReviewTriggerEvent.Synchronize && seconds > 0)
        {
            // GitHub #308: the hold on the run decides. A pass that reads the head again leaves its time alone (a restart keeps the
            // original due time); a head first seen by a pass counts from the PR's update time, as before.
            var now = Now();
            var due = await service.HoldRoundAsync(id, pr.HeadSha, fromEvent ? now : pr.UpdatedAt ?? now, null, seconds,
                outcome.Effective.UpdateDebounceMaxSeconds, ct);
            if (due is { } at && at > now)
            {
                if (!fromEvent)
                    ObserveChange(tally, number, pr);
                QueueRefresh(id, pr.HeadSha, pr.Repository?.Key, number, new DateTimeOffset(at, TimeSpan.Zero), reset: fromEvent, async token =>
                {
                    var repository = pr.Repository;
                    if (repository is null)
                        return;
                    await using var deliveries = ReviewApprovalPublisher.Defer(token);
                    using var lease = await state.GateForIdentity(repository.Key).EnterPrAsync(number, token);
                    try
                    {
                        if (await RoundStillPendingAsync(id, pr.HeadSha, token))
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
                    }
                    finally
                    {
                        await ReleaseRoundAsync(id, pr.HeadSha, token);
                    }
                });
                return;
            }

            lock (_debounceGate)
            {
                // Due already: a queued refresh for this head is about to start it.
                if (_pendingRefreshes.TryGetValue(id, out var queued) && SameHead(queued.Head, pr.HeadSha))
                    return;
            }
        }

        await Refresh(service, ct, round);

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

    /// <summary>
    /// Queues the debounced refresh for <paramref name="head"/> at <paramref name="due"/> (GitHub #308: the run's persisted due time). A
    /// queued refresh for the same head stays unless <paramref name="reset"/> (a new push event).
    /// </summary>
    private void QueueRefresh(Guid id, string head, string? repositoryKey, int pr, DateTimeOffset due, bool reset, Func<CancellationToken, Task> refresh)
    {
        lock (_debounceGate)
        {
            var running = _pendingRefreshes.TryGetValue(id, out var previous);
            if (running && !reset && SameHead(previous!.Head, head))
                return;
            var timer = previous?.Timer ?? CancellationTokenSource.CreateLinkedTokenSource(_refreshLifetime.Token);
            _pendingRefreshes[id] = new(due, head, repositoryKey, pr, refresh, timer);
            if (!running)
                _ = RunPendingRefreshAsync(id, timer, timer.Token);
        }
    }

    private Task<DateTime?> HoldRoundAsync(Guid id, string head, DateTime pushedAt, string? pushedBy, int seconds, int? maxSeconds,
        CancellationToken ct) =>
        WithServiceAsync(PollerActor, service => service.HoldRoundAsync(id, head, pushedAt, pushedBy, seconds, maxSeconds, ct));

    private Task<bool> RoundStillPendingAsync(Guid id, string head, CancellationToken ct) =>
        WithServiceAsync(PollerActor, service => service.RoundStillPendingAsync(id, head, ct));

    /// <summary>
    /// GitHub #308: the debounced refresh ran (or failed): a round it did not start (refused, paused, a failed read) leaves nothing
    /// pending, so no stale timer shows; the behind status and notice say what to do. Shutdown releases nothing: the restart re-arms it.
    /// </summary>
    private async Task ReleaseRoundAsync(Guid id, string head, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            return;
        try
        {
            await WithServiceAsync(PollerActor, async service =>
            {
                await service.ReleaseRoundAsync(id, head, ct);
                return true;
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not clear the pending round of review run {RunId}.", id);
        }
    }

    /// <summary>GitHub #308: who pushed, from the webhook's <c>sender</c>.</summary>
    private static string? PushedBy(ReviewWebhookEvent? evt) =>
        evt is { Payload.ValueKind: System.Text.Json.JsonValueKind.Object } && evt.Payload.TryGetProperty("sender", out var sender)
        && sender.ValueKind == System.Text.Json.JsonValueKind.Object && sender.TryGetProperty("login", out var login)
        && login.ValueKind == System.Text.Json.JsonValueKind.String
            ? login.GetString()
            : null;

    /// <summary>
    /// GitHub #308: re-arms the pending rounds kept on the runs, each at its original due time, when the poller starts (a restart loses
    /// the in-memory timers). A round already due starts at once; one whose run took another round since starts nothing.
    /// </summary>
    internal async Task RearmPendingRoundsAsync(CancellationToken ct)
    {
        if (policy is null)
            return;
        var rows = await WithServiceAsync(PollerActor, service => service.PendingRoundsAsync(ct));
        var armed = 0;
        if (rows.Count == 0)
            return;
        var snapshot = await policy.GetAsync(ct);
        foreach (var row in rows)
        {
            if (snapshot.TrackedRuns.FirstOrDefault(r => r.RunId == row.RunId && r.State == ReviewTrackedState.Open) is not { } tracked)
                continue;
            QueueRefresh(row.RunId, row.Head, tracked.RepositoryId, tracked.Pr, new DateTimeOffset(row.DueAt, TimeSpan.Zero), reset: false,
                token => DueRoundAsync(tracked, row.Head, token));
            armed++;
        }
        if (armed > 0)
            logger.LogInformation("Re-armed {Count} pending review round(s) at their due times.", armed);
    }

    /// <summary>GitHub #308: a re-armed round falls due: read the PR, decide the push again, and start the round (or say why not).</summary>
    private async Task DueRoundAsync(ReviewTrackedPr tracked, string head, CancellationToken ct)
    {
        using var attribution = CodeHostCallContext.Refresh(tracked.RunId);
        await using var deliveries = ReviewApprovalPublisher.Defer(ct);
        using var lease = await state.GateForIdentity(tracked.RepositoryId).EnterPrAsync(tracked.Pr, ct);
        try
        {
            if (!await RoundStillPendingAsync(tracked.RunId, head, ct))
                return;
            var repo = new ReviewPollingRepo { Repo = tracked.Repo };
            var tally = new Tally(repo.Repo, "debounce", ledger);
            await using var scope = scopes.CreateAsyncScope();
            var binding = scope.ServiceProvider.GetRequiredService<CodeHostRouter>().Resolve(repo.Host, repo.Repo, tracked.Pr, null, null);
            if (await TryReadPrAsync(binding, tracked.RepositoryId, tracked.Pr, ct) is not { } pr)
                return;
            var decisions = scope.ServiceProvider.GetRequiredService<IReviewTriggerStore>();
            var evt = pr.State != CodeHostPullRequestState.Open ? ReviewTriggerEvent.Closed : ReviewTriggerEvent.Synchronize;
            var rules = await RulesAsync(repo, tracked.RepositoryId, pr.AuthorLogin, ct);
            var facts = await FileFactsAsync(binding, tracked.RepositoryId, tracked.Pr, Facts(pr), false, tracked.State, rules, pr, ct);
            var outcome = Decide(false, tracked.State, facts, evt, rules, overrides: await ActiveOverridesAsync(decisions, tracked.RepositoryId, tracked.Pr, ct));
            await RecordDecisionAsync(decisions, repo, tracked.RepositoryId, tracked.Pr, pr.HeadSha, evt, outcome, ct);
            // A head that moved while the server was down is a new push: it is held again from the PR's update time.
            await WithServiceAsync(PollerActor, async service =>
            {
                await ApplyTrackedAsync(service, repo, tracked.RepositoryId, tracked.RunId, tracked.Pr, pr, evt, outcome, tally, fromEvent: false, ct,
                    afterDebounce: SameHead(pr.HeadSha, head));
                return true;
            });
        }
        finally
        {
            await ReleaseRoundAsync(tracked.RunId, head, ct);
        }
    }

    private void CancelPendingRefresh(Guid id)
    {
        lock (_debounceGate)
            if (_pendingRefreshes.Remove(id, out var pending))
                pending.Timer.Cancel();
    }

    /// <summary>
    /// Waits for and runs the run's debounced refresh. <paramref name="ct"/> is <paramref name="timer"/>'s token: shutdown or a
    /// GitHub #307 review request (<see cref="CancelPendingRefresh"/>) cancels it.
    /// </summary>
    private async Task RunPendingRefreshAsync(Guid id, CancellationTokenSource timer, CancellationToken ct)
    {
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
                using var attribution = pending.Calls.Enter();
                await pending.Refresh(ct);
                return;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Debounced refresh failed for review run {RunId}; announcing its head as behind, and the next pass retries", id);
            if (ran is not null)
            {
                using var attribution = ran.Calls.Enter();
                await AnnounceMissedRoundAsync(id, ran, ct);
            }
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
            await using var deliveries = ReviewApprovalPublisher.Defer(ct);
            using var lease = missed.RepositoryKey is { } key ? await state.GateForIdentity(key).EnterPrAsync(missed.Pr, ct) : null;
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
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not announce the missed debounced round for review run {RunId}", id);
        }
    }
}
