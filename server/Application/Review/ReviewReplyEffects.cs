using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #254: what a classified reply does to its finding, the same on an inline thread (<see cref="ReviewThreadSync"/>) and in a PR
/// comment (<see cref="ReviewConversationReplies"/>):
/// <list type="bullet">
/// <item>fixed: an open finding is WillFix until a round verifies it (GitHub #64). GitHub #382: so is one whose fix nothing backs yet
/// (a plain reply, <see cref="ReviewReplyIntent.FixClaimed"/>) or is only promised (a WillFix event); a request changes nothing;</item>
/// <item>partly fixed (GitHub #384): the finding keeps its open status and is marked with what the reply says is left;</item>
/// <item>false positive or by design: Disputed, then the PR author's own accepted-risk reply goes through
/// <c>Disputes:AuthorAcceptsRisk</c> (GitHub #228);</item>
/// <item>deferred: a trusted person (the PR author, or an OWNER, MEMBER or COLLABORATOR) defers a non-blocker, with
/// <see cref="ReviewReasonCategory.FixLater"/> and the reply (its ticket link) on the event, the rules of <c>/antiphon accept</c>; a
/// blocker, or someone else's reply, is a plain reply;</item>
/// <item>accepted: <c>Disputes:AcceptedReply</c>. <c>quiet</c> (the default) leaves the finding open; <c>accept</c> settles a trusted
/// person's non-blocker like a resolved thread (Accepted).</item>
/// </list>
/// A trusted accepted or deferred reply that leaves the finding open (a blocker, or <c>quiet</c>) marks it <see cref="AcknowledgedFlag"/>:
/// the fix check then notes "still present" on the finding instead of replying it to someone who already agreed. A later trusted reply
/// that says anything else clears the mark.
/// </summary>
public static class ReviewReplyEffects
{
    /// <summary>The finding flag of a trusted accepted or deferred reply the finding is still open after.</summary>
    public const string AcknowledgedFlag = "acknowledged";

    /// <summary>The event action a reply records: its classification's, except a deferral that only a trusted person's non-blocker gets.</summary>
    public static ReviewFindingAction ActionFor(ReviewFinding finding, ReviewReplyClassification classification, bool trusted) =>
        classification.Outcome == ReviewReplyIntent.Deferred && (!trusted || finding.Severity == ReviewSeverity.Blocker)
            ? ReviewFindingAction.Reply
            : classification.Action;

    /// <summary>The reason a reply event records: <see cref="ReviewReasonCategory.FixLater"/> for a deferral.</summary>
    public static ReviewReasonCategory? ReasonFor(ReviewFindingAction action) =>
        action == ReviewFindingAction.Defer ? ReviewReasonCategory.FixLater : null;

    /// <summary>
    /// Applies the status effect of <paramref name="evt"/>, a reply just recorded on <paramref name="finding"/> (see the class summary).
    /// <paramref name="disputes"/> is the repo's <c>Review:Policy:Disputes</c>; null applies no author policy and reads accepted as quiet.
    /// </summary>
    public static void Apply(ReviewRun run, ReviewFinding finding, ReviewFindingEvent evt, bool trusted, ReviewDisputeSettings? disputes, DateTime now,
        Action<ReviewFindingEvent> addEvent)
    {
        if (ApplyStatus(finding, evt, trusted, disputes, now, addEvent))
            ReviewDisputes.ApplyAuthorPolicy(run, finding, evt, disputes, now, addEvent);
    }

    // Returns true only when this reply opened a dispute. Each source supplies its own author proof.
    internal static bool ApplyStatus(ReviewFinding finding, ReviewFindingEvent evt, bool trusted,
        ReviewDisputeSettings? disputes, DateTime now, Action<ReviewFindingEvent> addEvent)
    {
        var openedDispute = false;
        switch (evt.Action)
        {
            case ReviewFindingAction.Fixed or ReviewFindingAction.WillFix when finding.Status == ReviewFindingStatus.Open:
            case ReviewFindingAction.Reply when evt.Intent == ReviewReplyIntent.FixClaimed && finding.Status == ReviewFindingStatus.Open:
                (finding.Status, finding.UpdatedAt) = (ReviewFindingStatus.WillFix, now);
                break;
            case ReviewFindingAction.Reply when evt.Intent == ReviewReplyIntent.PartlyFixed && ReviewRoundsPolicy.OpenStatuses.Contains(finding.Status):
                (finding.PartlyFixed, finding.Remaining, finding.UpdatedAt) = (true, ReviewReplyIntents.RemainingOf(evt.Text) ?? finding.Remaining, now);
                break;
            case ReviewFindingAction.Dispute when finding.Status is ReviewFindingStatus.Open or ReviewFindingStatus.WillFix:
                (finding.Status, finding.UpdatedAt) = (ReviewFindingStatus.Disputed, now);
                openedDispute = true;
                break;
            case ReviewFindingAction.Defer when ReviewRoundsPolicy.OpenStatuses.Contains(finding.Status):
                (finding.Status, finding.UpdatedAt) = (ReviewFindingStatus.Deferred, now);
                break;
            case ReviewFindingAction.Reply when evt.Intent == ReviewReplyIntent.Accepted && trusted && finding.Severity != ReviewSeverity.Blocker
                && finding.Status is ReviewFindingStatus.Open or ReviewFindingStatus.WillFix
                && (disputes?.AcceptedMode() ?? ReviewDisputeSettings.Quiet) == ReviewDisputeSettings.Accept:
                (finding.Status, finding.UpdatedAt) = (ReviewFindingStatus.Accepted, now);
                ReviewFixVerifier.AddBotEvent(finding, ReviewFindingAction.Reply,
                    $"Accepted: {evt.ActorLogin} agrees this finding is right, and this repository's policy "
                    + "(`Review:Policy:Disputes:AcceptedReply: accept`) settles that like a resolved thread.",
                    reply: false, now, (_, e) => addEvent(e));
                break;
        }

        if (!trusted || evt.Intent is null)
            return openedDispute;
        var acknowledged = evt.Intent is ReviewReplyIntent.Accepted or ReviewReplyIntent.Deferred
            && ReviewRoundsPolicy.OpenStatuses.Contains(finding.Status);
        if (acknowledged != finding.Flags.Contains(AcknowledgedFlag, StringComparer.OrdinalIgnoreCase))
            finding.Flags = acknowledged
                ? [.. finding.Flags, AcknowledgedFlag]
                : finding.Flags.Where(f => !string.Equals(f, AcknowledgedFlag, StringComparison.OrdinalIgnoreCase)).ToList();
        return openedDispute;
    }

    /// <summary>
    /// The trusted reply the fix check stays quiet for: the latest accepted or deferred reply on a finding marked
    /// <see cref="AcknowledgedFlag"/>; null when it is not marked.
    /// </summary>
    public static ReviewFindingEvent? Acknowledgement(ReviewFinding finding) =>
        finding.Flags.Contains(AcknowledgedFlag, StringComparer.OrdinalIgnoreCase)
            ? finding.Events.Where(e => e.Intent is ReviewReplyIntent.Accepted or ReviewReplyIntent.Deferred && e.ActorLogin != ReviewWalk.BotLogin)
                .MaxBy(e => e.CreatedAt)
            : null;
}
