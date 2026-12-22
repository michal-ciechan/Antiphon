using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using static Antiphon.Server.Domain.Entities.ReviewApprovalDelivery;

namespace Antiphon.Server.Application.Review;

/// <summary>Business writers append under their run lock. Only the target's sender takes the publication lock.</summary>
public sealed class ReviewApprovalPublisher(
    IReviewApprovalStore store, IReviewServiceStore runStore, CodeHostRouter router, IServiceScopeFactory scopes,
    IOptions<ReviewSettings> settings, IOptions<ReviewCodeHostSettings> hosts, IOptions<ReviewKafkaEventSettings> audit,
    TimeProvider time, ILogger<ReviewApprovalPublisher> logger)
{
    internal const int BatchSize = 32;
    private DateTime Now => time.GetUtcNow().UtcDateTime;
    internal IReviewApprovalStore Store => store;

    internal ReviewApprovalIntent? Stage(ReviewRun run, int iteration, string sha, CodeHostStatusState state, string description,
        bool required = false, Guid? execution = null, bool promotion = false, bool link = true)
    {
        if (run.Subject.Host != ReviewHost.GitHub || run.DryRun && !promotion || run.Subject.PrNumber is not { } number)
            return null;
        var binding = router.Resolve(run.Subject);
        if (!binding.Host.Capabilities.SupportsCommitStatuses)
            return null;
        // A legacy unbound subject stays unbound. GitHub refuses such writes, including after a retry.
        var intent = new ReviewApprovalIntent
        {
            RunId = run.Id, Iteration = iteration, ExecutionId = execution, Required = required,
            HostId = binding.Target.HostId, Repo = binding.Target.Repo, PrNumber = number,
            RepositoryKey = Key(binding.Target), Sha = sha.ToLowerInvariant(),
            State = state.ToString(), Description = description, NextAttemptAt = Now,
            TargetUrl = link ? ReviewRunUrl.Create(settings.Value.PublicBaseUrl, run.Id) : null,
        };
        store.Append(intent);
        return intent;
    }

    private static string Key(CodeHostTarget target) => target.Repository?.Key ?? $"unbound:{target.HostId}:{target.Repo}";

    internal async Task<ReviewApprovalIntent?> ReenterAsync(ReviewRun run, int iteration, CancellationToken ct)
    {
        if (run.DryRun || run.Subject.Host != ReviewHost.GitHub)
            return null;
        var head = run.Subject.HeadSha;
        return await store.HasApprovalAsync(Key(router.Resolve(run.Subject).Target), head.ToLowerInvariant(), ct)
            ? Stage(run, iteration, head, CodeHostStatusState.Pending, "Reviewing changes again") : null;
    }

    internal async Task<ReviewApprovalIntent?> StageWatchAsync(ReviewRun run, int iteration, ReviewChecksWatch.Change change, CancellationToken ct)
    {
        var repository = Key(router.Resolve(run.Subject).Target);
        var head = run.Subject.HeadSha;
        var sha = head.ToLowerInvariant();
        var latest = await store.LatestAsync(repository, sha, ct);
        if (latest?.RunId != run.Id || latest.Iteration != iteration || latest.Delivery == Superseded)
            latest = null;
        var checks = change.Checks;
        var decision = change.Current;
        var failure = latest?.State == nameof(CodeHostStatusState.Failure) ? latest : null;
        if (change.Previous is { Comment: { } text } prior)
        {
            // A peer can take the status, but the outstanding notice belongs to this run's last watch Failure.
            var original = failure ?? await store.ForStepAsync(run.Id, iteration, null, nameof(CodeHostStatusState.Failure), ct);
            if (original?.Delivery == Published && original.RepositoryKey == repository && original.Sha == sha
                && original.Description == prior.Description)
            {
                if (prior.Announcement == decision?.Announcement)
                {
                    run.ChecksJson = change.Keep(checks, pending: true);
                    return original;
                }
                change.ConfirmedComments.Enqueue(text);
            }
        }

        // A waiver ends on green without a POST. Keep a real announcement while its restoration is still queued.
        if (decision?.State == CodeHostStatusState.Success && failure is null
            && latest is not { Description: ReviewChecksWatch.Restored, Delivery: PendingPublish })
            checks = checks with { Announced = null };
        run.ChecksJson = change.Keep(checks, pending: true);
        if (decision is null)
            return null;
        if (checks.State == "pending")
        {
            // A saved notice can finish its own Failure, never issue a new decision over another owner.
            return failure?.Description == decision.Description ? failure : null;
        }
        if (decision.State == CodeHostStatusState.Success)
        {
            // Only this watch's Failure authorizes restoration. A comment (including a waiver) never does.
            if (failure is null)
                return null;
        }
        else if (decision.Comment is null && latest?.Description != ReviewChecksWatch.Restored)
            return null;
        else if (failure?.Description == decision.Description && failure.Delivery == Published)
            return failure;
        return Stage(run, iteration, head, decision.State, decision.Description, link: false);
    }

    internal Task WatchCommittedAsync(ReviewRun run, ReviewChecksWatch.Change change, ReviewApprovalIntent? intent, CancellationToken ct)
    {
        var observed = run.ChecksJson;
        var decision = change.Current;
        var comments = change.ConfirmedComments;
        if (comments.Count == 0 && (intent is null || decision is { State: CodeHostStatusState.Failure, Comment: null }))
            return AfterCommitAsync(intent, ct);
        return AfterCommitAsync(async () =>
        {
            await using var scope = scopes.CreateAsyncScope();
            var services = scope.ServiceProvider;
            var work = services.GetRequiredService<IUnitOfWork>();
            var runs = services.GetRequiredService<IReviewServiceStore>();
            var hosts = services.GetRequiredService<CodeHostRouter>();
            var binding = hosts.AuditWrites(hosts.Resolve(run.Subject), run.Id, change.Checks.HeadSha);
            var before = comments.Count;
            try
            {
                while (comments.TryPeek(out var text))
                {
                    if (binding.Host.Capabilities.CanPostConversation)
                        await binding.Host.PostConversationCommentAsync(binding.Target, text, ct);
                    comments.Dequeue();
                }
            }
            catch (CodeHostException) { /* Keep unsent notices without holding up the current status. */ }
            var confirmed = intent is not null && (intent.Delivery == Published || await DriveAsync(intent, ct) == Published);
            if (confirmed && decision?.Comment is { } comment && binding.Host.Capabilities.CanPostConversation)
            {
                try { await binding.Host.PostConversationCommentAsync(binding.Target, comment, ct); }
                catch (CodeHostException) { confirmed = false; }
            }
            if (!confirmed && before == comments.Count)
                return;
            await using var transaction = await work.BeginAsync(ct);
            await runs.LockRunWriteAsync(run.Id, ct);
            var current = await runs.GetRunTrackedAsync(run.Id, ct);
            if (current.ChecksJson != observed || ReviewChecksWait.Snapshot(observed, change.Checks.HeadSha) is not { } checks)
                return;
            if (confirmed)
                checks = checks with { Announced = decision?.Announcement };
            current.ChecksJson = change.Keep(checks, pending: !confirmed);
            await work.SaveAsync(ct);
            await transaction.CommitAsync(ct);
            run.ChecksJson = current.ChecksJson;
        });
    }

    // Nested service scopes join the command owner. Its batch reaches the repository owner only on commit.
    // These callbacks are a latency optimization. The database is the queue on every interrupted path.
    private static readonly AsyncLocal<Batch?> Active = new();
    internal static Batch Defer(CancellationToken ct, bool claim = false)
    {
        var batch = new Batch(claim ? Active.Value : null, ct) { Committed = !claim };
        Active.Value = batch;
        return batch;
    }

    internal sealed class Batch(Batch? parent, CancellationToken ct) : IAsyncDisposable
    {
        internal bool Committed;
        internal readonly List<Func<Task>> Pending = [];
        public async ValueTask DisposeAsync()
        {
            Active.Value = parent;
            if (!Committed || ct.IsCancellationRequested)
                return;
            if (parent is not null)
                parent.Pending.AddRange(Pending);
            else
                foreach (var send in Pending)
                    await send();
        }
    }

    internal Task AfterCommitAsync(ReviewApprovalIntent? intent, CancellationToken ct) =>
        intent is null ? Task.CompletedTask : AfterCommitAsync(() => DriveAsync(intent, ct));

    private static Task AfterCommitAsync(Func<Task> send)
    {
        if (Active.Value is not { } batch)
            return send();
        batch.Pending.Add(send);
        return Task.CompletedTask;
    }

    internal async Task RecoverAsync(CancellationToken ct, int limit = BatchSize)
    {
        foreach (var due in await store.DueAsync(Now, limit, ct))
        {
            try { await DriveAsync(due, ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("Approval retry failed for run {RunId} sequence {Sequence}: {Reason}",
                    due.RunId, due.Sequence, ex.GetType().Name);
            }
        }
    }

    internal static string SenderKey(string key, string sha) => $"review-approval:{key}:{sha}";

    internal Task<ReviewApprovalDelivery> DriveAsync(ReviewApprovalIntent request, CancellationToken ct) =>
        DriveAsync(request, requiredPromotion: false, ct);

    internal async Task<ReviewApprovalDelivery> DriveAsync(ReviewApprovalIntent request, bool requiredPromotion, CancellationToken ct)
    {
        await using var owner = scopes.CreateAsyncScope();
        var services = owner.ServiceProvider;
        await using var lease = await services.GetRequiredService<IUnitOfWork>().BeginAsync(ct);
        var locks = services.GetRequiredService<IAdvisoryLocks>();
        var key = SenderKey(request.RepositoryKey, request.Sha);
        // A required promotion needs the current sender's verdict before it can make the run live.
        if (requiredPromotion)
            await locks.AcquireAsync(key, ct);
        else if (!await locks.TryAcquireAsync(key, ct))
            return PendingPublish;

        // Separate connection for autocommitted attempt and completion. No business or delivery row lock spans I/O.
        await using var delivery = scopes.CreateAsyncScope();
        var sender = delivery.ServiceProvider.GetRequiredService<ReviewApprovalPublisher>();
        return await sender.DrainAsync(request, requiredPromotion, ct);
    }

    private async Task<ReviewApprovalDelivery> DrainAsync(ReviewApprovalIntent request, bool requiredPromotion, CancellationToken ct)
    {
        while (await store.LatestAsync(request.RepositoryKey, request.Sha, ct) is { } latest)
        {
            if (latest.Delivery != Superseded && latest.NextAttemptAt <= Now)
            {
                // A failed correction also becomes PendingPublish. Only a live run may repeat a promotion POST.
                var promotion = latest is { Required: true, ExecutionId: null }
                    || requiredPromotion && latest.Sequence == request.Sequence;
                var dryPromotion = promotion
                    && (latest.Attempts == 0 || (await runStore.GetRunTrackedAsync(latest.RunId, ct)).DryRun);
                await DeliverAsync(latest, dryPromotion, ct);
                continue;
            }
            if (latest.Sequence != request.Sequence)
                return Superseded;
            if (requiredPromotion && (latest.Delivery == PendingPublish || latest.Outcome == nameof(CodeHostFailureKind.Unavailable)))
                throw new CodeHostException(CodeHostFailureKind.Unavailable, "Required approval unavailable. Retry promotion to finish.");
            return latest.Delivery;
        }
        return Superseded;
    }

    private async Task DeliverAsync(ReviewApprovalIntent intent, bool dryPromotion, CancellationToken ct)
    {
        var now = Now;
        var uncertain = await store.UncertainUntilAsync(intent.RepositoryKey, intent.Sha, now, ct);
        var sending = false;
        var until = now;
        try
        {
            var binding = router.Resolve(ReviewHost.GitHub, intent.Repo, intent.PrNumber, null, null);
            if (binding.Target.HostId != intent.HostId)
                throw new CodeHostException(CodeHostFailureKind.Rejected, "Approval host binding changed");
            var identity = intent.RepositoryKey.StartsWith("unbound:", StringComparison.Ordinal)
                ? null : CodeHostRepositoryIdentity.Parse(intent.RepositoryKey);
            var target = binding.Target with { Repository = identity };
            var status = new CodeHostCommitStatus(ReviewWalk.ApprovalStatusContext, Enum.Parse<CodeHostStatusState>(intent.State),
                intent.Description, intent.TargetUrl);
            var timeout = TimeSpan.FromSeconds(Math.Max(1, hosts.Value.Hosts[target.HostId].TimeoutSeconds));
            using var deadline = new CancellationTokenSource(timeout, time);
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
            if (intent.Attempts != 0)
            {
                var description = intent.AuditKey is { } key ? $"antiphon-write:{key:N} {intent.Description}" : intent.Description;
                var current = await binding.Host.CurrentStatusAsync(target, intent.Sha, status.Context, budget.Token);
                if (current == status with { Description = CodeHostCommitStatus.RenderDescription(description) })
                {
                    await store.CompleteAsync(intent, Published, "confirmed", uncertain, null, ct);
                    return;
                }
                // An interrupted promotion may confirm the first attempt, never repeat the POST on a dry run.
                if (dryPromotion)
                    throw new CodeHostException(CodeHostFailureKind.Unavailable, "Required promotion was not confirmed.");
            }
            if (await binding.Host.StatusWritesRefusedAsync(target, budget.Token) is not null)
                throw new CodeHostException(CodeHostFailureKind.Rejected, "Status writes refused");
            Guid? auditKey = audit.Value.Enabled ? Guid.NewGuid() : null;
            until = now + timeout;
            if (!await store.BeginAttemptAsync(intent, now, until, auditKey, ct))
                return;
            sending = true;
            var writer = router.AuditWrites(binding with { Target = target }, intent.RunId, intent.Sha, statusKey: auditKey);
            await writer.Host.SetCommitStatusAsync(target, intent.Sha, status, budget.Token);
            // A different, abandoned request can still land after this acknowledgement.
            await store.CompleteAsync(intent, Published, "accepted", uncertain, null, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            var failure = ex as CodeHostException;
            var refused = failure?.Kind is CodeHostFailureKind.Rejected or CodeHostFailureKind.NotFound or CodeHostFailureKind.InvalidRequest;
            if (sending && !refused && (uncertain is null || until > uncertain))
                uncertain = until;
            var revoke = dryPromotion || intent.Required && refused;
            DateTime? due = revoke ? null : Now.AddSeconds(Math.Min(900, 30 << Math.Min(5, intent.Attempts)));
            var reason = failure?.Kind.ToString() ?? (ex is OperationCanceledException ? "timeout" : "unavailable");
            await store.CompleteAsync(intent, revoke ? Superseded : PendingPublish, reason, due, uncertain, ct);
            logger.LogWarning("Review approval run {RunId} sequence {Sequence} next {Due} reason {Reason}",
                intent.RunId, intent.Sequence, due, reason);
        }
    }
}
