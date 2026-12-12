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
/// <c>Review:PublicBaseUrl</c> the reply ends with the finding's backlink (GH-59); without one it is unchanged.
/// </summary>
public sealed class ReviewFindingSync(IReviewFindingSyncStore store, IUnitOfWork work, CodeHostRouter router, IEventBus events, TimeProvider time,
    IOptions<ReviewSettings> settings, ILogger<ReviewFindingSync> logger, IOptions<ReviewPolicySettings> policy)
{
    public const int MaxEventsPerPass = IReviewFindingSyncStore.MaxEventsPerPass;

    private static readonly ReviewFindingAction[] Resolving =
        [ReviewFindingAction.Dismiss, ReviewFindingAction.NotABlocker, ReviewFindingAction.Defer];

    /// <summary>Syncs pending responses on runs resolved through a code host. Returns the responses handled.</summary>
    public async Task<int> SyncAsync(CancellationToken ct)
    {
        var pending = await store.PendingFindingIdsAsync(ct);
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
            var trustAuthor = (ReviewPolicyLayering.LayeredPolicyOf(run.EffectivePolicy) ?? policy.Value)
                .ForRepo(subject.Repo).Policy.FixVerify.TrustAuthorFixed;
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
                handled++;
                // GitHub #228: a settlement event with no thread is one conversation comment of the event text.
                if (finding.ExternalCommentId is null && evt.Text?.Contains("(dispute settlement ", StringComparison.Ordinal) == true)
                {
                    if (binding is null || subject.PrNumber is null || !binding.Host.Capabilities.CanPostConversation)
                    {
                        evt.SyncState = ReviewSyncState.NotApplicable;
                        continue;
                    }

                    var posted = router.AuditWrites(binding, run.Id, run.HeadSha);
                    try
                    {
                        await posted.Host.PostConversationCommentAsync(posted.Target, evt.Text, ct);
                        evt.SyncState = ReviewSyncState.Synced;
                    }
                    catch (CodeHostException ex) when (ex.Kind is CodeHostFailureKind.Unavailable or CodeHostFailureKind.RateLimited)
                    {
                        logger.LogWarning("Review finding {Key}: settlement comment not synced yet ({Message}); retrying on the next pass", finding.Key, ex.Message);
                        break;
                    }
                    catch (CodeHostException ex)
                    {
                        logger.LogWarning("Review finding {Key}: settlement comment rejected by the code host ({Message})", finding.Key, ex.Message);
                        evt.SyncState = ReviewSyncState.Failed;
                    }

                    continue;
                }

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

                var audited = router.AuditWrites(binding, run.Id, run.HeadSha,
                    new(finding.Id, evt.Id, finding.ExternalThreadId, finding.ExternalCommentId, finding.ExternalThreadUrl));
                try
                {
                    await audited.Host.ReplyToThreadAsync(audited.Target, finding.ExternalCommentId, reply, ct);
                    var resolves = Resolves(evt, trustAuthor);
                    // A thread id not recorded at publish is looked up by the comment that started it (GitHub GraphQL).
                    if (resolves && binding.Host.Capabilities.CanResolveThreads && (finding.ExternalThreadId ?? finding.ExternalCommentId) is { } thread)
                    {
                        await audited.Host.ResolveThreadAsync(audited.Target, thread, ct);
                        finding.ObservedResolvedThreadId = thread;
                    }
                    evt.SyncState = ReviewSyncState.Synced;
                }
                catch (CodeHostException ex) when (ex.Kind is CodeHostFailureKind.Unavailable or CodeHostFailureKind.RateLimited)
                {
                    logger.LogWarning("Review finding {Key}: reply not synced yet ({Message}); retrying on the next pass", finding.Key, ex.Message);
                    break;
                }
                catch (CodeHostException ex)
                {
                    logger.LogWarning("Review finding {Key}: reply rejected by the code host ({Message})", finding.Key, ex.Message);
                    evt.SyncState = ReviewSyncState.Failed;
                }
            }

            finding.SyncState = finding.Events.Any(e => e.SyncState == ReviewSyncState.Pending) ? ReviewSyncState.Pending
                : finding.Events.Any(e => e.SyncState == ReviewSyncState.Failed) ? ReviewSyncState.Failed
                : finding.Events.Any(e => e.SyncState == ReviewSyncState.Synced) ? ReviewSyncState.Synced
                : ReviewSyncState.NotApplicable;
            finding.UpdatedAt = time.GetUtcNow().UtcDateTime;
        }

        await work.SaveAsync(ct);
        foreach (var runId in runIds)
            await events.PublishToAllAsync(ReviewService.RunChangedEvent, new ReviewRunChangedEvent(runId), ct);
        return handled;
    }

    /// <summary>
    /// Whether syncing <paramref name="evt"/> resolves the thread: a dismissal, a cleared blocker, a deferral, or a bot <c>Fixed</c>
    /// (a confirmed fix). A person's <c>Fixed</c> is a claim the next check confirms (GitHub #146) and resolves only with
    /// <paramref name="trustAuthor"/> (<c>Review:Policy:FixVerify:TrustAuthorFixed</c>).
    /// </summary>
    public static bool Resolves(ReviewFindingEvent evt, bool trustAuthor) =>
        Resolving.Contains(evt.Action) || (evt.Action == ReviewFindingAction.Fixed && (evt.ActorLogin == Execution.ReviewWalk.BotLogin || trustAuthor));

    /// <summary>The reply posted for a response: who did what, their text, then the finding's backlink when there is one.</summary>
    public static string ReplyText(ReviewFindingEvent evt, string? findingLink = null, bool trustAuthor = false)
    {
        // GitHub #133: a response made through a BYOA key is attributed "via BYOA" on the code host.
        var who = (evt.ActorDisplayName ?? evt.ActorLogin) + ReviewViewer.Via(evt.ViaByoaKeyId);
        var reason = evt.ReasonCategory is { } r ? $" ({r})" : "";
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
