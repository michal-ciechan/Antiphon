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
public sealed class ReviewApprovalPublisher(IReviewApprovalStore store, CodeHostRouter router, IServiceScopeFactory scopes,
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
        var target = router.Resolve(run.Subject).Target;
        var head = run.Subject.HeadSha;
        var latest = await Store.LatestAsync(Key(target), head.ToLowerInvariant(), ct);
        var current = latest?.RunId == run.Id && latest.Iteration == iteration && latest.Delivery != Superseded;
        // Only this watch's Failure authorizes restoration. A comment (including a waiver) never does.
        if (change.State == CodeHostStatusState.Success && (!current || latest!.State != nameof(CodeHostStatusState.Failure)))
        {
            // A worker may have confirmed restoration without a live watch callback.
            if (current && latest!.Description == ReviewChecksWatch.Restored && latest.Delivery == Published
                && ReviewChecksWait.Snapshot(run.ChecksJson, head) is { Announced: not null } checks)
                run.ChecksJson = ReviewWalk.ToJson(checks with { Announced = null });
            return null;
        }
        if (change.State == CodeHostStatusState.Failure && change.Comment is null
            && (!current || latest!.Description != ReviewChecksWatch.Restored))
            return null;
        // The persisted failed observation and missing announcement survive interruption. A fresh watch
        // can finish the comment against the confirmed sequence, without posting the status a second time.
        if (current && latest!.State == change.State.ToString() && latest.Description == change.Description && latest.Delivery == Published)
            return latest;
        return Stage(run, iteration, head, change.State, change.Description, link: false);
    }

    internal Task WatchCommittedAsync(ReviewRun run, ReviewChecksWatch.Change change, ReviewApprovalIntent? intent, CancellationToken ct)
    {
        var observed = run.ChecksJson;
        if (change.State == CodeHostStatusState.Failure && change.Comment is null)
            return AfterCommitAsync(intent, ct);
        return AfterCommitAsync(intent, ct, async () =>
        {
            await using var scope = scopes.CreateAsyncScope();
            var services = scope.ServiceProvider;
            var work = services.GetRequiredService<IUnitOfWork>();
            var runs = services.GetRequiredService<IReviewServiceStore>();
            var hosts = services.GetRequiredService<CodeHostRouter>();
            var binding = hosts.AuditWrites(hosts.Resolve(run.Subject), run.Id, intent!.Sha);
            if (change.Comment is not null && binding.Host.Capabilities.CanPostConversation)
            {
                try { await binding.Host.PostConversationCommentAsync(binding.Target, change.Comment, ct); }
                catch (CodeHostException) { return; }
            }
            await using var transaction = await work.BeginAsync(ct);
            await runs.LockRunWriteAsync(run.Id, ct);
            var current = await runs.GetRunTrackedAsync(run.Id, ct);
            if (current.ChecksJson != observed || ReviewChecksWait.Snapshot(observed, intent.Sha) is not { } checks)
                return;
            current.ChecksJson = ReviewWalk.ToJson(checks with { Announced = change.Announcement });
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

    internal Task AfterCommitAsync(ReviewApprovalIntent? intent, CancellationToken ct, Func<Task>? confirmed = null)
    {
        if (intent is null)
            return Task.CompletedTask;
        if (Active.Value is not { } batch)
            return SendAsync();
        batch.Pending.Add(SendAsync);
        return Task.CompletedTask;

        async Task SendAsync()
        {
            if (await DriveAsync(intent, ct) == Published && confirmed is not null)
                await confirmed();
        }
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
        DriveAsync(request, waitForSender: false, ct);

    internal async Task<ReviewApprovalDelivery> DriveAsync(ReviewApprovalIntent request, bool waitForSender, CancellationToken ct)
    {
        await using var owner = scopes.CreateAsyncScope();
        var services = owner.ServiceProvider;
        await using var lease = await services.GetRequiredService<IUnitOfWork>().BeginAsync(ct);
        var locks = services.GetRequiredService<IAdvisoryLocks>();
        var key = SenderKey(request.RepositoryKey, request.Sha);
        // A required promotion needs the current sender's verdict before it can make the run live.
        if (waitForSender)
            await locks.AcquireAsync(key, ct);
        else if (!await locks.TryAcquireAsync(key, ct))
            return PendingPublish;

        // Separate connection for autocommitted attempt and completion. No business or delivery row lock spans I/O.
        await using var delivery = scopes.CreateAsyncScope();
        var sender = delivery.ServiceProvider.GetRequiredService<ReviewApprovalPublisher>();
        return await sender.DrainAsync(request, ct);
    }

    private async Task<ReviewApprovalDelivery> DrainAsync(ReviewApprovalIntent request, CancellationToken ct)
    {
        while (await store.LatestAsync(request.RepositoryKey, request.Sha, ct) is { } latest)
        {
            if (latest.Delivery != Superseded && latest.NextAttemptAt <= Now)
            {
                await DeliverAsync(latest, ct);
                continue;
            }
            return latest.Sequence == request.Sequence ? latest.Delivery : Superseded;
        }
        return Superseded;
    }

    private async Task DeliverAsync(ReviewApprovalIntent intent, CancellationToken ct)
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
            var revoke = intent.Required && refused;
            DateTime? due = revoke ? null : Now.AddSeconds(Math.Min(900, 30 << Math.Min(5, intent.Attempts)));
            var reason = failure?.Kind.ToString() ?? (ex is OperationCanceledException ? "timeout" : "unavailable");
            await store.CompleteAsync(intent, revoke ? Superseded : PendingPublish, reason, due, uncertain, ct);
            logger.LogWarning("Review approval run {RunId} sequence {Sequence} next {Due} reason {Reason}",
                intent.RunId, intent.Sequence, due, reason);
        }
    }
}
