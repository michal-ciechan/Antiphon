using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// Antiphon first, then the code host (design 6): a response stored with sync state Pending is
/// posted as a reply in the finding's thread, the thread is resolved when the response closes the
/// finding and the host can resolve threads, and the response is marked Synced. A finding with no
/// thread (a local host, a summary-only finding) marks it NotApplicable. A transient failure keeps
/// it Pending for the next pass; a rejected one is marked Failed. With a valid
/// <c>Review:PublicBaseUrl</c> the reply ends with the finding's backlink (GH-59); without one it is unchanged. CARD-2452: a bot
/// <c>Fixed</c> that resolves another reviewer's outdated thread, whose author <c>OthersReplyAudience</c> excludes, resolves the
/// thread and posts nothing.
/// </summary>
public sealed class ReviewFindingSync(IReviewFindingSyncStore store, IUnitOfWork work, CodeHostRouter router, IEventBus events, TimeProvider time,
    IOptions<ReviewSettings> settings, ILogger<ReviewFindingSync> logger, IOptions<ReviewPolicySettings> policy,
    ReviewPublications? publications = null)
{
    public const int MaxEventsPerPass = IReviewFindingSyncStore.MaxEventsPerPass;

    private static readonly ReviewFindingAction[] Resolving =
        [ReviewFindingAction.Dismiss, ReviewFindingAction.NotABlocker, ReviewFindingAction.Defer];

    /// <summary>Syncs pending responses on runs resolved through a code host. Returns the responses handled.</summary>
    public async Task<int> SyncAsync(CancellationToken ct)
    {
        if (publications is not null)
        {
            try
            {
                await publications.RecoverAsync(ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("Summary recovery interrupted ({Kind}). Continuing finding sync.", ex.GetType().Name);
            }
        }
        var pending = await store.PendingFindingIdsAsync(time.GetUtcNow().UtcDateTime, ct);
        if (pending.Count == 0)
            return 0;

        var findings = await store.TrackedFindingsAsync(pending, ct);
        var runIds = findings.Select(f => f.RunId).Distinct().ToList();
        var subjects = await store.RunsAsync(runIds, ct);
        var handled = 0;
        var publicBaseUrl = settings.Value.PublicBaseUrl;
        foreach (var finding in findings)
        {
            var findingLink = ReviewRunUrl.FindingLink(publicBaseUrl, finding.RunId, finding.Key);
            var run = subjects[finding.RunId];
            var subject = run.Subject;
            // GitHub #160: a run with a layered policy stamp reads it; any other run the instance policy.
            var effective = (ReviewPolicyLayering.LayeredPolicyOf(run.EffectivePolicy) ?? policy.Value).ForRepo(subject.Repo).Policy;
            var trustAuthor = effective.FixVerify.TrustAuthorFixed;
            CodeHostBinding? binding = null;
            try
            {
                binding = router.Resolve(subject);
            }
            catch (CodeHostException ex)
            {
                logger.LogWarning("Review finding {Key} on run {RunId}: no code host to sync to ({Message})", finding.Key, finding.RunId, ex.Message);
            }

            foreach (var evt in finding.Events.Where(e => e.SyncState == ReviewSyncState.Pending).OrderBy(e => e.CreatedAt))
            {
                // GitHub #363: an event backing off holds the later ones, so replies stay in order.
                if (evt.SyncNextAttemptAt > time.GetUtcNow().UtcDateTime)
                    break;
                handled++;
                if (binding is null || !binding.Host.Capabilities.CanReplyToThreads || finding.ExternalCommentId is null || subject.PrNumber is null)
                {
                    evt.SyncState = ReviewSyncState.NotApplicable;
                    continue;
                }

                // GitHub #135: a reply with no text is never posted.
                var reply = ReplyText(evt, findingLink, trustAuthor);
                if (ReviewPostGuard.SkipEmpty(reply, logger, finding.RunId, $"reply on finding {finding.Key}"))
                {
                    evt.SyncState = ReviewSyncState.NotApplicable;
                    continue;
                }

                // CARD-2452 (D-4): an outdated thread's resolve to an author the audience excludes resolves only, or is not applicable.
                var resolveOnly = IsOutdatedResolve(finding, evt) && !ReviewThreadVerdicts.Replies(effective, finding);
                if (resolveOnly && !binding.Host.Capabilities.CanResolveThreads)
                {
                    evt.SyncState = ReviewSyncState.NotApplicable;
                    continue;
                }

                var audited = router.AuditWrites(binding, run.Id, run.HeadSha,
                    new(finding.Id, evt.Id, finding.ExternalThreadId, finding.ExternalCommentId, finding.ExternalThreadUrl));
                var now = time.GetUtcNow().UtcDateTime;
                // GitHub #363: a reply that posted on an earlier attempt is not posted again; only the resolve is retried.
                var replied = resolveOnly || evt.SyncFailedOperation == ResolveOperation;
                try
                {
                    var resolves = Resolves(evt, trustAuthor);
                    if (!replied)
                    {
                        await ReplyOnceAsync(run, evt.Id, audited, finding.ExternalCommentId, reply, ct);
                        replied = true;
                    }
                    // A thread id not recorded at publish is looked up by the comment that started it (GitHub GraphQL).
                    string? skipped = null;
                    if (resolves && binding.Host.Capabilities.CanResolveThreads && (finding.ExternalThreadId ?? finding.ExternalCommentId) is { } thread)
                    {
                        // GitHub #356: an account the host remembers as below write access replies but never resolves.
                        skipped = await audited.Host.ThreadResolvesRefusedAsync(audited.Target, ct);
                        if (skipped is null)
                        {
                            await audited.Host.ResolveThreadAsync(audited.Target, thread, ct);
                            finding.ObservedResolvedThreadId = thread;
                        }
                    }
                    MarkSynced(evt, now, skipped);
                }
                catch (CodeHostException ex) when (ex.Kind is CodeHostFailureKind.Unavailable or CodeHostFailureKind.RateLimited)
                {
                    logger.LogWarning("Review finding {Key}: reply not synced yet ({Message}); retrying on the next pass", finding.Key, ex.Message);
                    Failed(evt, replied, ex, now, retry: true);
                    break;
                }
                catch (CodeHostException ex)
                {
                    logger.LogWarning("Reply sync failed for finding {Key} on run {RunId}, event {EventId} ({Message})",
                        finding.Key, finding.RunId, evt.Id, ex.Message);
                    // GitHub #356: a refused resolve whose permission check found read access is that account's limit, not a failure.
                    if (replied && ex.Kind == CodeHostFailureKind.Rejected && await audited.Host.ThreadResolvesRefusedAsync(audited.Target, ct) is { } refused)
                    {
                        MarkSynced(evt, now, refused);
                        continue;
                    }
                    // A refusal waits for a manual retry; another permanent failure is tried a few times with backoff first.
                    Failed(evt, replied, ex, now, retry: ex.Kind != CodeHostFailureKind.Rejected && evt.SyncAttempts + 1 < MaxAttempts);
                    if (evt.SyncState == ReviewSyncState.Pending)
                        break;
                }
            }

            finding.SyncState = StateOf(finding);
            finding.UpdatedAt = time.GetUtcNow().UtcDateTime;
        }

        await work.SaveAsync(ct);
        foreach (var runId in runIds)
            await events.PublishToAllAsync(ReviewService.RunChangedEvent, new ReviewRunChangedEvent(runId), ct);
        return handled;
    }

    public const string ReplyOperation = "reply";
    public const string ResolveOperation = "resolve";
    public const string NoAccessKind = "NoAccess";

    /// <summary>GitHub #363: a permanent failure other than a refusal is tried this many times in all before it is Failed.</summary>
    public const int MaxAttempts = 3;

    /// <summary>
    /// GitHub #363: the wait before the next attempt after <paramref name="attempts"/> failed ones: none after the first (a blip is
    /// retried on the next pass), then 1, 2, 4 ... minutes, at most an hour.
    /// </summary>
    public static TimeSpan Backoff(int attempts) =>
        attempts <= 1 ? TimeSpan.Zero : TimeSpan.FromMinutes(Math.Min(60, Math.Pow(2, attempts - 2)));

    /// <summary>A finding's sync state from its events: any Pending, else any Failed, else any Synced, else not applicable.</summary>
    public static ReviewSyncState StateOf(ReviewFinding finding) =>
        finding.Events.Any(e => e.SyncState == ReviewSyncState.Pending) ? ReviewSyncState.Pending
        : finding.Events.Any(e => e.SyncState == ReviewSyncState.Failed) ? ReviewSyncState.Failed
        : finding.Events.Any(e => e.SyncState == ReviewSyncState.Synced) ? ReviewSyncState.Synced
        : ReviewSyncState.NotApplicable;

    private static void MarkSynced(ReviewFindingEvent evt, DateTime now, string? skippedResolve)
    {
        evt.SyncState = ReviewSyncState.Synced;
        evt.SyncAttemptedAt = now;
        evt.SyncNextAttemptAt = null;
        evt.SyncFailedOperation = skippedResolve is null ? null : ResolveOperation;
        evt.SyncErrorKind = skippedResolve is null ? null : NoAccessKind;
        evt.SyncError = skippedResolve is null ? null : Cap(skippedResolve);
    }

    private static void Failed(ReviewFindingEvent evt, bool replied, CodeHostException ex, DateTime now, bool retry)
    {
        evt.SyncAttempts++;
        evt.SyncAttemptedAt = now;
        evt.SyncFailedOperation = replied ? ResolveOperation : ReplyOperation;
        evt.SyncErrorKind = ex.Kind.ToString();
        evt.SyncError = Cap(ex.Message);
        evt.SyncState = retry ? ReviewSyncState.Pending : ReviewSyncState.Failed;
        evt.SyncNextAttemptAt = retry && Backoff(evt.SyncAttempts) > TimeSpan.Zero ? now + Backoff(evt.SyncAttempts) : null;
    }

    private static string Cap(string text) => text.Length <= 1000 ? text : text[..999] + "…";

    /// <summary>
    /// GitHub #363: a person asked to retry: every Failed event of <paramref name="findings"/> is Pending again, due now, with its
    /// attempt count reset (a reply that posted is still not posted again: the failed operation and the reply receipt say so).
    /// Returns the events reset.
    /// </summary>
    public static int ResetFailed(IEnumerable<ReviewFinding> findings, DateTime now)
    {
        var reset = 0;
        foreach (var finding in findings)
        {
            foreach (var evt in finding.Events.Where(e => e.SyncState == ReviewSyncState.Failed))
            {
                evt.SyncState = ReviewSyncState.Pending;
                evt.SyncAttempts = 0;
                evt.SyncNextAttemptAt = null;
                reset++;
            }
            finding.SyncState = StateOf(finding);
            finding.UpdatedAt = now;
        }
        return reset;
    }

    /// <summary>
    /// GitHub #363: the thread is resolved on the code host (by anyone), so an event whose only failure was the resolve is done:
    /// Synced, with a note who resolved it. Returns whether any event changed.
    /// </summary>
    public static bool SettleResolvedThread(ReviewFinding finding, string? resolvedBy, DateTime now)
    {
        var settled = false;
        foreach (var evt in finding.Events.Where(e => e.SyncFailedOperation == ResolveOperation
                     && (e.SyncState is ReviewSyncState.Failed or ReviewSyncState.Pending || e.SyncErrorKind == NoAccessKind)))
        {
            evt.SyncState = ReviewSyncState.Synced;
            evt.SyncNextAttemptAt = null;
            evt.SyncFailedOperation = null;
            evt.SyncErrorKind = null;
            evt.SyncError = string.IsNullOrWhiteSpace(resolvedBy) ? "The thread was resolved on the code host." : $"The thread was resolved on the code host by {resolvedBy}.";
            settled = true;
        }
        if (settled)
        {
            finding.SyncState = StateOf(finding);
            finding.UpdatedAt = now;
        }
        return settled;
    }

    /// <summary>GitHub #363: Retry now: the failed responses of one finding (or of the run) are pending again, then one sync pass runs.</summary>
    public async Task<ReviewSyncRetryDto> RetryAsync(Guid runId, Guid? findingId, CancellationToken ct)
    {
        var failed = await store.FailedFindingsAsync(runId, findingId, ct);
        var reset = ResetFailed(failed, time.GetUtcNow().UtcDateTime);
        if (reset > 0)
            await work.SaveAsync(ct);
        return new(reset, reset > 0 ? await SyncAsync(ct) : 0);
    }

    // The attempt must survive a lost response or a rollback. Re-read it under the row lock so even
    // two workers that recorded attempts before either took the lock serialize the host check and send.
    private async Task ReplyOnceAsync(ReviewFindingSyncRun run, Guid eventId, CodeHostBinding binding, string parent, string body, CancellationToken ct)
    {
        var repository = ReviewPublications.RepositoryKey(run.Id, run.Subject);
        var key = $"thread-reply:{eventId:N}";
        if (!await store.RecordThreadReplyAttemptAsync(repository, key, run.Subject.PrNumber!.Value, time.GetUtcNow().UtcDateTime, ct))
            return;

        await using var transaction = await work.BeginAsync(ct, joinExisting: false);
        if (await store.ClaimThreadReplyAsync(repository, key, time.GetUtcNow().UtcDateTime, ct) is not { } attempts)
            return;
        await ReviewPublications.PostThreadReplyAsync(binding, parent, body, key, reconcile: attempts > 1, ct);
        await transaction.CommitAsync(ct);
    }

    /// <summary>
    /// Whether syncing <paramref name="evt"/> resolves the thread: a dismissal, a cleared blocker, a deferral, or a bot <c>Fixed</c>
    /// (a confirmed fix). A person's <c>Fixed</c> is a claim the next check confirms (GitHub #146) and resolves only with
    /// <paramref name="trustAuthor"/> (<c>Review:Policy:FixVerify:TrustAuthorFixed</c>). GitHub #320: a person's Confirm fixed resolves it.
    /// </summary>
    public static bool Resolves(ReviewFindingEvent evt, bool trustAuthor) =>
        Resolving.Contains(evt.Action) || (evt.Action == ReviewFindingAction.Fixed
            && (evt.ActorLogin == Execution.ReviewWalk.BotLogin || trustAuthor || ReviewFixConfirmation.IsConfirmation(evt)));

    // Review 18d5bdc5 D-1: only another reviewer's outdated thread; Antiphon's own fix-check "Outdated at" confirmation still posts.
    private static bool IsOutdatedResolve(ReviewFinding finding, ReviewFindingEvent evt) =>
        evt.Action == ReviewFindingAction.Fixed && ReviewThreadVerdicts.IsOutdatedThreadSentence(finding, evt);

    /// <summary>The reply posted for a response: who did what, their text, then the finding's backlink when there is one.</summary>
    public static string ReplyText(ReviewFindingEvent evt, string? findingLink = null, bool trustAuthor = false)
    {
        // GitHub #133: a response made through a BYOA key is attributed "via BYOA" on the code host.
        var who = (evt.ActorDisplayName ?? evt.ActorLogin) + ReviewViewer.Via(evt.ViaByoaKeyId);
        var reason = evt.ReasonCategory is { } r ? $" ({r})" : "";
        if (ReviewFixConfirmation.IsConfirmation(evt))
        {
            var confirmed = $"{who} confirmed this is fixed.\n\n{evt.Text![ReviewFixConfirmation.ConfirmedPrefix.Length..]}";
            return findingLink is null ? confirmed : $"{confirmed}\n\n{findingLink}";
        }
        var head = evt.Action switch
        {
            ReviewFindingAction.WillFix => $"{who} will fix this.",
            ReviewFindingAction.Fixed => evt.ActorLogin == Execution.ReviewWalk.BotLogin ? "Fixed."
                : trustAuthor ? $"{who} marked this fixed." : $"{who} says this is fixed; the next push rechecks it.",
            ReviewFindingAction.Dismiss => $"{who} dismissed this{reason}{(evt.Scope is { } s and not ReviewDismissScope.Instance ? $", scope {s}" : "")}.",
            ReviewFindingAction.Dispute => $"{who} disputes this.",
            ReviewFindingAction.Defer => $"{who} deferred this.",
            ReviewFindingAction.NotABlocker => $"{who} cleared this blocker{reason}.",
            ReviewFindingAction.Question => $"{who} asks:",
            _ => $"{who}:",
        };
        var reply = string.IsNullOrWhiteSpace(evt.Text) ? head : $"{head}\n\n{evt.Text}";
        return findingLink is null ? reply : $"{reply}\n\n{findingLink}";
    }
}
