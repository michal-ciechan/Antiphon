using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Review;

public sealed partial class ReviewPoller
{
    // Even stored settings above the API limit must stay well within Task.Delay's timer range.
    private static readonly TimeSpan MaxTimerSlice = TimeSpan.FromDays(7);
    private static readonly TimeSpan RefreshRetryDelay = TimeSpan.FromSeconds(1);

    private readonly object _debounceGate = new();
    private readonly Dictionary<Guid, RefreshWorker> _refreshWorkers = [];
    private readonly CancellationTokenSource _refreshLifetime = new();

    internal enum RefreshAdmission { Accepted, Closed, RunInline }

    internal sealed class RefreshAdmissionClosedException(CancellationToken token)
        : OperationCanceledException("Review debounce admission is closed.", token);

    private sealed class RefreshHeadReadException(Exception innerException)
        : Exception("The debounced refresh could not read the current PR head.", innerException);

    private sealed record PendingRefresh(DateTimeOffset Due, string Head, Func<CancellationToken, Task> Refresh, bool Retried = false);

    private sealed class RefreshWorker
    {
        public PendingRefresh? Pending { get; set; }
        public string? FiringHead { get; set; }
        public TaskCompletionSource Wake { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public override Task StopAsync(CancellationToken cancellationToken)
    {
        _refreshLifetime.Cancel();
        return base.StopAsync(cancellationToken);
    }

    public override void Dispose()
    {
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
                    Tracked = current.RelevantRuns(route.RepositoryId, action.PrNumber, action.Branch),
                };
            }
            var tally = new Tally(route.Repo.Repo, "event", ledger);
            foreach (var tracked in route.Tracked)
                await ApplyPrEventAsync(route, tracked.Pr, tracked, action, evt, tally, capturedHead: null, ct);

            if (route.Tracked.Count == 0 && action.PrNumber is { } number)
                await ApplyPrEventAsync(route, number, null, action, evt, tally, capturedHead: null, ct);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task ApplyPrEventAsync(ReviewTriggerRoute route, int number, ReviewTrackedPr? tracked,
        ReviewTriggerAction action, ReviewWebhookEvent? evt, Tally tally, string? capturedHead, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var decisions = services.GetRequiredService<IReviewTriggerStore>();
        var repo = route.Repo;
        var router = services.GetRequiredService<CodeHostRouter>();
        var binding = router.Resolve(repo.Host, repo.Repo, number, null, null);
        var trigger = ReviewWebhookEvents.Trigger(action);
        var trackedState = tracked?.State ?? ReviewTrackedState.None;
        var hint = ReviewWebhookEvents.Facts(evt);
        if (hint.AuthorLogin.Length == 0 && tracked is not null)
            hint = hint with { AuthorLogin = tracked.AuthorLogin };
        var comment = ReviewWebhookEvents.Comment(evt, number);
        var command = comment is null ? null : ReviewCommand.Parse(comment.Body, options.Value.Prefix);
        if (command is { IsPolicyCommand: false } && !TrustedAssociations.Contains(comment!.AuthorAssociation))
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

        var pr = capturedHead is null
            ? await ReadPrAsync(binding, route.RepositoryId, number, ct)
            : await ReadMatchingRefreshHeadAsync(binding, route.RepositoryId, number, capturedHead, ct);
        if (pr is null)
            return;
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
                if (await decisions.ReserveRunAsync(ReviewTriggerBudgets.For(outcome, route.RepositoryId, repo.Repo),
                    DateOnly.FromDateTime(Now()), ct) is { } spent)
                {
                    if ((await store.LatestRunsAsync(repo.Host, route.RepositoryId, ct)).GetValueOrDefault(number) is
                        { Status: not (ReviewRunStatus.Closed or ReviewRunStatus.Merged) })
                        return;
                    outcome = ReviewTriggerBudgets.Reached(outcome, spent);
                }
                else
                {
                    var run = await WithClaimedServiceAsync(store, PollerActor, s => s.CreateRunAsync(
                        new CreateReviewRunRequest(repo.Host, repo.Repo, number), "opened", null, route.RepositoryId, ct, fresh: pr), ct);
                    if (run.Existing)
                        return;
                    runId = run.Id;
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
                await ApplyTrackedAsync(service, tracked.RunId, number, binding.Target, pr, trigger, outcome, tally,
                    fromEvent: true, afterDebounce: capturedHead is not null, ct);
            }
            return true;
        });

        async Task<bool> DeferEventRefreshAsync(string head)
        {
            if (capturedHead is not null || string.IsNullOrWhiteSpace(head)
                || tracked is not { State: ReviewTrackedState.Open } || trigger != ReviewTriggerEvent.Synchronize
                || outcome.Result != ReviewTriggerResult.NewRound || outcome.Effective.UpdateDebounceSeconds is not (> 0 and var seconds))
                return false;

            await RecordDecisionAsync(decisions, repo, route.RepositoryId, number, head, trigger, outcome, ct);
            var queued = QueueRefresh(tracked.RunId, head, seconds, fromEvent: true, async token =>
            {
                var gate = state.GateForIdentity(route.RepositoryId);
                await gate.WaitAsync(token);
                try
                {
                    await ApplyPrEventAsync(route, number, tracked, action, evt, tally, head, token);
                }
                finally
                {
                    gate.Release();
                }
            });
            if (queued.Admission == RefreshAdmission.Closed)
                throw new RefreshAdmissionClosedException(_refreshLifetime.Token);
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
                            await ApplyTrackedAsync(service, tracked.RunId, tracked.Pr, binding.Target, pr, evt, outcome, tally,
                                fromEvent: false, afterDebounce: false, ct);
                        else if (evt == ReviewTriggerEvent.Reopened && outcome.Result == ReviewTriggerResult.NewRound)
                            await service.RequestRoundAsync(tracked.RunId, null, PollerActor, null, ct, pr, reopen: true);
                        return true;
                    });
                    tally.Refreshed++;
                }, ct);
            }
            // A group whose runs were all skipped (their repository is gone) did nothing worth reporting per pass.
            if (tally.Refreshed > 0 || tally.Error is not null)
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

    // Delayed callers hold the repository gate from this read through the refresh.
    private async Task<CodeHostPullRequest?> ReadMatchingRefreshHeadAsync(CodeHostBinding binding, string repositoryId,
        int number, string capturedHead, CancellationToken ct)
    {
        CodeHostPullRequest current;
        try
        {
            current = await ReadPrAsync(binding, repositoryId, number, ct);
            if (string.IsNullOrWhiteSpace(current.HeadSha))
                throw new CodeHostException(CodeHostFailureKind.Unavailable, "The live pull request did not include a head SHA.");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            throw new RefreshHeadReadException(ex);
        }

        if (SameHead(current.HeadSha, capturedHead))
            return current;

        logger.LogDebug("Dropped debounced refresh for {RepositoryId}#{Pr}: captured head {CapturedHead} differs from current head {CurrentHead}",
            repositoryId, number, capturedHead, current.HeadSha);
        return null;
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
            { AuthorAssociation = pr.AuthorAssociation };

    private static ReviewTriggerFacts Facts(CodeHostPullRequest pr) =>
        new(pr.AuthorLogin, pr.IsDraft, pr.BaseRef, pr.Labels ?? [], pr.HeadSha, AuthorAssociation: pr.AuthorAssociation);

    private static bool SameHead(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static void ObserveChange(Tally tally, int number, CodeHostPullRequest pr, DateTime? fallback = null)
    {
        var closed = pr.State != CodeHostPullRequestState.Open;
        tally.Observe(number, closed ? ReviewTriggerChange.Close : ReviewTriggerChange.Head,
            pr.HeadSha, closed ? pr.ClosedAt ?? pr.UpdatedAt : pr.UpdatedAt ?? fallback);
    }

    private Task ApplyTrackedAsync(ReviewService service, Guid id, int number, CodeHostTarget target, CodeHostPullRequest pr,
        ReviewTriggerEvent evt, ReviewTriggerOutcome outcome, Tally tally, bool fromEvent, bool afterDebounce, CancellationToken ct)
    {
        var round = outcome.Result == ReviewTriggerResult.NewRound;
        var seconds = outcome.Effective.UpdateDebounceSeconds ?? 0;
        if (!afterDebounce && round && evt == ReviewTriggerEvent.Synchronize && seconds > 0)
        {
            var overdue = !fromEvent && pr.UpdatedAt is { } updated && updated.AddSeconds(seconds) <= Now();
            var queued = QueueRefresh(id, pr.HeadSha, seconds, fromEvent, async token =>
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
                    var binding = scope.ServiceProvider.GetRequiredService<CodeHostRouter>()
                        .Resolve(target.Kind, target.Repo, number, null, null);
                    await WithServiceAsync(PollerActor, async delayed =>
                    {
                        if (await ReadMatchingRefreshHeadAsync(binding, repository.Key, number, pr.HeadSha, token) is { } current)
                            await Refresh(delayed, current, startRound, token);
                        return true;
                    });
                }
                finally
                {
                    gate.Release();
                }
            }, overdue);
            if (queued.Admission == RefreshAdmission.Closed)
                throw new RefreshAdmissionClosedException(_refreshLifetime.Token);
            if (queued.Admission == RefreshAdmission.Accepted)
            {
                if (!fromEvent && !overdue)
                    ObserveChange(tally, number, pr);
                return Task.CompletedTask;
            }
        }

        return Refresh(service, pr, round, ct);

        Task Refresh(ReviewService current, CodeHostPullRequest fresh, bool startRound, CancellationToken token) =>
            current.RefreshAsync(id, latest => ObserveChange(tally, number, latest), token,
                (_, started, sync) => tally.ObserveSync(number, new DateTimeOffset(started), sync),
                fresh: fresh, updateOnly: !startRound, baseMoved: evt == ReviewTriggerEvent.BaseMoved);
    }

    internal bool HasRefreshWorker(Guid id, string? firingHead = null)
    {
        lock (_debounceGate)
            return _refreshWorkers.TryGetValue(id, out var worker)
                && (firingHead is null || SameHead(worker.FiringHead, firingHead));
    }

    // Event             | Idle                 | Waiting                     | Firing (claimed request)
    // Admit earlier     | Start owner          | Replace and signal          | Queue and signal for same owner
    // Admit later       | Start owner          | Replace and signal          | Queue and signal for same owner
    // Timer expires     | No active timer      | Re-read due, claim if ready | No active timer
    // Registration fails| No registration      | Log, wait for retry         | No registration
    // Live head read    | No refresh           | No refresh before deadline  | Within repo gate: match fires, mismatch drops
    // Head read fails   | No refresh           | No refresh before deadline  | Retry once after backoff if still current work
    // Admit in backoff  | No backoff           | Update pending deadline     | No backoff
    // Stop or dispose   | Close admission      | Cancel and release owner    | Cancel and discard queued work on exit
    // Closed admission  | Reject               | Reject                      | Reject
    //
    // Poll admission    | No worker            | A pending                   | A firing (may also have a pending head)
    // B is overdue      | Refresh inline       | Replace with due B          | Queue due B, or keep B's pending deadline
    // B within debounce | Start timed owner    | Replace with timed B        | Queue timed B, or keep B's pending deadline
    // A is overdue      | Refresh inline       | Keep A's deadline           | Drop any conflicting pending head
    // A within debounce | Start timed owner    | Keep A's deadline           | Queue timed A, or keep A's pending deadline
    //
    // Admission and claiming a due request share the gate. Claiming clears Pending while
    // retaining the owner through the callback, so admission during a refresh queues the
    // next request without starting a competing worker. An observation of C supersedes
    // pending B, while seeing B again preserves its deadline.
    internal (RefreshAdmission Admission, Task? Worker) QueueRefresh(
        Guid id, string head, int seconds, bool fromEvent, Func<CancellationToken, Task> refresh, bool overdue = false)
    {
        RefreshWorker worker;
        lock (_debounceGate)
        {
            if (_refreshLifetime.IsCancellationRequested)
                return (RefreshAdmission.Closed, null);

            var existing = _refreshWorkers.GetValueOrDefault(id);
            if (overdue && existing is null)
                return (RefreshAdmission.RunInline, null);
            if (!fromEvent && existing is not null)
            {
                if (existing.Pending is { } previous && SameHead(previous.Head, head))
                    return (RefreshAdmission.Accepted, null);
                if (overdue && SameHead(existing.FiringHead, head))
                {
                    existing.Pending = null;
                    return (RefreshAdmission.Accepted, null);
                }
            }

            worker = existing ?? new RefreshWorker();
            worker.Pending = new(time.GetUtcNow().AddSeconds(overdue ? 0 : seconds), head, refresh);
            worker.Wake.TrySetResult();
            if (existing is not null)
                return (RefreshAdmission.Accepted, null);
            _refreshWorkers.Add(id, worker);
        }
        return (RefreshAdmission.Accepted, RunPendingRefreshAsync(id, worker, _refreshLifetime.Token));
    }

    private async Task RunPendingRefreshAsync(Guid id, RefreshWorker worker, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            PendingRefresh pending;
            Task wake;
            TimeSpan remaining;
            lock (_debounceGate)
            {
                if (worker.Pending is not { } current)
                {
                    _refreshWorkers.Remove(id);
                    return;
                }

                pending = current;
                remaining = pending.Due - time.GetUtcNow();
                worker.FiringHead = null;
                if (remaining <= TimeSpan.Zero)
                {
                    worker.Pending = null;
                    worker.FiringHead = pending.Head;
                }

                if (worker.Wake.Task.IsCompleted)
                    worker.Wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
                wake = worker.Wake.Task;
            }

            try
            {
                if (remaining > TimeSpan.Zero)
                    await WaitForRefreshAsync(id, remaining > MaxTimerSlice ? MaxTimerSlice : remaining, wake, ct);
                else if (!ct.IsCancellationRequested)
                {
                    try
                    {
                        await pending.Refresh(ct);
                    }
                    catch (RefreshHeadReadException ex) when (!pending.Retried && !ct.IsCancellationRequested)
                    {
                        lock (_debounceGate)
                        {
                            if (worker.Pending is not null)
                                continue;
                            worker.FiringHead = null;
                            worker.Pending = pending with { Retried = true };
                        }

                        logger.LogWarning(ex.InnerException, "Debounced refresh head read failed for review run {RunId}; retrying", id);
                        await WaitForRetryAsync(ct);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Debounced refresh failed for review run {RunId}; reconciliation will retry", id);
            }
        }

        lock (_debounceGate)
            _refreshWorkers.Remove(id);
    }

    private async Task WaitForRefreshAsync(Guid id, TimeSpan slice, Task wake, CancellationToken ct)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            Task timer;
            try
            {
                timer = Task.Delay(slice, time, wait.Token);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Debounced refresh timer registration failed for review run {RunId}; retrying", id);
                // Admission still updates Pending. Retry pacing uses the system clock because the injected timer failed.
                await WaitForRetryAsync(ct);
                return;
            }

            var completed = await Task.WhenAny(timer, wake);
            await completed;
        }
        finally
        {
            // A replacement may leave most of a seven-day slice outstanding.
            wait.Cancel();
        }
    }

    private static async Task WaitForRetryAsync(CancellationToken ct)
    {
        var started = TimeProvider.System.GetTimestamp();
        var remaining = RefreshRetryDelay;
        do
        {
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Ceiling(remaining.TotalMilliseconds)), ct);
            remaining = RefreshRetryDelay - TimeProvider.System.GetElapsedTime(started);
        } while (remaining > TimeSpan.Zero);
    }
}
