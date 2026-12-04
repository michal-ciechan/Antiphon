using System.Collections.Concurrent;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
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
/// <c>/antiphon recheck</c> is the same with no steer. Each gets an <c>eyes</c> reaction and a short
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
public sealed class ReviewPoller(
    IServiceScopeFactory scopes,
    ReviewPollingState state,
    IOptions<ReviewPollingSettings> options,
    TimeProvider time,
    ILogger<ReviewPoller> logger,
    ReviewTriggerHealth? triggers = null) : BackgroundService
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
        if (!options.Value.Enabled)
        {
            logger.LogInformation("Review polling is off (Review:Polling:Enabled); POST /api/review-polling/poll still runs a pass.");
            return;
        }

        await Task.Yield();
        while (!stoppingToken.IsCancellationRequested)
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

            try
            {
                await WaitForNextPassAsync(stoppingToken);
            }
            catch (OperationCanceledException)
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
        var settings = options.Value;
        var started = Now();
        var results = new List<ReviewPollingRepoPassDto>();
        foreach (var repo in ReviewPollingState.ConfiguredRepositories(settings, repositoryGrants))
        {
            if (ct.IsCancellationRequested)
                break;

            results.Add(await PollConfiguredRepoAsync(repo, settings, trigger, repositoryGrants?.GetValueOrDefault(repo), ct));
        }
        return new ReviewPollingPassDto(trigger, started, Now(), !ct.IsCancellationRequested && results.All(r => r.Error is null), results);
    }

    /// <summary>GitHub #100: one repository's pass now, for an event that names it; the same admission and history as a timed pass.</summary>
    public Task<ReviewPollingRepoPassDto> PollRepositoryAsync(ReviewPollingRepo repo, string trigger, CancellationToken ct) =>
        PollConfiguredRepoAsync(repo, options.Value, trigger, null, ct);

    /// <summary>GitHub #100: the code host repository id a configured repo was last verified as, or null before its first pass.</summary>
    public long? KnownRepositoryId(ReviewPollingRepo repo)
    {
        var key = state.For(repo).Snapshot.LastRepositoryKey;
        return key is not null && long.TryParse(key[(key.LastIndexOf('|') + 1)..], out var id) ? id : null;
    }

    private async Task<ReviewPollingRepoPassDto> PollConfiguredRepoAsync(ReviewPollingRepo repo, ReviewPollingSettings settings, string trigger,
        string? grant, CancellationToken ct)
    {
        var repository = state.For(repo);
        await repository.Gate.WaitAsync(ct);
        repository.Start();
        try
        {
            var repoStart = Now();
            var (result, key) = await PollRepoAsync(repo, settings, grant, repository, ct);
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
        ReviewPollingRepo repo, ReviewPollingSettings settings, string? grantedKey,
        ReviewPollingState.RepositoryState repositoryState, CancellationToken ct)
    {
        var name = repo.Repo.Trim();
        var tally = new Tally(name);
        string? repositoryKey = null;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var router = scope.ServiceProvider.GetRequiredService<CodeHostRouter>();
            var binding = router.AuditWrites(router.Resolve(repo.Host, name, null, null, null));
            if (!binding.Host.Capabilities.CanListPullRequests)
                throw new CodeHostException(CodeHostFailureKind.Unsupported, $"The {repo.Host} code host cannot list pull requests, so {name} cannot be polled.");

            var repository = await binding.Host.GetRepositoryIdentityAsync(binding.Target, ct)
                ?? throw new CodeHostException(CodeHostFailureKind.Rejected, "The repository identity could not be verified.");
            repositoryKey = repository.Key;
            if (grantedKey is not null && repositoryKey != grantedKey)
                throw new CodeHostException(CodeHostFailureKind.Rejected, "The configured repository identity changed.");
            repositoryState.Identify(repositoryKey);
            binding = binding with { Target = binding.Target with { Repository = repository } };
            var gate = state.GateForIdentity(repositoryKey);
            await gate.WaitAsync(ct);
            try
            {
                await PollVerifiedRepositoryAsync(db, binding, repo, name, repositoryKey, settings, repositoryState, tally, ct);
            }
            finally
            {
                gate.Release();
            }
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

    private async Task PollVerifiedRepositoryAsync(AppDbContext db, CodeHostBinding binding, ReviewPollingRepo repo,
        string name, string repositoryKey, ReviewPollingSettings settings, ReviewPollingState.RepositoryState repositoryState, Tally tally, CancellationToken ct)
    {
        var open = (await binding.Host.ListOpenPullRequestsAsync(binding.Target, ct)).GroupBy(p => p.Number).ToDictionary(g => g.Key, g => g.First());
        await ReportUnboundRunsAsync(db, repo.Host, name, ct);
        tally.Open = open.Count;
        await HandleCommentsAsync(db, binding, repo, name, repositoryKey, open, settings, tally, ct);

        var existing = await LatestRunsAsync(db, repo.Host, repositoryKey, ct);
        foreach (var gone in repositoryState.PathVerdicts.Keys.Where(n => !open.ContainsKey(n)).ToList())
            repositoryState.PathVerdicts.TryRemove(gone, out _);
        foreach (var pr in open.Values.Where(p => !existing.ContainsKey(p.Number) && Matches(repo, p)).OrderBy(p => p.Number).ToList())
        {
            await ActAsync(tally, $"#{pr.Number}", async () =>
            {
                if (!await PassesPathFilterAsync(binding, repo, repositoryState, pr, ct))
                {
                    tally.PathSkipped++;
                    return;
                }

                await WithServiceAsync(PollerActor, s => s.CreateRunAsync(
                    new CreateReviewRunRequest(repo.Host, name, pr.Number), "opened", null, repositoryKey, ct));
                tally.Started++;
            }, ct);
        }

        // A queued run is the executor's next work, and its intake pins the current head; refreshing
        // it again before then would start a second iteration for the same push. A running run is
        // mid-walk: its own branch update may have just moved the head that the walk has not saved
        // yet (live, 2026-11-23: the bot's base-only rebase was refreshed as a push and started a
        // new round). The next pass sees the settled run.
        var current = await LatestRunsAsync(db, repo.Host, repositoryKey, ct);
        foreach (var run in current.Values.Where(r => r.Walked
                     && r.Status is not (ReviewRunStatus.Closed or ReviewRunStatus.Merged or ReviewRunStatus.Queued or ReviewRunStatus.Running)))
        {
            var due = !open.TryGetValue(run.PrNumber, out var listed) || !string.Equals(listed.HeadSha, run.HeadSha, StringComparison.OrdinalIgnoreCase);
            if (!due)
            {
                // GitHub #64: a run with nothing to refresh still picks up replies, resolved threads and other reviewers' comments.
                if (settings.SyncThreads)
                    await ActAsync(tally, $"#{run.PrNumber} threads", () => WithServiceAsync(PollerActor, s => s.SyncRunThreadsAsync(run.Id, ct)), ct);
                continue;
            }
            await ActAsync(tally, $"#{run.PrNumber}", async () =>
            {
                await WithServiceAsync(PollerActor, async s =>
                {
                    await s.RefreshAsync(run.Id, ct);
                    return true;
                });
                tally.Refreshed++;
            }, ct);
        }
    }

    /// <summary>The comment commands since the repo's cursor; see the class summary for the rules.</summary>
    private async Task HandleCommentsAsync(AppDbContext db, CodeHostBinding binding, ReviewPollingRepo repo, string name, string repositoryKey,
        IReadOnlyDictionary<int, CodeHostOpenPullRequest> open, ReviewPollingSettings settings, Tally tally, CancellationToken ct)
    {
        var floor = _startedAt - 2 * settings.Interval;
        await ReconcileAcknowledgementsAsync(db, binding, name, repositoryKey, floor, open, ct);
        var memory = _comments.GetOrAdd(repositoryKey, _ => new CommentMemory());
        var since = memory.Cursor ?? floor;
        var comments = await binding.Host.ListConversationCommentsAsync(binding.Target, since, ct);
        var answered = comments.SelectMany(c => ReviewCommand.AnsweredIds(c.Body)).ToHashSet(StringComparer.Ordinal);

        // The cursor is the newest comment seen (the listing's since is inclusive), held back to the
        // oldest command that failed for a transient reason so the next pass retries it.
        var next = comments.Count > 0 ? comments.Max(c => c.CreatedAt) : since;
        DateTime? retryFrom = null;
        foreach (var comment in comments.OrderBy(c => c.CreatedAt))
        {
            if (comment.CreatedAt < floor || memory.Seen.Contains(comment.Id) || ReviewCommand.Parse(comment.Body, settings.Prefix) is not { } command)
                continue;
            var marker = ReviewCommand.Marker(comment.Id);
            if (!TrustedAssociations.Contains(comment.AuthorAssociation))
            {
                logger.LogInformation("Ignored {Verb} on {Repo}#{Pr} from {Login} ({Association}).", command.Verb, name, comment.PrNumber,
                    comment.AuthorLogin, comment.AuthorAssociation);
                memory.Remember(comment.Id);
                continue;
            }

            if (answered.Contains(comment.Id))
            {
                memory.Remember(comment.Id);
                continue;
            }

            try
            {
                if (await TryHandleCommandAsync(db, binding, repo, name, repositoryKey, open, comment, command, marker, tally, ct))
                    tally.Commands++;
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

    private async Task<bool> TryHandleCommandAsync(AppDbContext db, CodeHostBinding binding, ReviewPollingRepo repo,
        string name, string repositoryKey, IReadOnlyDictionary<int, CodeHostOpenPullRequest> open,
        CodeHostConversationComment comment, ReviewCommand command, string marker, Tally tally, CancellationToken ct)
    {
        var headSha = open.GetValueOrDefault(comment.PrNumber)?.HeadSha;
        var target = binding.Target with { PrNumber = comment.PrNumber, HeadRef = headSha };
        var conversation = binding.Host.Capabilities.CanPostConversation;
        // One transaction holds the claim, the review write (ActOnCommandAsync joins it) and the reply
        // text: a second server blocks on the uncommitted claim row and either finds it committed with
        // the work and its pending reply, or takes it after a rollback that also removed the work. The
        // reply is sent only after commit, so it never announces work that a lost connection rolled
        // back; a reply lost after commit is resent by a later pass, never the command (GH-56 D-4).
        string? reply;
        await using (var claim = await db.Database.BeginTransactionAsync(ct))
        {
            var claimed = await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "ReviewPollingCommandClaims" ("RepositoryKey", "CommentId", "PrNumber", "ClaimedAt", "AckAttempts")
                VALUES ({repositoryKey}, {comment.Id}, {comment.PrNumber}, {Now()}, 0) ON CONFLICT DO NOTHING
                """, ct);
            if (claimed == 0)
                return false;

            // A marker with no claim row predates the shared transaction; the command is already handled.
            if (await HandledAsync(db, repo.Host, repositoryKey, marker, ct))
            {
                await claim.CommitAsync(ct);
                return false;
            }

            var (text, queuedRun) = await ActOnCommandAsync(db, repo, name, repositoryKey, open, comment, command, marker, tally, ct);
            reply = conversation ? $"{text}\n\n{ReviewCommand.AnswerTag(comment.Id)}" : null;
            if (reply is not null)
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE "ReviewPollingCommandClaims" SET "Reply" = {reply}
                    WHERE "RepositoryKey" = {repositoryKey} AND "CommentId" = {comment.Id}
                    """, ct);
            await claim.CommitAsync(ct);
            if (queuedRun is { } runId)
                await AnnounceAsync(runId, name, ct);
        }

        if (reply is not null)
        {
            await BestEffortAsync(() => binding.Host.AddCommentReactionAsync(target, comment.Id, "eyes", ct), name, comment.Id);
            await AcknowledgeAsync(db, binding, name, repositoryKey, comment.Id, comment.PrNumber, reply, ct, headSha);
        }

        return true;
    }

    /// <summary>
    /// Resends the stored replies of commands this repository accepted but never acknowledged (a
    /// crash after commit, or a failed send), oldest first and at most
    /// <see cref="MaxAcknowledgementsPerPass"/> a pass. A reply already on the PR (its answer tag is in
    /// a comment listed since the claim) is stamped instead. The command itself is never run again.
    /// </summary>
    private async Task ReconcileAcknowledgementsAsync(AppDbContext db, CodeHostBinding binding, string name, string repositoryKey,
        DateTime floor, IReadOnlyDictionary<int, CodeHostOpenPullRequest> open, CancellationToken ct)
    {
        if (!binding.Host.Capabilities.CanPostConversation)
            return;
        var pending = await db.Set<ReviewPollingCommandClaim>().AsNoTracking()
            .Where(claim => claim.RepositoryKey == repositoryKey && claim.Reply != null && claim.AcknowledgedAt == null
                && claim.PrNumber != null && claim.AckAttempts < MaxAcknowledgementAttempts)
            .OrderBy(claim => claim.ClaimedAt).ThenBy(claim => claim.CommentId)
            .Take(MaxAcknowledgementsPerPass)
            .ToListAsync(ct);
        if (pending.Count == 0)
            return;

        HashSet<string> answered;
        try
        {
            var since = pending.Min(claim => claim.ClaimedAt) ?? floor;
            answered = (await binding.Host.ListConversationCommentsAsync(binding.Target, since, ct))
                .SelectMany(comment => ReviewCommand.AnsweredIds(comment.Body)).ToHashSet(StringComparer.Ordinal);
        }
        catch (CodeHostException ex)
        {
            logger.LogInformation("Polling {Repo}: pending acknowledgements wait for the next pass: {Error}", name, ex.Message);
            return;
        }

        foreach (var claim in pending)
        {
            if (answered.Contains(claim.CommentId))
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE "ReviewPollingCommandClaims" SET "AcknowledgedAt" = {Now()}
                    WHERE "RepositoryKey" = {repositoryKey} AND "CommentId" = {claim.CommentId} AND "AcknowledgedAt" IS NULL
                    """, ct);
                continue;
            }

            var prNumber = claim.PrNumber!.Value;
            await AcknowledgeAsync(db, binding, name, repositoryKey, claim.CommentId, prNumber, claim.Reply!, ct,
                open.GetValueOrDefault(prNumber)?.HeadSha);
        }
    }

    /// <summary>
    /// Sends a claimed command's stored reply under its claim row's lock and stamps it in the same
    /// transaction, so another server waits and then finds it acknowledged. A failed send counts an
    /// attempt; after <see cref="MaxAcknowledgementAttempts"/> the reply is left with a warning.
    /// </summary>
    private async Task AcknowledgeAsync(AppDbContext db, CodeHostBinding binding, string name, string repositoryKey,
        string commentId, int prNumber, string reply, CancellationToken ct, string? headSha)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var due = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "ReviewPollingCommandClaims" SET "AckAttempts" = "AckAttempts" + 1
            WHERE "RepositoryKey" = {repositoryKey} AND "CommentId" = {commentId} AND "Reply" IS NOT NULL
              AND "AcknowledgedAt" IS NULL AND "AckAttempts" < {MaxAcknowledgementAttempts}
            """, ct);
        if (due == 0)
            return;

        var target = binding.Target with { PrNumber = prNumber, HeadRef = headSha };
        // GitHub #135: an empty reply is never posted; it is stamped as answered so it is not resent.
        var empty = ReviewPostGuard.SkipEmpty(reply, logger, null, $"reply to comment {commentId} on #{prNumber} ({name})");
        if (empty || await BestEffortAsync(() => binding.Host.PostConversationCommentAsync(target, reply, ct), name, commentId))
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "ReviewPollingCommandClaims" SET "AcknowledgedAt" = {Now()}
                WHERE "RepositoryKey" = {repositoryKey} AND "CommentId" = {commentId}
                """, ct);
            await transaction.CommitAsync(ct);
            return;
        }

        var attempts = await db.Set<ReviewPollingCommandClaim>().AsNoTracking()
            .Where(claim => claim.RepositoryKey == repositoryKey && claim.CommentId == commentId)
            .Select(claim => claim.AckAttempts).SingleAsync(ct);
        await transaction.CommitAsync(ct);
        if (attempts >= MaxAcknowledgementAttempts)
            logger.LogWarning("Polling {Repo}: the reply to comment {CommentId} on #{Pr} was not posted after {Attempts} attempts; it is no longer resent.",
                name, commentId, prNumber, attempts);
    }

    /// <summary>
    /// Starts a run or asks for a round inside the claim transaction, returning the queued run. A
    /// finished, gated or busy run returns a refusal and no run.
    /// </summary>
    private async Task<(string Reply, Guid? QueuedRun)> ActOnCommandAsync(AppDbContext db, ReviewPollingRepo repo, string name, string repositoryKey,
        IReadOnlyDictionary<int, CodeHostOpenPullRequest> open, CodeHostConversationComment comment, ReviewCommand command, string marker, Tally tally,
        CancellationToken ct)
    {
        if (!open.ContainsKey(comment.PrNumber))
            return ("This PR is not open, so Antiphon will not review it.", null);

        var latest = (await LatestRunsAsync(db, repo.Host, repositoryKey, ct)).GetValueOrDefault(comment.PrNumber);
        try
        {
            if (latest is null || latest.Status is ReviewRunStatus.Closed or ReviewRunStatus.Merged)
            {
                var run = await WithClaimedServiceAsync(db, comment.AuthorLogin, s =>
                    s.CreateRunAsync(new CreateReviewRunRequest(repo.Host, name, comment.PrNumber), marker, command.Steer, repositoryKey, ct), ct);
                tally.Started++;
                return ($"Review started, round {run.Round} queued{SteerText(command.Steer)}.", run.Id);
            }

            var updated = await WithClaimedServiceAsync(db, comment.AuthorLogin, s =>
                s.RequestRoundAsync(latest.Id, command.Steer, comment.AuthorLogin, marker, ct), ct);
            return ($"Round {updated.Round} queued{SteerText(command.Steer)}.", updated.Id);
        }
        catch (HttpException ex) when (ex.StatusCode is 404 or 409 or 422)
        {
            return ($"Not queued: {ex.Message}", null);
        }
    }

    /// <summary>True when an iteration's trigger is the marker, or a wait completed for it names it.</summary>
    private static async Task<bool> HandledAsync(AppDbContext db, ReviewHost host, string repositoryKey,
        string marker, CancellationToken ct)
    {
        var runs = RepositoryRuns(db, host, repositoryKey);
        var token = $"({marker})";
        return await runs.AnyAsync(run => run.Iterations.Any(i => i.Trigger == marker), ct)
            || await runs.AnyAsync(run => run.Nodes.Any(n => n.Kind == ReviewNodeKind.Wait
                && n.Summary != null && n.Summary.Contains(token)), ct);
    }

    private sealed record RunHead(Guid Id, int PrNumber, ReviewRunStatus Status, string HeadSha, DateTime StartedAt, bool Walked);

    /// <summary>The newest run of each PR in the repo.</summary>
    private static async Task<Dictionary<int, RunHead>> LatestRunsAsync(
        AppDbContext db, ReviewHost host, string repositoryKey, CancellationToken ct)
    {
        var rows = await RepositoryRuns(db, host, repositoryKey).AsNoTracking()
            .Where(r => r.Subject.PrNumber != null)
            .Select(r => new RunHead(r.Id, r.Subject.PrNumber!.Value, r.Status, r.Subject.HeadSha, r.StartedAt, r.Iterations.Any(i => i.HeadSha != null)))
            .ToListAsync(ct);
        return rows.GroupBy(r => r.PrNumber).ToDictionary(g => g.Key, g => g.MaxBy(r => r.StartedAt)!);
    }

    private static IQueryable<ReviewRun> RepositoryRuns(AppDbContext db, ReviewHost host, string repositoryKey) =>
        db.ReviewRuns.Where(run => run.Subject.Host == host && run.Subject.ProviderRepositoryKey == repositoryKey);

    private async Task ReportUnboundRunsAsync(AppDbContext db, ReviewHost host, string repo, CancellationToken ct)
    {
        var lower = repo.ToLowerInvariant();
        var unbound = await db.ReviewRuns.Where(run => run.Subject.Host == host && run.Subject.PrNumber != null
                && run.Subject.ProviderRepositoryKey == null && EF.Functions.Collate(run.Subject.Repo, "C").ToLower() == lower)
            .Select(run => run.Id).ToListAsync(ct);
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

        var files = await binding.Host.ListChangedFilesAsync(binding.Target with { PrNumber = pr.Number },
            new CodeHostRange(pr.BaseRef, pr.HeadSha), ct);
        var passes = MatchesPaths(repo, files.SelectMany(f => f.PreviousPath is { } previous ? [f.Path, previous] : new[] { f.Path }));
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
    /// A review service, acting as <paramref name="actor"/>, whose context joins <paramref name="db"/>'s
    /// connection and open claim transaction, so the command's review write commits or rolls back with
    /// its claim. Its own change tracker keeps a failed save out of the next command.
    /// </summary>
    private async Task<T> WithClaimedServiceAsync<T>(AppDbContext db, string actor, Func<ReviewService, Task<T>> action,
        CancellationToken ct)
    {
        var claim = db.Database.CurrentTransaction
            ?? throw new InvalidOperationException("A polling command's review write needs its open claim transaction.");
        await using var scope = scopes.CreateAsyncScope();
        var joined = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        joined.Database.SetDbConnection(db.Database.GetDbConnection(), contextOwnsConnection: false);
        await joined.Database.UseTransactionAsync(claim.GetDbTransaction(), ct);
        var service = ActivatorUtilities.CreateInstance<ReviewService>(scope.ServiceProvider, new ReviewViewer(actor, null, []));
        return await action(service);
    }

    /// <summary>
    /// Wakes the executor and republishes the run once its claim committed: the service's own wake and
    /// event ran inside the transaction, before the work was visible. Best effort.
    /// </summary>
    private async Task AnnounceAsync(Guid runId, string repo, CancellationToken ct)
    {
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

    private sealed class Tally(string repo)
    {
        public string Repo { get; } = repo;
        public int Open { get; set; }
        public int Started { get; set; }
        public int Refreshed { get; set; }
        public int Commands { get; set; }
        public int PathSkipped { get; set; }
        public string? Error { get; set; }

        public ReviewPollingRepoPassDto ToDto() => new(Repo, Open, Started, Refreshed, Commands, Error, PathSkipped);
    }
}

/// <summary>In-memory admission and last-pass state for each configured code-host repository.</summary>
public sealed class ReviewPollingState
{
    private readonly ConcurrentDictionary<(ReviewHost Host, string Repo), RepositoryState> _repos = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _identityGates = new(StringComparer.Ordinal);

    internal SemaphoreSlim GateForIdentity(string repositoryKey) => _identityGates.GetOrAdd(repositoryKey, _ => new SemaphoreSlim(1, 1));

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
/// the comment (a quoted command does not count). The steer is the rest of the comment.
/// </summary>
public sealed record ReviewCommand(string Verb, string? Steer)
{
    public const string Review = "review";
    public const string Recheck = "recheck";

    private const string AnswerPrefix = "<!-- antiphon:comment:";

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
            Review => new ReviewCommand(Review, steer.Length == 0 ? null : steer),
            Recheck => new ReviewCommand(Recheck, null),
            _ => null,
        };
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
