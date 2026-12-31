using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.FileSystemGlobbing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// Code host polling (design 8.5, <c>Review:Polling</c>): there is no public webhook at home, so a
/// pass every interval turns code host state into review work. Per configured repo it reads the open
/// PRs and the PR conversation comments since its cursor (conditional GETs, so an unchanged listing is
/// a free 304), then:
/// <list type="number">
/// <item>acts on comment commands from <c>OWNER</c>, <c>MEMBER</c> or <c>COLLABORATOR</c>:
/// <c>/antiphon review [steer]</c> starts a run when the PR has none (or only a finished one) and
/// otherwise asks for a round with that steer (<c>ReviewService.RequestRoundAsync</c>);
/// <c>/antiphon recheck</c> is the same with no steer. <c>/antiphon check-fixes [steer]</c> checks
/// the latest run's findings without a round. Each gets an <c>eyes</c> reaction and a short
/// reply, both best effort;</item>
/// <item>starts a run for every open PR that matches the repo's filters and has no run;</item>
/// <item>refreshes a run whose PR head differs from the run's, or whose PR is no longer open. An
/// unchanged run is left alone, so a pass publishes nothing when nothing moved.</item>
/// </list>
/// A command is claimed by repository identity and comment id, and its review work (the run or round
/// with its <c>comment:&lt;id&gt;</c> marker) and its reply text are written in the claim's own
/// transaction, so a lost claim connection rolls the work back with it and the next owner never meets
/// work without its claim. The reply is sent after commit and a lost one is resent by a later pass.
/// On start the poller looks back only two intervals. One
/// repo's failure is logged and recorded in its pass result and never stops the others or the loop.
/// The last pass is kept in memory (<see cref="ReviewPollingState"/>).
/// </summary>
public sealed partial class ReviewPoller(
    IServiceScopeFactory scopes,
    ReviewPollingState state,
    IOptions<ReviewPollingSettings> options,
    TimeProvider time,
    ILogger<ReviewPoller> logger,
    ReviewTriggerHealth? triggers = null,
    ReviewTriggerLedger? ledger = null, ReviewTriggerSnapshot? policy = null, ReviewRefreshQueue? refreshes = null,
    ReviewPrStates? prStates = null, IOptions<ReviewCodeHostCallSettings>? callSettings = null,
    IOptions<ReviewTriggerSettings>? triggerSettings = null, IOptions<ReviewMentionReplySettings>? mentionReplies = null) : BackgroundService
{
    /// <summary>The <c>author_association</c> values whose commands are acted on.</summary>
    public static readonly IReadOnlySet<string> TrustedAssociations =
        new HashSet<string>(["OWNER", "MEMBER", "COLLABORATOR"], StringComparer.OrdinalIgnoreCase);

    /// <summary>The actor of runs the poller starts and refreshes on its own.</summary>
    public const string PollerActor = "antiphon";

    private const int MaxRememberedComments = 5000;

    /// <summary>Pending acknowledgements resent per repository pass (an availability bound, GH-56 D-4).</summary>
    internal const int MaxAcknowledgementsPerPass = 20;

    /// <summary>Sends of one stored reply before it is left with a warning.</summary>
    internal const int MaxAcknowledgementAttempts = 5;

    private readonly DateTime _startedAt = time.GetUtcNow().UtcDateTime;
    private readonly ConcurrentDictionary<string, CommentMemory> _comments = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, byte> _reportedUnboundRuns = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // CARD-2493: Review:Polling is live. Enabled is read every tick (the interval already was, CARD-2213), so turning polling on or
        // off needs no restart; while it is off the loop looks again every IntervalRecheck and runs no timed pass.
        await Task.Yield();
        // GitHub #308: the debounced rounds pending on the runs get their timers back, at their original due times.
        try
        {
            await RearmPendingRoundsAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not re-arm the pending review rounds; the next push or polling pass holds them again.");
        }
        bool? enabled = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            var on = options.Value.Enabled;
            if (on != enabled && (enabled is not null || !on))
                logger.LogInformation(on
                    ? "Review polling is on (Review:Polling:Enabled)."
                    : "Review polling is off (Review:Polling:Enabled); POST /api/review-polling/poll still runs a pass.");
            enabled = on;
            if (on)
            {
                try
                {
                    await PollOnceAsync("timer", stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "A review polling pass failed; the next interval retries.");
                }
            }

            try
            {
                if (on)
                    await WaitForNextPassAsync(stoppingToken);
                else
                    await Task.Delay(IntervalRecheck, time, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    /// <summary>The longest single wait before the poller re-reads its interval (CARD-2213).</summary>
    internal static readonly TimeSpan IntervalRecheck = TimeSpan.FromSeconds(30);

    /// <summary>
    /// GitHub #100: while webhook events flow from Kafka, polling is a slow reconciliation pass. CARD-2213: the wait runs in
    /// slices of at most <see cref="IntervalRecheck"/> and re-reads the interval each slice, so a consumer that stops or
    /// starts lagging during an hour-long wait brings the next pass forward to the normal interval.
    /// </summary>
    private async Task WaitForNextPassAsync(CancellationToken ct)
    {
        var passEnded = time.GetUtcNow();
        while (true)
        {
            var interval = triggers?.PollingInterval ?? options.Value.Interval;
            var remaining = passEnded + interval - time.GetUtcNow();
            if (remaining <= TimeSpan.Zero)
                return;
            await Task.Delay(remaining < IntervalRecheck ? remaining : IntervalRecheck, time, ct);
        }
    }

    /// <summary>
    /// One pass over the configured repositories in scope, with independent admission and history
    /// for each repository.
    /// </summary>
    public Task<ReviewPollingPassDto> PollOnceAsync(string trigger, CancellationToken ct) =>
        PollOnceAsync(trigger, null, ct);

    public async Task<ReviewPollingPassDto> PollOnceAsync(
        string trigger, IReadOnlyDictionary<ReviewPollingRepo, string>? repositoryGrants, CancellationToken ct)
    {
        using var attribution = CodeHostCallContext.Poll();
        var settings = options.Value;
        var started = Now();
        var results = new List<ReviewPollingRepoPassDto>();
        var snapshot = policy is null ? null : await policy.GetAsync(ct);
        var repositories = repositoryGrants?.Keys ?? (snapshot is null
            ? ReviewPollingState.ConfiguredRepositories(settings)
            : policy!.PollingRepositories(snapshot));
        foreach (var repo in repositories)
        {
            if (ct.IsCancellationRequested)
                break;

            results.Add(await PollConfiguredRepoAsync(repo, settings, trigger, repositoryGrants?.GetValueOrDefault(repo), ct));
        }
        if (repositoryGrants is null && snapshot is not null)
            await ReconcileTrackedAsync(snapshot, trigger, results, ct);
        return new ReviewPollingPassDto(trigger, started, Now(), !ct.IsCancellationRequested && results.All(r => r.Error is null), results);
    }

    /// <summary>GitHub #100: one repository's pass now, for an event that names it; the same admission and history as a timed pass.</summary>
    public Task<ReviewPollingRepoPassDto> PollRepositoryAsync(ReviewPollingRepo repo, string trigger, CancellationToken ct) =>
        PollConfiguredRepoAsync(repo, options.Value, trigger, null, ct);

    private async Task<ReviewPollingRepoPassDto> PollConfiguredRepoAsync(ReviewPollingRepo repo, ReviewPollingSettings settings, string trigger,
        string? grant, CancellationToken ct)
    {
        using var attribution = CodeHostCallContext.Poll();
        var repository = state.For(repo);
        await repository.Gate.WaitAsync(ct);
        repository.Start();
        try
        {
            var repoStart = Now();
            var (result, key) = await PollRepoAsync(repo, settings, trigger, grant, repository, ct);
            var completed = new ReviewPollingPassDto(trigger, repoStart, Now(), result.Error is null, [result]);
            repository.Record(completed, key);
            return result;
        }
        finally
        {
            repository.Finish();
            repository.Gate.Release();
        }
    }

    private async Task<(ReviewPollingRepoPassDto Result, string? RepositoryKey)> PollRepoAsync(
        ReviewPollingRepo repo, ReviewPollingSettings settings, string trigger, string? grantedKey,
        ReviewPollingState.RepositoryState repositoryState, CancellationToken ct)
    {
        var name = repo.Repo.Trim();
        var tally = new Tally(name, trigger, repo.Host == ReviewHost.GitHub ? ledger : null);
        string? repositoryKey = null;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<IReviewPollingStore>();
            var work = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
            var router = scope.ServiceProvider.GetRequiredService<CodeHostRouter>();
            var binding = router.AuditWrites(router.Resolve(repo.Host, name, null, null, null));
            if (!binding.Host.Capabilities.CanListPullRequests)
                throw new CodeHostException(CodeHostFailureKind.Unsupported, $"The {repo.Host} code host cannot list pull requests, so {name} cannot be polled.");

            var repository = await binding.Host.GetRepositoryIdentityAsync(binding.Target, ct)
                ?? throw new CodeHostException(CodeHostFailureKind.Rejected, "The repository identity could not be verified.");
            repositoryKey = repository.Key;
            if (grantedKey is not null && repositoryKey != grantedKey)
                throw new CodeHostException(CodeHostFailureKind.Rejected, "The configured repository identity changed.");
            if (policy is not null)
            {
                var snapshot = await policy.GetAsync(ct);
                var enrolled = snapshot.ByName(repo.Host, name);
                if (ReviewTriggerSnapshot.HasEnrollment(enrolled) && enrolled!.RepositoryId != repositoryKey)
                    throw new CodeHostException(CodeHostFailureKind.Rejected, "The enrolled repository identity changed.");
                policy.Identify(repo, repositoryKey);
                if (!policy.IsEnrolled(snapshot, repositoryKey, repo))
                    return (tally.ToDto(), repositoryKey);
            }
            repositoryState.Identify(repositoryKey);
            binding = binding with { Target = binding.Target with { Repository = repository } };
            using (await state.GateForIdentity(repositoryKey).EnterAllAsync(ct))
                await PollVerifiedRepositoryAsync(store, scope.ServiceProvider.GetService<IReviewTriggerStore>(), work, binding, repo, name, repositoryKey, settings, repositoryState, tally, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            tally.Error = "The pass was cancelled before it finished this repo.";
        }
        catch (Exception ex)
        {
            tally.Error = Describe(ex);
            logger.LogWarning(ex, "Polling {Repo} failed: {Error}", name, tally.Error);
        }

        return (tally.ToDto(), repositoryKey);
    }

    private async Task PollVerifiedRepositoryAsync(IReviewPollingStore store, IReviewTriggerStore? decisions, IUnitOfWork work, CodeHostBinding binding, ReviewPollingRepo repo,
        string name, string repositoryKey, ReviewPollingSettings settings, ReviewPollingState.RepositoryState repositoryState, Tally tally, CancellationToken ct)
    {
        var open = (await binding.Host.ListOpenPullRequestsAsync(binding.Target, ct)).GroupBy(p => p.Number).ToDictionary(g => g.Key, g => g.First());
        await ReportUnboundRunsAsync(store, repo.Host, name, ct);
        tally.Open = open.Count;
        await HandleCommentsAsync(store, decisions, work, binding, repo, name, repositoryKey, open, settings, tally, ct);

        var existing = await store.LatestRunsAsync(repo.Host, repositoryKey, ct);
        var requestsHandled = false;
        foreach (var listed in open.Values.Where(pr => pr.RequestedReviewers.Count > 0))
        {
            await ActAsync(tally, $"#{listed.Number} review request", async () =>
            {
                if (await ReconcileRequestAsync(store, decisions, work, binding, repo, repositoryKey, listed,
                    existing.GetValueOrDefault(listed.Number), tally, ct))
                    requestsHandled = true;
            }, ct);
        }
        if (requestsHandled)
            existing = await store.LatestRunsAsync(repo.Host, repositoryKey, ct);
        if (policy is not null)
        {
            var tracking = await policy.GetAsync(ct);
            foreach (var closed in tracking.TrackedRuns.Where(r => r.RepositoryId == repositoryKey
                         && r.State == ReviewTrackedState.ClosedWithPr && open.ContainsKey(r.Pr)))
            {
                await ActAsync(tally, $"#{closed.Pr} reopened", async () =>
                {
                    var pr = await ReadPrAsync(binding, repositoryKey, closed.Pr, ct);
                    if (pr.State != CodeHostPullRequestState.Open)
                        return;
                    var rules = await RulesAsync(repo, repositoryKey, pr.AuthorLogin, ct);
                    var facts = await FileFactsAsync(binding, repositoryKey, closed.Pr, Facts(pr), true, closed.State, rules, pr, ct);
                    var outcome = Decide(true, closed.State, facts, ReviewTriggerEvent.Reopened, rules,
                        overrides: await ActiveOverridesAsync(decisions, repositoryKey, closed.Pr, ct));
                    await RecordDecisionAsync(decisions, repo, repositoryKey, closed.Pr, pr.HeadSha, ReviewTriggerEvent.Reopened, outcome, ct);
                    if (outcome.Result != ReviewTriggerResult.NewRound)
                        return;
                    await WithServiceAsync(PollerActor, s => s.RequestRoundAsync(closed.RunId, null, PollerActor, null, ct, pr, reopen: true));
                    tally.Refreshed++;
                }, ct);
            }
        }
        foreach (var gone in repositoryState.PathVerdicts.Keys.Where(n => !open.ContainsKey(n)).ToList())
            repositoryState.PathVerdicts.TryRemove(gone, out _);
        foreach (var pr in open.Values.Where(p => !existing.ContainsKey(p.Number)).OrderBy(p => p.Number).ToList())
        {
            await ActAsync(tally, $"#{pr.Number}", async () =>
            {
                var rules = await RulesAsync(repo, repositoryKey, pr.AuthorLogin, ct);
                var facts = await FileFactsAsync(binding, repositoryKey, pr.Number, Facts(pr), true,
                    ReviewTrackedState.None, rules, null, ct);
                const ReviewTriggerEvent trigger = ReviewTriggerEvent.Opened;
                var overrides = await ActiveOverridesAsync(decisions, repositoryKey, pr.Number, ct);
                var outcome = Decide(true, ReviewTrackedState.None, facts, trigger, rules, overrides: overrides);
                if (outcome.NeedsSkipReason)
                    await RequestSkipReasonAsync(store, work, binding, repositoryKey, pr.Number, facts.HeadSha, outcome, ct);
                if (outcome.NeedsChangedPaths)
                {
                    var filter = new ReviewPollingRepo
                    {
                        IncludePaths = outcome.Effective.IncludePaths!.ToList(),
                        ExcludePaths = outcome.Effective.ExcludePaths!.ToList(),
                        PathMatch = outcome.Effective.PathMatch!,
                    };
                    var passes = await PassesPathFilterAsync(binding, filter, repositoryState, pr, ct);
                    outcome = Decide(true, ReviewTrackedState.None, facts, trigger, rules, passes, overrides);
                }
                if (outcome.PathFiltered)
                    tally.PathSkipped++;

                if (outcome.Result != ReviewTriggerResult.StartRun)
                {
                    await RecordDecisionAsync(decisions, repo, repositoryKey, pr.Number, facts.HeadSha, trigger, outcome, ct);
                    return;
                }

                Guid? runId = null;
                await using (var transaction = await work.BeginAsync(ct, joinExisting: false))
                {
                    var budgets = ReviewTriggerBudgets.For(outcome, repositoryKey, name);
                    if (decisions is not null && await decisions.ReserveRunAsync(budgets, DateOnly.FromDateTime(Now()), ct) is { } spent)
                    {
                        if ((await store.LatestRunsAsync(repo.Host, repositoryKey, ct)).GetValueOrDefault(pr.Number) is
                            { Status: not (ReviewRunStatus.Closed or ReviewRunStatus.Merged) })
                            return;
                        outcome = ReviewTriggerBudgets.Reached(outcome, spent);
                    }
                    else
                    {
                        var run = await WithClaimedServiceAsync(store, PollerActor, service => service.CreateRunAsync(
                            new CreateReviewRunRequest(repo.Host, name, pr.Number), "opened", null, repositoryKey, ct,
                            triggerSource: "polling"), ct);
                        if (run.Existing)
                            return;
                        runId = run.Id;
                        if (decisions is not null)
                            await decisions.LinkRunBudgetsAsync(run.Id, budgets, time.GetUtcNow(), ct);
                    }
                    await RecordDecisionAsync(decisions, repo, repositoryKey, pr.Number, facts.HeadSha, trigger, outcome, ct);
                    await transaction.CommitAsync(ct);
                }
                if (runId is null)
                {
                    await PostBudgetNoticeAsync(store, work, binding, repositoryKey, pr.Number, facts.HeadSha, outcome, ct);
                    return;
                }
                await AnnounceAsync(runId.Value, name, ct);
                tally.Started++;
                // Creation is the earliest eligibility change. UpdatedAt also covers reopen and filter changes.
                tally.Observe(pr.Number, ReviewTriggerChange.Open, facts.HeadSha,
                    pr.UpdatedAt != DateTime.MinValue ? pr.UpdatedAt : pr.CreatedAt);
            }, ct);
        }

        // A queued run is the executor's next work, and its intake pins the current head; refreshing
        // it again before then would start a second iteration for the same push. A running run is
        // mid-walk: its own branch update may have just moved the head that the walk has not saved
        // yet (live, 2026-11-23: the bot's base-only rebase was refreshed as a push and started a
        // new round). The next pass sees the settled run.
        var current = await store.LatestRunsAsync(repo.Host, repositoryKey, ct);
        foreach (var listed in open.Values.Where(pr => current.ContainsKey(pr.Number)
                     && pr.Labels.Contains(ReviewPollingRepo.DefaultSkipLabel, StringComparer.OrdinalIgnoreCase)))
        {
            await ActAsync(tally, $"#{listed.Number} skip label", async () =>
            {
                var outcome = Decide(true, ReviewTrackedState.Open, Facts(listed), ReviewTriggerEvent.Other,
                    await RulesAsync(repo, repositoryKey, listed.AuthorLogin, ct),
                    overrides: await ActiveOverridesAsync(decisions, repositoryKey, listed.Number, ct));
                if (outcome.NeedsSkipReason)
                    await RequestSkipReasonAsync(store, work, binding, repositoryKey, listed.Number, listed.HeadSha, outcome, ct);
            }, ct);
        }
        foreach (var run in current.Values.Where(r => r.Walked
                     && !ReviewRunActivityRule.IsTerminal(r.Status)
                     && r.Status is not (ReviewRunStatus.Queued or ReviewRunStatus.Running)))
        {
            using var runCalls = CodeHostCallContext.Poll(run.Id);
            var due = !open.TryGetValue(run.PrNumber, out var listed) || !string.Equals(listed.HeadSha, run.HeadSha, StringComparison.OrdinalIgnoreCase);
            if (!due && (run.Status == ReviewRunStatus.AwaitingChecks || (run.Status == ReviewRunStatus.AtGate
                    && Execution.ReviewGateChecks.Due(run.GateChecksJson, run.HeadSha, Now(), settings.GateChecksRefreshMinutes))
                    || (run.Status is ReviewRunStatus.Approved or ReviewRunStatus.AwaitingMerge
                        && Execution.ReviewChecksWait.Snapshot(run.GateChecksJson, run.HeadSha) is { Watching: true } watched
                        && Execution.ReviewGateChecks.Due(watched, Now(), settings.GateChecksRefreshMinutes))))
            {
                // GitHub #282: a run waiting for the status checks reads them again on every poll (the fallback for a missed check event,
                // and its deadline). GitHub #300: a run at a person's gate does when its kept checks are missing or stale. GitHub #337: so
                // does a run the bot approved under WaitForChecks watch, until its checks settle.
                await ActAsync(tally, $"#{run.PrNumber} checks", async () =>
                    await WithServiceAsync(PollerActor, async s =>
                    {
                        await s.RefreshAsync(run.Id, pr => ObserveChange(tally, run.PrNumber, pr, listed?.UpdatedAt), ct,
                            (_, started, sync) => tally.ObserveSync(run.PrNumber, new DateTimeOffset(started), sync));
                        return true;
                    }), ct);
                continue;
            }
            if (!due)
            {
                // GitHub #64: a run with nothing to refresh still picks up replies, resolved threads and other reviewers' comments.
                if (settings.SyncThreads)
                    await ActAsync(tally, $"#{run.PrNumber} threads", async () =>
                    {
                        var started = time.GetUtcNow();
                        var sync = await WithServiceAsync(PollerActor, s => s.SyncRunThreadsAsync(run.Id, ct));
                        if (sync is null)
                            return;
                        tally.ObserveSync(run.PrNumber, started, sync);
                    }, ct);
                continue;
            }
            await ActAsync(tally, $"#{run.PrNumber}", async () =>
            {
                await WithServiceAsync(PollerActor, async s =>
                {
                    if (policy is null)
                    {
                        await s.RefreshAsync(run.Id, pr => ObserveChange(tally, run.PrNumber, pr, listed?.UpdatedAt), ct,
                            (_, started, sync) => tally.ObserveSync(run.PrNumber, new DateTimeOffset(started), sync));
                        return true;
                    }

                    var pr = await ReadPrAsync(binding, repositoryKey, run.PrNumber, ct);
                    var evt = pr.State == CodeHostPullRequestState.Open ? ReviewTriggerEvent.Synchronize : ReviewTriggerEvent.Closed;
                    var rules = await RulesAsync(repo, repositoryKey, pr.AuthorLogin, ct);
                    var facts = await FileFactsAsync(binding, repositoryKey, run.PrNumber, Facts(pr), true, ReviewTrackedState.Open, rules, pr, ct);
                    var outcome = Decide(true, ReviewTrackedState.Open, facts, evt, rules,
                        overrides: await ActiveOverridesAsync(decisions, repositoryKey, run.PrNumber, ct));
                    await RecordDecisionAsync(decisions, repo, repositoryKey, run.PrNumber, pr.HeadSha, evt, outcome, ct);
                    await ApplyTrackedAsync(s, repo, repositoryKey, run.Id, run.PrNumber, pr, evt, outcome, tally, fromEvent: false, ct);
                    return true;
                });
                tally.Refreshed++;
            }, ct);
        }
    }

    /// <summary>The comment commands since the repo's cursor; see the class summary for the rules.</summary>
    private async Task HandleCommentsAsync(IReviewPollingStore store, IReviewTriggerStore? decisions, IUnitOfWork work, CodeHostBinding binding, ReviewPollingRepo repo, string name, string repositoryKey,
        IReadOnlyDictionary<int, CodeHostOpenPullRequest> open, ReviewPollingSettings settings, Tally tally, CancellationToken ct)
    {
        var floor = _startedAt - 2 * settings.Interval;
        await ReconcileAcknowledgementsAsync(store, work, binding, name, repositoryKey, floor, open, tally, ct);
        var memory = _comments.GetOrAdd(repositoryKey, _ => new CommentMemory());
        var since = memory.Cursor ?? floor;
        var comments = await binding.Host.ListConversationCommentsAsync(binding.Target, since, ct);

        // The cursor is the newest comment seen (the listing's since is inclusive), held back to the
        // oldest command that failed for a transient reason so the next pass retries it.
        var next = comments.Count > 0 ? comments.Max(c => c.CreatedAt) : since;
        DateTime? retryFrom = null;
        IReadOnlyList<string>? mentions = null;
        foreach (var comment in comments.OrderBy(c => c.CreatedAt))
        {
            if (comment.CreatedAt < floor || memory.Seen.Contains(comment.Id))
                continue;
            // GitHub #351: the posting login is read only once a comment could mention it.
            if (mentions is null && comment.Body.Contains('@') && ReviewCommand.Parse(comment.Body, settings.Prefix) is null)
                mentions = await MentionHandlesAsync(binding, ct);
            if (ReviewCommand.Parse(comment.Body, settings.Prefix, mentions ?? [], comment.AuthorLogin) is not { } command)
                continue;
            var marker = ReviewCommand.Marker(comment.Id);
            // Policy, finding and flow commands are also the PR author's (checked when handled); a mention needs write access when the
            // association is not trusted (checked when handled); the rest need a trusted association.
            if (!command.IsPolicyCommand && !command.IsFindingCommand && !command.IsFlowCommand && !command.IsMention
                && !TrustedAssociations.Contains(comment.AuthorAssociation))
            {
                logger.LogInformation("Ignored {Verb} on {Repo}#{Pr} from {Login} ({Association}).", command.Verb, name, comment.PrNumber,
                    comment.AuthorLogin, comment.AuthorAssociation);
                memory.Remember(comment.Id);
                continue;
            }

            // A copied answer tag cannot suppress a command. TryHandleCommandAsync checks its durable claim.
            try
            {
                if (await TryHandleCommandAsync(store, decisions, work, binding, repo, name, repositoryKey, open, comment, command, marker, tally, ct))
                {
                    tally.Commands++;
                    tally.Observe(comment.PrNumber, ReviewTriggerChange.Command, comment.Id, comment.CreatedAt);
                }
                memory.Remember(comment.Id);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                tally.Error = $"comment {comment.Id} on #{comment.PrNumber}: {Describe(ex)}";
                logger.LogWarning(ex, "Polling {Repo}: comment {CommentId} on #{Pr} failed; the next pass retries it.", name, comment.Id, comment.PrNumber);
                retryFrom ??= comment.CreatedAt;
            }
        }

        var cursorAt = retryFrom is { } retry && retry < next ? retry : next;
        memory.Cursor = cursorAt > since ? cursorAt : since;
    }

    private async Task<bool> TryHandleCommandAsync(IReviewPollingStore store, IReviewTriggerStore? decisions, IUnitOfWork work, CodeHostBinding binding, ReviewPollingRepo repo,
        string name, string repositoryKey, IReadOnlyDictionary<int, CodeHostOpenPullRequest> open,
        CodeHostConversationComment comment, ReviewCommand command, string marker, Tally tally, CancellationToken ct,
        bool enrolled = true, CodeHostPullRequest? fresh = null)
    {
        var subject = open.GetValueOrDefault(comment.PrNumber);
        if ((command.IsPolicyCommand || command.IsFindingCommand || command.IsFlowCommand) && !TrustedAssociations.Contains(comment.AuthorAssociation)
            && !string.Equals(subject?.AuthorLogin, comment.AuthorLogin, StringComparison.OrdinalIgnoreCase))
            return false;
        var headSha = subject?.HeadSha;
        var target = binding.Target with { PrNumber = comment.PrNumber, HeadRef = headSha };
        // One transaction holds the claim, the review write (ActOnCommandAsync joins it) and the reply
        // text: a second server blocks on the uncommitted claim row and either finds it committed with
        // the work and its pending reply, or takes it after a rollback that also removed the work. The
        // reply is sent only after commit, so it never announces work that a lost connection rolled
        // back; a reply lost after commit is resent by a later pass, never the command (GH-56 D-4).
        string? reply;
        IReadOnlyList<ReviewPollingCommandClaim> summaries;
        var refused = false;
        await using (var claim = await work.BeginAsync(ct, joinExisting: false))
        {
            if (!await store.TryClaimAsync(repositoryKey, comment.Id, comment.PrNumber, Now(), ct))
            {
                // An unenrolled PR may only see this command again through webhook redelivery.
                // Its original verdict still owns the reply even if the PR has since moved.
                if (fresh is not null && command.Verb == ReviewCommand.CheckFixes && binding.Host.Capabilities.CanPostConversation)
                {
                    await claim.CommitAsync(ct);
                    var prior = await store.SummaryClaimsAsync(repositoryKey, comment.PrNumber, ct);
                    var delivery = ReviewPublications.PendingSummaries(prior, IReviewPollingStore.FixSummaryPrefix)
                        .SingleOrDefault(c => c.CommentId == comment.Id);
                    if (delivery is not null)
                        await DeliverCommandSummariesAsync(binding, [delivery], open, tally, explicitReplay: false, ct);
                }
                return false;
            }

            // A marker with no claim row predates the shared transaction; the command is already handled.
            if (!command.IsReviewRequest && await store.HasHandledCommandAsync(repo.Host, repositoryKey, marker, ct))
            {
                await claim.CommitAsync(ct);
                return false;
            }

            var result = await ActOnCommandAsync(store, decisions, work, binding, repo, name, repositoryKey, open, comment, command, marker, tally, ct, enrolled, fresh);
            refused = result.Refused;
            summaries = result.Summaries ?? [];
            // A fix summary already owns its stored reply, including during explicit recovery.
            var conversation = binding.Host.Capabilities.CanPostConversation && summaries.Count == 0;
            // GitHub #234: an accepted review or recheck is answered by the reaction and the commit status. Its reply is stored empty, so
            // the acknowledgement marks it answered without posting (the GitHub #135 empty-reply path) and it is never resent.
            var text = result.Quiet && (command.IsReviewRequest || !options.Value.AcknowledgeSuccessWithComment) ? "" : result.Reply;
            // GitHub #352: replies to mentions are rate limited per PR; past the limit a mention gets the reaction only.
            if (command.IsMention && text.Length > 0 && !TakeMentionReply(repositoryKey, comment.PrNumber))
                text = "";
            reply = conversation ? (text.Length == 0 ? "" : $"{text}\n\n{ReviewCommand.AnswerTag(comment.Id)}") : null;
            if (reply is not null)
                await store.SetReplyAsync(repositoryKey, comment.Id, reply, ct);
            await claim.CommitAsync(ct);
            if (result.QueuedRun is { } runId)
            {
                if (command.IsAddressedRequest)
                    CancelPendingRefresh(runId);
                await AnnounceAsync(runId, name, ct);
            }
        }

        if (reply is not null)
        {
            // GitHub #234: a refused or failed command gets a distinct reaction, so the outcome shows at a glance.
            if (!command.IsReviewRequest)
                await BestEffortAsync(() => binding.Host.AddCommentReactionAsync(target, comment.Id, refused ? RefusedReaction : AcceptedReaction, ct),
                    name, comment.Id);
            await AcknowledgeAsync(store, work, binding, name, repositoryKey, comment.Id, comment.PrNumber, reply, ct, headSha);
        }
        else if (summaries.Count > 0)
        {
            await BestEffortAsync(() => binding.Host.AddCommentReactionAsync(target, comment.Id, AcceptedReaction, ct), name, comment.Id);
            await DeliverCommandSummariesAsync(binding, summaries, open, tally, explicitReplay: true, ct);
        }

        // Publish only after the override and its command claim have committed, even on a host without replies.
        if (!refused && command.Verb is ReviewCommand.Pause or ReviewCommand.Resume)
            await UpdatePauseStatusAsync(binding with { Target = target }, requestedRunId: null, command.Verb == ReviewCommand.Pause,
                comment.AuthorLogin, ct);

        return true;
    }

    private async Task DeliverCommandSummariesAsync(CodeHostBinding binding, IReadOnlyList<ReviewPollingCommandClaim> summaries,
        IReadOnlyDictionary<int, CodeHostOpenPullRequest> open, Tally tally, bool explicitReplay, CancellationToken ct)
    {
        // A later command in this repository pass may request a delivery already tried by recovery.
        var pending = summaries.Where(c => tally.AttemptedSummaries.Add(c.CommentId)).ToList();
        if (pending.Count == 0)
            return;
        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ReviewPublications>().DeliverAllAsync(pending, claim =>
        {
            var number = claim.PrNumber!.Value;
            return binding with { Target = binding.Target with { PrNumber = number, HeadRef = open.GetValueOrDefault(number)?.HeadSha } };
        }, explicitReplay, ct);
    }

    /// <summary>
    /// Resends the stored replies of commands this repository accepted but never acknowledged (a
    /// crash after commit, or a failed send), oldest first and at most
    /// <see cref="MaxAcknowledgementsPerPass"/> per queue per pass. An ordinary reply already posted by this account
    /// on the intended PR is stamped instead. The command itself is never run again.
    /// </summary>
    private async Task ReconcileAcknowledgementsAsync(IReviewPollingStore store, IUnitOfWork work, CodeHostBinding binding, string name, string repositoryKey,
        DateTime floor, IReadOnlyDictionary<int, CodeHostOpenPullRequest> open, Tally tally, CancellationToken ct)
    {
        if (!binding.Host.Capabilities.CanPostConversation)
            return;
        // Apply independent limits in the store. An unavailable repository feed can leave the
        // same ordinary replies pending indefinitely while PR-specific summary history works.
        var summaries = await store.PendingCommandSummariesAsync(repositoryKey, MaxAcknowledgementAttempts,
            MaxAcknowledgementsPerPass, ct);
        await ActAsync(tally, "summary recovery", () =>
            DeliverCommandSummariesAsync(binding, summaries, open, tally, explicitReplay: false, ct), ct);
        var pending = await store.PendingAcknowledgementsAsync(repositoryKey, MaxAcknowledgementAttempts,
            MaxAcknowledgementsPerPass, ct);
        if (pending.Count == 0)
            return;

        ILookup<int, CodeHostConversationComment> comments;
        try
        {
            var since = pending.Min(claim => claim.ClaimedAt) ?? floor;
            comments = (await binding.Host.ListConversationCommentsAsync(binding.Target, since, ct)).ToLookup(c => c.PrNumber);
        }
        catch (CodeHostException ex)
        {
            logger.LogInformation("Polling {Repo}: pending acknowledgements wait for the next pass: {Error}", name, ex.Message);
            return;
        }

        foreach (var claim in pending)
        {
            var prNumber = claim.PrNumber!.Value;
            var reply = claim.Reply!;
            var matches = comments[prNumber].Where(c => ReviewPublications.MatchesStoredReply(c.Body, reply)).ToList();
            if (reply.Length > 0 && matches.Count > 0)
            {
                // REST distinguishes an app's [bot] login from the account with its bare slug.
                string? login = null;
                await ActAsync(tally, $"verify reply on #{prNumber}", async () =>
                {
                    login = await binding.Host.GetPostingLoginAsync(binding.Target with { PrNumber = prNumber }, ct);
                }, ct);
                if (string.IsNullOrWhiteSpace(login) || login.Equals("ghost", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (matches.Any(c => string.Equals(c.AuthorLogin, login, StringComparison.OrdinalIgnoreCase)))
                {
                    await store.MarkAcknowledgedAsync(repositoryKey, claim.CommentId, Now(), onlyPending: true, ct);
                    continue;
                }
            }

            await AcknowledgeAsync(store, work, binding, name, repositoryKey, claim.CommentId, prNumber, reply, ct,
                open.GetValueOrDefault(prNumber)?.HeadSha);
        }
    }

    /// <summary>
    /// Sends a claimed command's stored reply under its claim row's lock and stamps it in the same
    /// transaction, so another server waits and then finds it acknowledged. A failed send counts an
    /// attempt; after <see cref="MaxAcknowledgementAttempts"/> the reply is left with a warning.
    /// </summary>
    private async Task AcknowledgeAsync(IReviewPollingStore store, IUnitOfWork work, CodeHostBinding binding, string name, string repositoryKey,
        string commentId, int prNumber, string reply, CancellationToken ct, string? headSha)
    {
        await using var transaction = await work.BeginAsync(ct, joinExisting: false);
        if (!await store.TryBeginAcknowledgementAsync(repositoryKey, commentId, MaxAcknowledgementAttempts, ct))
            return;

        var target = binding.Target with { PrNumber = prNumber, HeadRef = headSha };
        // GitHub #135: an empty reply is never posted; it is stamped as answered so it is not resent. GitHub #234: an accepted command's
        // reply is empty on purpose (the reaction and the status answer it), so it is stamped without a warning.
        var empty = reply.Length == 0 || ReviewPostGuard.SkipEmpty(reply, logger, null, $"reply to comment {commentId} on #{prNumber} ({name})");
        if (empty || await BestEffortAsync(() => binding.Host.PostConversationCommentAsync(target, reply, ct), name, commentId))
        {
            await store.MarkAcknowledgedAsync(repositoryKey, commentId, Now(), onlyPending: false, ct);
            await transaction.CommitAsync(ct);
            return;
        }

        var attempts = await store.AcknowledgementAttemptsAsync(repositoryKey, commentId, ct);
        await transaction.CommitAsync(ct);
        if (attempts >= MaxAcknowledgementAttempts)
            logger.LogWarning("Polling {Repo}: the reply to comment {CommentId} on #{Pr} was not posted after {Attempts} attempts; it is no longer resent.",
                name, commentId, prNumber, attempts);
    }

    /// <summary>GitHub #234: the reaction on an accepted command, and on a refused or failed one.</summary>
    internal const string AcceptedReaction = "eyes";
    internal const string RefusedReaction = "confused";

    /// <summary>
    /// GitHub #234: what a command did. <paramref name="Reply"/> is its text; <paramref name="QueuedRun"/> the run to announce
    /// after commit; <paramref name="Refused"/> a refusal or failure (a <c>confused</c> reaction); <paramref name="Quiet"/> an accepted review
    /// or recheck, which the reaction and the commit status already show, so its reply is posted only with
    /// <see cref="ReviewPollingSettings.AcknowledgeSuccessWithComment"/>.
    /// </summary>
    private sealed record CommandResult(string Reply, Guid? QueuedRun = null, bool Refused = false, bool Quiet = false,
        IReadOnlyList<ReviewPollingCommandClaim>? Summaries = null);

    /// <summary>
    /// Starts a run or asks for a round inside the claim transaction, returning the queued run. A
    /// finished, gated or busy run returns a refusal and no run.
    /// </summary>
    private async Task<CommandResult> ActOnCommandAsync(IReviewPollingStore store, IReviewTriggerStore? decisions, IUnitOfWork work,
        CodeHostBinding binding, ReviewPollingRepo repo, string name, string repositoryKey,
        IReadOnlyDictionary<int, CodeHostOpenPullRequest> open, CodeHostConversationComment comment, ReviewCommand command, string marker, Tally tally,
        CancellationToken ct, bool enrolled, CodeHostPullRequest? fresh)
    {
        if (!open.TryGetValue(comment.PrNumber, out var pr))
            return new("This PR is not open, so Antiphon will not review it.", Refused: true);

        var latest = (await store.LatestRunsAsync(repo.Host, repositoryKey, ct)).GetValueOrDefault(comment.PrNumber);
        if (command.Verb == ReviewCommand.CheckFixes)
        {
            if (latest is null)
                return new("No Antiphon review of this PR to check.", Refused: true);
            try
            {
                var check = await WithClaimedServiceAsync(store, comment.AuthorLogin,
                    service => service.CheckFixesCoreAsync(latest.Id, command.Steer, comment.Id, ct), ct);
                return new(check.Report.Verdicts.Count == 0 ? "No findings to check." : "Fix check recorded.", latest.Id, Summaries: check.Summaries);
            }
            catch (HttpException ex) when (ex is IncompleteFixHistoryException || ex.StatusCode is 400 or 403 or 404 or 409 or 422)
            {
                return new($"Fix check refused: {ex.Message}", Refused: true);
            }
        }
        var tracked = await TrackedStateAsync(latest, repositoryKey, comment.PrNumber, ct);
        if (command.IsFindingCommand)
            return await ActOnFindingCommandAsync(store, latest?.Id, pr, comment, command, ct);
        if (command.IsFlowCommand)
            return await ActOnFlowCommandAsync(store, repo, name, comment, command, ct);
        if (command.IsPolicyCommand)
        {
            if (decisions is null)
                return new("PR trigger overrides are unavailable.", Refused: true);
            if (command is { Verb: ReviewCommand.Pause, Steer: { } reason } && PauseReasonError(reason, pause: true) is { } error)
                return new(error, Refused: true);
            // A policy command says what it changed, which no reaction can; a skip with no reason is refused.
            var (changed, queued) = await ChangePrPolicyAsync(store, decisions, work, binding, repo, repositoryKey, pr, tracked, latest?.Id,
                comment.AuthorLogin, command, enrolled, fresh, ct);
            // Keep the short audit reason separate from the one tagged reply saved with this claim.
            var reply = command.Verb == ReviewCommand.Pause ? PauseComment(true, comment.AuthorLogin, command.Steer ?? "") : changed;
            return new(reply, queued, Refused: changed == SkipReasonRequest);
        }
        var trigger = CommandTrigger(command, tracked);
        ReviewTriggerOutcome? decided = null;
        if (command.Request is { } request)
        {
            // GitHub #397: a request the rules ignore gets no reply, not even about the requester's access: GitHub makes team requests
            // from CODEOWNERS on every PR, so a reply would be a comment on every PR.
            decided = await DecideCommandAsync(decisions, binding, repo, repositoryKey, pr, trigger, tracked, enrolled, fresh, ct);
            if (await IgnoredRequestAsync(binding, request, decided, pr, fresh, ct) is { } ignored)
            {
                await RecordDecisionAsync(decisions, repo, repositoryKey, pr, trigger, ignored, ct);
                return new(ignored.Reason, Refused: true, Quiet: true);
            }
        }
        if (command.IsReviewRequest || command.IsMention && !TrustedAssociations.Contains(comment.AuthorAssociation))
        {
            // A PR's author_association belongs to its author, never to the person pressing the button. GitHub #351: a mention from
            // someone without a trusted association needs write access too.
            await using var scope = scopes.CreateAsyncScope();
            var access = scope.ServiceProvider.GetRequiredService<IReviewRepoAccess>();
            var permission = await access.GetLoginPermissionAsync(name, repositoryKey, comment.AuthorLogin, ct);
            if (ReviewAuthSettings.Rank(permission) < ReviewAuthSettings.Rank("write"))
                return new("Not reviewed: write access to the repository is required.", Refused: true);
        }
        // GitHub #352: a question (status, why not approved, a finding, or approval of a head already reviewed) is answered from the
        // run's state and starts nothing.
        if (MentionReplies && command.MentionIntent is { } asked
            && (asked.Kind is ReviewMentionIntentKind.Status or ReviewMentionIntentKind.WhyNotApproved or ReviewMentionIntentKind.ExplainFinding
                || asked.Kind == ReviewMentionIntentKind.RequestApproval && latest is not null && SameHead(latest.HeadSha, pr.HeadSha)))
            return new(latest is null ? ReviewMentionReplies.NoRun(options.Value.Prefix)
                : await MentionStateReplyAsync(store, latest.Id, asked, comment.AuthorLogin, ct), latest?.Id);
        var outcome = decided ?? await DecideCommandAsync(decisions, binding, repo, repositoryKey, pr, trigger, tracked, enrolled, fresh, ct);
        if (outcome.Result is ReviewTriggerResult.Refuse or ReviewTriggerResult.Ignore)
        {
            await RecordDecisionAsync(decisions, repo, repositoryKey, pr, trigger, outcome, ct);
            return new(outcome.Reason, Refused: true);
        }

        if (command.IsAddressedRequest && outcome.Result == ReviewTriggerResult.NewRound && SameHead(latest?.HeadSha, pr.HeadSha)
            && outcome.Effective.ReRequest != ReviewReRequestModes.Rerun)
            return new($"Already reviewed at {pr.HeadSha}; nothing new to review.");

        try
        {
            if (outcome.Result == ReviewTriggerResult.StartRun)
            {
                var run = await WithClaimedServiceAsync(store, comment.AuthorLogin, s =>
                    s.CreateRunAsync(new CreateReviewRunRequest(repo.Host, name, comment.PrNumber), marker, command.Steer, repositoryKey, ct, fresh: fresh,
                        triggerSource: "comment"), ct);
                await RecordDecisionAsync(decisions, repo, repositoryKey, pr, trigger, outcome, ct);
                tally.Started++;
                if (MentionReplies && command.MentionIntent is { } startedFor)
                    return new(ReviewMentionReplies.Queued(startedFor, true, run.Round, command.Steer, RunUrl(run.Id)), run.Id);
                return new($"Review started, round {run.Round} queued{SteerText(command.Steer)}.", run.Id, Quiet: true);
            }

            var updated = await WithClaimedServiceAsync(store, comment.AuthorLogin, s =>
                s.RequestRoundAsync(latest!.Id, command.Steer, comment.AuthorLogin, marker, ct, fresh,
                    reopen: tracked == ReviewTrackedState.ClosedWithPr), ct);
            await RecordDecisionAsync(decisions, repo, repositoryKey, pr, trigger, outcome, ct);
            if (MentionReplies && command.MentionIntent is { } queuedFor)
                return new(ReviewMentionReplies.Queued(queuedFor, false, updated.Round, command.Steer, RunUrl(updated.Id)), updated.Id);
            return new($"Round {updated.Round} queued{SteerText(command.Steer)}.", updated.Id, Quiet: true);
        }
        catch (HttpException ex) when (ex.StatusCode is 404 or 409 or 422)
        {
            return new($"Not queued: {ex.Message}", Refused: true);
        }
    }

    private static ReviewTriggerEvent CommandTrigger(ReviewCommand command, ReviewTrackedState tracked) =>
        command.Verb == ReviewCommand.Recheck || (command.IsAddressedRequest && tracked != ReviewTrackedState.None)
            ? ReviewTriggerEvent.Recheck : ReviewTriggerEvent.Review;

    private async Task<ReviewTrackedState> TrackedStateAsync(ReviewPollingRunHead? latest, string repositoryKey, int number, CancellationToken ct) =>
        latest?.Status switch
        {
            null or ReviewRunStatus.Merged => ReviewTrackedState.None,
            ReviewRunStatus.Closed when policy is not null => (await policy.GetAsync(ct)).Tracked.GetValueOrDefault((repositoryKey, number)),
            ReviewRunStatus.Closed => ReviewTrackedState.None,
            _ => ReviewTrackedState.Open,
        };

    private async Task<ReviewTriggerOutcome> DecideCommandAsync(IReviewTriggerStore? decisions, CodeHostBinding binding, ReviewPollingRepo repo,
        string repositoryKey, CodeHostOpenPullRequest pr, ReviewTriggerEvent trigger, ReviewTrackedState tracked, bool enrolled,
        CodeHostPullRequest? fresh, CancellationToken ct)
    {
        var rules = await RulesAsync(repo, repositoryKey, pr.AuthorLogin, ct);
        var facts = await FileFactsAsync(binding, repositoryKey, pr.Number, Facts(pr), enrolled, tracked, rules, fresh, ct);
        return Decide(enrolled, tracked, facts, trigger, rules, overrides: await ActiveOverridesAsync(decisions, repositoryKey, pr.Number, ct));
    }

    /// <summary>
    /// GitHub #228: <c>accept F1 &lt;reason&gt;</c> or <c>wontfix F1 &lt;reason&gt;</c> on the PR's latest run, through the finding response
    /// (<see cref="ReviewService.RespondFromCommandAsync"/>), as the commenter. Returns the reply: what was done (it names the finding's new
    /// state, so it is always posted), or why not (refused, GitHub #234).
    /// </summary>
    private async Task<CommandResult> ActOnFindingCommandAsync(IReviewPollingStore store, Guid? runId, CodeHostOpenPullRequest pr,
        CodeHostConversationComment comment, ReviewCommand command, CancellationToken ct)
    {
        var usage = $"`{options.Value.Prefix} {command.Verb} F<n> <reason>`";
        if (command.FindingKey is null || command.Steer is null)
            return new($"Not applied: {usage} needs the finding's key and a reason.", Refused: true);
        if (runId is not { } id)
            return new($"Not applied: no Antiphon review of this PR has a finding {command.FindingKey}.", Refused: true);
        try
        {
            return new(await WithClaimedServiceAsync(store, comment.AuthorLogin, s => s.RespondFromCommandAsync(id, command.FindingKey, command.Verb,
                command.Steer, pr.AuthorLogin, TrustedAssociations.Contains(comment.AuthorAssociation), null, ct), ct));
        }
        catch (HttpException ex) when (ex.StatusCode is 400 or 403 or 404 or 409 or 422)
        {
            return new($"Not applied: {ex.Message}", Refused: true);
        }
    }

    /// <summary>
    /// GitHub #237: <c>flow &lt;name&gt;</c> sets the PR's flow (<see cref="IReviewFlowCommands.CommandAsync"/>) inside the claim, as the
    /// commenter; the reply says what the PR follows now (always posted), or lists the flows.
    /// </summary>
    private async Task<CommandResult> ActOnFlowCommandAsync(IReviewPollingStore store, ReviewPollingRepo repo, string name,
        CodeHostConversationComment comment, ReviewCommand command, CancellationToken ct)
    {
        await using var scope = ReviewSystemViewer.CreateScope(scopes, comment.AuthorLogin);
        await scope.ServiceProvider.GetRequiredService<IReviewPollingStore>().JoinClaimAsync(store, ct);
        try
        {
            var flows = scope.ServiceProvider.GetRequiredService<IReviewFlowCommands>();
            return new(await flows.CommandAsync(repo.Host, name, comment.PrNumber, command.Steer, comment.AuthorLogin, ct));
        }
        catch (HttpException ex) when (ex.StatusCode is 400 or 403 or 404 or 409 or 422)
        {
            return new($"Not applied: {ex.Message}", Refused: true);
        }
    }

    private async Task<IReadOnlyList<ReviewTriggerRule>> RulesAsync(ReviewPollingRepo repo, string id, string author, CancellationToken ct) =>
        policy is null ? [ReviewTriggerSnapshot.ConfigRule(repo, id)] : await policy.RulesAsync(await policy.GetAsync(ct), repo, id, author, ct);

    private async Task<ReviewTriggerFacts> FileFactsAsync(CodeHostBinding binding, string repositoryId, int number,
        ReviewTriggerFacts facts, bool enrolled, ReviewTrackedState tracked, IReadOnlyList<ReviewTriggerRule> rules,
        CodeHostPullRequest? fresh, CancellationToken ct)
    {
        if (policy is null || !ReviewTriggerPaths.RequiresFiles(rules, enrolled, tracked))
            return facts;
        var pr = fresh ?? await ReadPrAsync(binding, repositoryId, number, ct);
        return await policy.WithFilePolicyFactsAsync(binding with { Target = binding.Target with { PrNumber = number } },
            pr, Facts(pr), ct);
    }

    private ReviewTriggerOutcome Decide(bool enrolled, ReviewTrackedState tracked, ReviewTriggerFacts facts,
        ReviewTriggerEvent trigger, IReadOnlyList<ReviewTriggerRule> rules, bool? passesPaths = null,
        IReadOnlyList<ReviewTriggerOverride>? overrides = null) =>
        policy?.Decide(enrolled, tracked, facts, trigger, rules, passesPaths, overrides)
        ?? ReviewTriggerResolver.Decide(enrolled, tracked, facts, trigger, rules, passesPaths, overrides);

    private static ReviewTriggerFacts Facts(CodeHostOpenPullRequest pr) =>
        new(pr.AuthorLogin, pr.IsDraft, pr.BaseRef, pr.Labels, pr.HeadSha, AuthorAssociation: pr.AuthorAssociation);

    private Task RecordDecisionAsync(IReviewTriggerStore? store, ReviewPollingRepo repo, string id,
        CodeHostOpenPullRequest pr, ReviewTriggerEvent trigger, ReviewTriggerOutcome outcome, CancellationToken ct) =>
        RecordDecisionAsync(store, repo, id, pr.Number, pr.HeadSha, trigger, outcome, ct);

    private Task RecordDecisionAsync(IReviewTriggerStore? store, ReviewPollingRepo repo, string id,
        int number, string head, ReviewTriggerEvent trigger, ReviewTriggerOutcome outcome, CancellationToken ct) =>
        store?.RecordAsync(new(Guid.NewGuid(), time.GetUtcNow(), repo.Host, id, repo.Repo.Trim(), number, head, trigger, outcome), ct)
        ?? Task.CompletedTask;

    private async Task ReportUnboundRunsAsync(IReviewPollingStore store, ReviewHost host, string repo, CancellationToken ct)
    {
        var unbound = await store.UnboundRunIdsAsync(host, repo, ct);
        foreach (var runId in unbound)
            if (_reportedUnboundRuns.TryAdd(runId, 0))
                logger.LogInformation("Polling skipped legacy review {RunId} for {Repo}: its original repository identity is unverified.", runId, repo);
    }

    /// <summary>The repo's filters for an automatic run: drafts, base branches, skip labels and the required label.</summary>
    public static bool Matches(ReviewPollingRepo repo, CodeHostOpenPullRequest pr)
    {
        if (pr.IsDraft && !repo.IncludeDrafts)
            return false;
        if (repo.BaseBranches.Count > 0 && !repo.BaseBranches.Contains(pr.BaseRef, StringComparer.OrdinalIgnoreCase))
            return false;
        if (pr.Labels.Any(l => repo.EffectiveSkipLabels.Contains(l, StringComparer.OrdinalIgnoreCase)))
            return false;
        return string.IsNullOrWhiteSpace(repo.RequireLabel) || pr.Labels.Contains(repo.RequireLabel.Trim(), StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The repo's path filter (GitHub #85) over a PR's changed files: files matching
    /// <c>ExcludePaths</c> are dropped, then <c>IncludePaths</c> must match one remaining file (<c>any</c>)
    /// or every one (<c>all</c>). A PR left with no files does not match. No include paths: always true.
    /// </summary>
    public static bool MatchesPaths(ReviewPollingRepo repo, IEnumerable<string> changedPaths)
    {
        if (!repo.HasPathFilter)
            return true;
        var include = new Matcher(StringComparison.OrdinalIgnoreCase);
        include.AddIncludePatterns(repo.IncludePaths.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()));
        var excludes = repo.ExcludePaths.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()).ToList();
        var exclude = new Matcher(StringComparison.OrdinalIgnoreCase);
        exclude.AddIncludePatterns(excludes);
        var files = changedPaths.Where(p => excludes.Count == 0 || !exclude.Match(p).HasMatches).ToList();
        if (files.Count == 0)
            return false;
        return repo.MatchAllPaths ? files.All(f => include.Match(f).HasMatches) : files.Any(f => include.Match(f).HasMatches);
    }

    /// <summary>
    /// Whether an open PR passes the repo's path filter, reading its changed files once per head:
    /// the verdict is remembered by PR number, head and filter, so an unchanged skipped PR costs no
    /// file listing on later passes.
    /// </summary>
    private async Task<bool> PassesPathFilterAsync(CodeHostBinding binding, ReviewPollingRepo repo,
        ReviewPollingState.RepositoryState repositoryState, CodeHostOpenPullRequest pr, CancellationToken ct)
    {
        if (!repo.HasPathFilter)
            return true;
        var filter = string.Join('\u0001', repo.IncludePaths) + '\u0002' + string.Join('\u0001', repo.ExcludePaths) + '\u0002' + repo.MatchAllPaths;
        if (repositoryState.PathVerdicts.TryGetValue(pr.Number, out var known)
            && string.Equals(known.HeadSha, pr.HeadSha, StringComparison.OrdinalIgnoreCase) && known.Filter == filter)
            return known.Passes;

        binding = binding with { Target = binding.Target with { PrNumber = pr.Number } };
        var range = new CodeHostRange(pr.BaseRef, pr.HeadSha);
        var files = policy is null ? await binding.Host.ListChangedFilesAsync(binding.Target, range, ct)
            : await policy.ChangedFilesAsync(binding, range, ct);
        var passes = MatchesPaths(repo, ReviewTriggerSnapshot.PathsOf(files));
        repositoryState.PathVerdicts[pr.Number] = (pr.HeadSha, filter, passes);
        return passes;
    }

    /// <summary>
    /// A review service in its own scope, acting as <paramref name="actor"/>: a background scope has no
    /// request to resolve the viewer from, and a failed save never leaks into the next action.
    /// </summary>
    private async Task<T> WithServiceAsync<T>(string actor, Func<ReviewService, Task<T>> action)
    {
        await using var scope = scopes.CreateAsyncScope();
        var service = ActivatorUtilities.CreateInstance<ReviewService>(scope.ServiceProvider, new ReviewViewer(actor, null, []));
        return await action(service);
    }

    /// <summary>
    /// A review service, acting as <paramref name="actor"/>, whose context joins <paramref name="store"/>'s
    /// connection and open claim transaction, so the command's review write commits or rolls back with
    /// its claim. Its own change tracker keeps a failed save out of the next command.
    /// </summary>
    private async Task<T> WithClaimedServiceAsync<T>(IReviewPollingStore store, string actor, Func<ReviewService, Task<T>> action,
        CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var joined = scope.ServiceProvider.GetRequiredService<IReviewPollingStore>();
        await joined.JoinClaimAsync(store, ct);
        var service = ActivatorUtilities.CreateInstance<ReviewService>(scope.ServiceProvider, new ReviewViewer(actor, null, []));
        return await action(service);
    }

    /// <summary>
    /// Wakes the executor and republishes the run once its claim committed: the service's own wake and
    /// event ran inside the transaction, before the work was visible. Best effort.
    /// </summary>
    private async Task AnnounceAsync(Guid runId, string repo, CancellationToken ct)
    {
        policy?.TrackingChanged();
        await using var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ReviewExecutorSignal>().Wake();
        try
        {
            await scope.ServiceProvider.GetRequiredService<IEventBus>()
                .PublishToAllAsync(ReviewService.RunChangedEvent, new ReviewRunChangedEvent(runId), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogInformation(ex, "Polling {Repo}: the change event for review {RunId} was not published.", repo, runId);
        }
    }

    /// <summary>One PR's action; its failure is recorded and the pass goes on to the next PR.</summary>
    private async Task ActAsync(Tally tally, string what, Func<Task> action, CancellationToken ct)
    {
        try
        {
            await action();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            tally.Error = $"{what}: {Describe(ex)}";
            logger.LogWarning(ex, "Polling {Repo} {What} failed: {Error}", tally.Repo, what, tally.Error);
        }
    }

    private async Task<bool> BestEffortAsync(Func<Task> write, string repo, string commentId)
    {
        try
        {
            await write();
            return true;
        }
        catch (CodeHostException ex)
        {
            logger.LogInformation("Polling {Repo}: a reply or reaction for comment {CommentId} was not posted: {Error}", repo, commentId, ex.Message);
            return false;
        }
    }

    private sealed class CommentMemory
    {
        private readonly Queue<string> _order = new();
        public DateTime? Cursor { get; set; }
        public HashSet<string> Seen { get; } = new(StringComparer.Ordinal);

        public void Remember(string commentId)
        {
            if (!Seen.Add(commentId))
                return;
            _order.Enqueue(commentId);
            while (_order.Count > MaxRememberedComments)
                Seen.Remove(_order.Dequeue());
        }
    }

    private static string SteerText(string? steer) =>
        steer is null ? "" : $", steer: {(steer.Length <= 200 ? steer : steer[..199] + "…").ReplaceLineEndings(" ")}";

    private static string Describe(Exception ex) => ex switch
    {
        CodeHostException host => $"{host.Kind}: {host.Message}",
        HttpException http => http.Code is { } code ? $"{code}: {http.Message}" : http.Message,
        _ => ex.Message,
    };

    private DateTime Now() => time.GetUtcNow().UtcDateTime;

    private sealed class Tally(string repo, string trigger, ReviewTriggerLedger? ledger)
    {
        public string Repo { get; } = repo;
        public int Open { get; set; }
        public int Started { get; set; }
        public int Refreshed { get; set; }
        public int Commands { get; set; }
        public HashSet<string> AttemptedSummaries { get; } = new(StringComparer.Ordinal);
        public int PathSkipped { get; set; }
        public string? Error { get; set; }

        public void ObserveSync(int pr, DateTimeOffset started, ReviewThreadSyncResult sync)
        {
            var since = ledger?.RecordSync(Repo, pr, started);
            if (sync.Imported + sync.Replies + sync.Resolved > 0)
                Observe(pr, ReviewTriggerChange.Threads, null, sync.HasUntimedChange ? null : sync.LatestChangeAt, since);
        }

        public void Observe(int pr, ReviewTriggerChange change, string? value, DateTime? changedAt, DateTimeOffset? since = null) =>
            ledger?.Observe(Repo, trigger, pr, change, value, changedAt, since);

        public ReviewPollingRepoPassDto ToDto() => new(Repo, Open, Started, Refreshed, Commands, Error, PathSkipped);
    }
}

/// <summary>In-memory admission and last-pass state for each configured code-host repository.</summary>
public sealed class ReviewPollingState
{
    private readonly ConcurrentDictionary<(ReviewHost Host, string Repo), RepositoryState> _repos = new();
    private readonly ConcurrentDictionary<string, ReviewRepositoryLock> _identityGates = new(StringComparer.Ordinal);

    /// <summary>GitHub #322: the repository's lock: a pass takes all of it, one PR's work takes that PR.</summary>
    internal ReviewRepositoryLock GateForIdentity(string repositoryKey) => _identityGates.GetOrAdd(repositoryKey, _ => new ReviewRepositoryLock());

    private static (ReviewHost, string) Key(ReviewPollingRepo repo) => (repo.Host, repo.Repo.Trim().ToLowerInvariant());

    internal static IEnumerable<ReviewPollingRepo> ConfiguredRepositories(
        ReviewPollingSettings settings, IReadOnlyDictionary<ReviewPollingRepo, string>? repositoryGrants = null) =>
        settings.Repos.Where(repo => !string.IsNullOrWhiteSpace(repo.Repo)
            && (repositoryGrants is null || repositoryGrants.ContainsKey(repo))).DistinctBy(Key);

    internal RepositoryState For(ReviewPollingRepo repo) => _repos.GetOrAdd(Key(repo), _ => new RepositoryState());

    internal sealed record RepositorySnapshot(
        bool Running, string? RunningRepositoryKey, ReviewPollingPassDto? Last, string? LastRepositoryKey);

    internal sealed class RepositoryState
    {
        private RepositorySnapshot _snapshot = new(false, null, null, null);

        // Serialize updates to one configured alias's last-pass snapshot independently of the identity gate.
        internal SemaphoreSlim Gate { get; } = new(1, 1);
        // The path filter's verdict per open PR, by head and filter (GitHub #85).
        internal ConcurrentDictionary<int, (string HeadSha, string Filter, bool Passes)> PathVerdicts { get; } = new();
        internal RepositorySnapshot Snapshot => Volatile.Read(ref _snapshot);
        internal void Start() => Volatile.Write(ref _snapshot, Snapshot with { Running = true, RunningRepositoryKey = null });
        internal void Identify(string? repositoryKey) =>
            Volatile.Write(ref _snapshot, Snapshot with { RunningRepositoryKey = repositoryKey });
        internal void Record(ReviewPollingPassDto pass, string? repositoryKey) =>
            Volatile.Write(ref _snapshot, Snapshot with { Last = pass, LastRepositoryKey = repositoryKey });
        internal void Finish() => Volatile.Write(ref _snapshot, Snapshot with { Running = false });
    }

    public ReviewPollingDto ToDto(ReviewPollingSettings settings, IReadOnlyDictionary<ReviewPollingRepo, string>? repositoryGrants = null)
    {
        var configured = ConfiguredRepositories(settings, repositoryGrants).ToArray();
        var repos = configured
            .Select(r => new ReviewPollingRepoDto(r.Repo.Trim(), r.Host, r.BaseBranches, r.IncludeDrafts, r.EffectiveSkipLabels, r.RequireLabel,
                r.IncludePaths, r.ExcludePaths, r.MatchAllPaths ? "all" : "any"))
            .ToList();
        var snapshots = configured.Select(repo =>
        {
            var snapshot = _repos.TryGetValue(Key(repo), out var state) ? state.Snapshot : null;
            if (repositoryGrants is null || snapshot is null)
                return snapshot;
            var key = repositoryGrants[repo];
            return snapshot with
            {
                Running = snapshot.Running && key == snapshot.RunningRepositoryKey,
                Last = key == snapshot.LastRepositoryKey ? snapshot.Last : null,
            };
        }).ToArray();
        var passes = snapshots.Select(snapshot => snapshot?.Last).OfType<ReviewPollingPassDto>().ToArray();
        ReviewPollingPassDto? pass = null;
        if (passes.MaxBy(item => item.FinishedAt) is { } latest)
        {
            var history = passes.SelectMany(item => item.Repos).Select(repo =>
                repositoryGrants is not null && repo.Error is not null
                    ? repo with { Error = "An operator can inspect the polling error." }
                    : repo).ToArray();
            pass = new ReviewPollingPassDto(latest.Trigger, passes.Min(item => item.StartedAt), latest.FinishedAt,
                history.All(repo => repo.Error is null), history);
        }
        return new ReviewPollingDto(settings.Enabled, (int)settings.Interval.TotalSeconds, settings.Prefix, repos,
            snapshots.Any(snapshot => snapshot?.Running == true), pass);
    }
}

/// <summary>
/// A PR comment command: <c>&lt;prefix&gt; review [steer]</c> or <c>&lt;prefix&gt; recheck</c>, at the start of
/// the comment (a quoted command does not count). The steer is the rest of the comment. GitHub #228: <c>&lt;prefix&gt; accept F1
/// &lt;reason&gt;</c> and <c>&lt;prefix&gt; wontfix F1 &lt;reason&gt;</c> answer a finding: <see cref="FindingKey"/> is the key and
/// <see cref="Steer"/> the reason (either is null when missing, and the command is refused with its usage).
/// </summary>
public sealed partial record ReviewCommand(string Verb, string? Steer)
{
    public const string CheckFixes = "check-fixes";
    public const string Review = "review";
    public const string Recheck = "recheck";
    internal bool IsReviewRequest => Request is not null;

    /// <summary>GitHub #307: the review request on the code host this command stands for; null for a comment.</summary>
    internal CodeHostReviewRequest? Request { get; init; }

    /// <summary>GitHub #351: a comment that addresses the bot by name (<see cref="ReviewMentions"/>): a review request with a steer.</summary>
    internal bool IsMention { get; init; }

    /// <summary>GitHub #352: what the mention asks for; null for anything but a mention.</summary>
    internal ReviewMentionIntent? MentionIntent { get; init; }

    /// <summary>A request addressed to the bot (Re-request review or a mention): a round on the live head, skipping the debounce.</summary>
    internal bool IsAddressedRequest => IsReviewRequest || IsMention;

    // The trigger column holds 64 characters. The claim id lives separately, so the history can show the login.
    internal const string RequestPrefix = "Re-request review by ";
    internal static string? RequestedBy(string? trigger) =>
        trigger?.StartsWith(RequestPrefix, StringComparison.Ordinal) == true ? trigger[RequestPrefix.Length..] : null;
    public const string Skip = "skip";
    public const string Unskip = "unskip";
    public const string Pause = "pause";
    public const string Resume = "resume";
    public const string Accept = "accept";
    public const string WontFix = "wontfix";

    /// <summary>GitHub #237: <c>flow &lt;name&gt;</c> sets the PR's flow; a bare <c>flow</c> says which it follows and lists the flows.</summary>
    public const string Flow = "flow";

    public bool IsPolicyCommand => Verb is Skip or Unskip or Pause or Resume;

    /// <summary>GitHub #237: <see cref="Flow"/>; like a policy command, it is also the PR author's.</summary>
    public bool IsFlowCommand => Verb is Flow;

    /// <summary>GitHub #228: a command that answers one finding (<see cref="Accept"/>, <see cref="WontFix"/>).</summary>
    public bool IsFindingCommand => Verb is Accept or WontFix;

    /// <summary>GitHub #228: the finding a finding command names (<c>F1</c>), or null when the comment names none.</summary>
    public string? FindingKey { get; init; }

    private const string AnswerPrefix = "<!-- antiphon:comment:";

    /// <summary>
    /// A prefix command, else (GitHub #351) a mention of one of <paramref name="mentions"/> as a <see cref="Review"/> request whose steer
    /// is the rest of the comment. The bot's own comments and other bots' never count as mentions.
    /// </summary>
    public static ReviewCommand? Parse(string body, string prefix, IReadOnlyCollection<string> mentions, string? author)
    {
        if (Parse(body, prefix) is { } command)
            return command;
        if (mentions.Count == 0 || string.IsNullOrWhiteSpace(author) || ReviewCostReport.IsBot(author)
            || mentions.Contains(author.Trim().ToLowerInvariant()))
            return null;
        if (ReviewMentions.Steer(body, mentions) is not { } steer)
            return null;
        // GitHub #352: thanks or an acknowledgement is not a request: no round, no reaction, no reply.
        var intent = ReviewMentionIntents.Classify(steer);
        return intent.Kind == ReviewMentionIntentKind.ThanksOrAck
            ? null
            : new ReviewCommand(Review, steer.Length == 0 ? null : steer) { IsMention = true, MentionIntent = intent };
    }

    public static ReviewCommand? Parse(string body, string prefix)
    {
        var text = body.TrimStart();
        if (prefix.Length == 0 || !text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return null;
        var rest = text[prefix.Length..];
        if (rest.Length == 0 || !char.IsWhiteSpace(rest[0]))
            return null;
        rest = rest.TrimStart();
        var end = 0;
        while (end < rest.Length && !char.IsWhiteSpace(rest[end]))
            end++;
        var verb = rest[..end].ToLowerInvariant();
        var steer = rest[end..].Trim();
        if (steer.Length > ReviewService.MaxSteerPromptLength)
            steer = steer[..ReviewService.MaxSteerPromptLength];
        return verb switch
        {
            Review or Skip or Pause or CheckFixes => new ReviewCommand(verb, steer.Length == 0 ? null : steer),
            Unskip or Resume => new ReviewCommand(verb, null),
            Recheck => new ReviewCommand(Recheck, null),
            Accept or WontFix => FindingCommand(verb, steer),
            Flow => new ReviewCommand(Flow, steer.Length == 0 ? null : steer.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries)[0]),
            _ => null,
        };
    }

    [GeneratedRegex(@"^[Ff][0-9]+$")]
    private static partial Regex FindingKeyPattern();

    private static ReviewCommand FindingCommand(string verb, string rest)
    {
        var end = 0;
        while (end < rest.Length && !char.IsWhiteSpace(rest[end]))
            end++;
        var first = rest[..end];
        if (!FindingKeyPattern().IsMatch(first))
            return new ReviewCommand(verb, rest.Length == 0 ? null : rest);
        var reason = rest[end..].Trim();
        return new ReviewCommand(verb, reason.Length == 0 ? null : reason) { FindingKey = first.ToUpperInvariant() };
    }

    /// <summary><c>comment:&lt;id&gt;</c>: the trigger, or the wait summary token, that records the command.</summary>
    public static string Marker(string commentId) => $"comment:{commentId}";

    /// <summary>The hidden tag a reply carries, so a refused command is not answered again after a restart.</summary>
    public static string AnswerTag(string commentId) => $"{AnswerPrefix}{commentId} -->";

    /// <summary>The comment ids a reply's hidden tags answer.</summary>
    public static IEnumerable<string> AnsweredIds(string body)
    {
        var at = 0;
        while ((at = body.IndexOf(AnswerPrefix, at, StringComparison.Ordinal)) >= 0)
        {
            var start = at + AnswerPrefix.Length;
            var end = body.IndexOf(" -->", start, StringComparison.Ordinal);
            if (end < 0)
                yield break;
            yield return body[start..end];
            at = end;
        }
    }
}
