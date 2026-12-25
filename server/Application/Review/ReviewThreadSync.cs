using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review;

/// <summary>What a thread sync changed (GitHub #64).</summary>
public sealed record ReviewThreadSyncResult(int Threads, int Imported, int Replies, int Resolved)
{
    internal DateTime? LatestChangeAt { get; init; }
    internal bool HasUntimedChange { get; init; }

    /// <summary>GitHub #262: other reviewers' threads on a defect an open Antiphon finding already holds, linked to it instead of imported.</summary>
    public int Linked { get; init; }

    public string Describe() => $"{Threads} PR threads read: {Imported} imported from other reviewers, {Replies} replies recorded, {Resolved} marked resolved"
        + (Linked > 0 ? $", {Linked} linked to Antiphon's finding on the same defect" : "");
}

/// <summary>
/// GitHub #64: brings a PR's review threads into the run. A thread Antiphon opened (its first comment is a finding's
/// comment) gets every later comment by someone else recorded as a <c>Reply</c> event on the finding, and a thread resolved or
/// outdated on the code host moves an open finding to <c>Accepted</c> or <c>Outdated</c>. Resolution dismisses an own
/// non-blocker proven outside the PR. An open blocker stays open and the
/// resolution is recorded (CARD-2221). A thread someone else opened is
/// imported once as an external finding (flag <c>external</c>, check <c>external:&lt;login&gt;</c>, confidence 0 so it never
/// blocks a round), keyed by the host comment id, and its state follows the thread. Idempotent: a reply is keyed by its
/// comment id in the event text.
/// </summary>
public static class ReviewThreadSync
{
    public const string ExternalFlag = "external";
    public const string ExternalCheckPrefix = "external:";

    /// <param name="postingLogin">
    /// The login Antiphon posts as on this code host (CARD-2219): a thread it opened that no finding maps yet is its own, never
    /// another reviewer's. Null: the default app bot, <see cref="ReviewWalk.BotLogin"/>.
    /// </param>
    /// <param name="trustAuthor">
    /// GitHub #146: <c>Review:Policy:FixVerify:TrustAuthorFixed</c>. Off: a person's unconfirmed <c>Fixed</c> on a thread the code host
    /// reports outdated is confirmed with a bot <c>Fixed</c> event, which finding sync posts and resolves the thread with. On:
    /// finding sync has already resolved it.
    /// </param>
    /// <param name="classified">
    /// GitHub #190: the replies <see cref="ReviewReplyIntents.ClassifyAsync"/> classified, by comment id. A reply not in it takes the
    /// regexes' reading (<see cref="ReviewReplyIntents.FastPath"/>, else the fallback).
    /// </param>
    /// <param name="addSignal">GitHub #190: receives the learn signal of each classified reply.</param>
    /// <param name="disputes">
    /// GitHub #228: <c>Review:Policy:Disputes</c>, for the PR author's own accepted-risk reply (<see cref="ReviewDisputes.ApplyAuthorPolicy"/>);
    /// null applies no author policy.
    /// </param>
    /// <param name="dedupe">
    /// GitHub #262: the repo's policy, for the cross-check near rule. Another reviewer's thread on a defect an open Antiphon finding holds
    /// (same file, close, similar title) is linked to that finding (an event naming the thread, flag <see cref="ReviewExternalTwins.AlsoRaisedFlag"/>)
    /// instead of imported as a second open finding. Null imports every such thread, as before.
    /// </param>
    /// <param name="outside">Own findings whose resolved threads are proven outside this PR. Absent evidence keeps normal resolution.</param>
    public static ReviewThreadSyncResult Apply(ReviewRun run, List<ReviewFinding> findings, IReadOnlyList<CodeHostReviewThread> threads, DateTime now,
        Action<ReviewFinding> addFinding, Action<ReviewFindingEvent> addEvent, string? postingLogin = null, bool trustAuthor = false,
        IReadOnlyDictionary<string, ReviewReplyClassification>? classified = null, Action<ReviewLearnSignal>? addSignal = null,
        ReviewDisputeSettings? disputes = null, ReviewPolicySettings? dedupe = null, IReadOnlySet<Guid>? outside = null)
    {
        int imported = 0, replies = 0, resolved = 0, linked = 0;
        DateTime? latestChange = null;
        var untimed = false;

        void MarkChange(DateTime at)
        {
            if (at == DateTime.MinValue)
                untimed = true;
            else if (latestChange is null || at > latestChange)
                latestChange = at;
        }
        var byComment = ByComment(findings);
        var next = findings.Count == 0 ? 1 : findings.Select(f => int.TryParse(f.Key.AsSpan(1), out var n) ? n : 0).Max() + 1;
        foreach (var thread in threads.Where(t => t.Comments.Count > 0))
        {
            var first = thread.Comments[0];
            if (byComment.TryGetValue(first.CommentId, out var finding))
            {
                var external = IsExternal(finding);
                var dismissOnResolution = thread.IsResolved && !external && outside?.Contains(finding.Id) == true;
                foreach (var comment in NewReplies(finding, thread, external))
                {
                    var marker = Marker(comment.CommentId);
                    // GitHub #64: what the reply says on Antiphon's own thread. A claim never closes a finding: "fixed" is
                    // WillFix (still open until a round verifies it), "by design" is Disputed. GitHub #190: the reading is the
                    // decision model's classification when there is one, else the regexes'.
                    var classification = external ? null
                        : classified?.GetValueOrDefault(comment.CommentId)
                          ?? ReviewReplyIntents.FastPath(comment.Body, finding.Key) ?? ReviewReplyIntents.FromRegex(comment.Body, ReviewReplyIntents.FallbackClassifier);
                    // GitHub #254: a deferral, and the accepted-reply policy, need a trusted person: the PR author, or an OWNER, MEMBER or
                    // COLLABORATOR, the rules of /antiphon accept and of a PR comment answer.
                    var trusted = ReviewDisputes.IsAuthor(run, comment.AuthorLogin)
                        || comment.AuthorAssociation is { } association && ReviewPoller.TrustedAssociations.Contains(association);
                    var action = classification is null ? ReviewFindingAction.Reply : ReviewReplyEffects.ActionFor(finding, classification, trusted);
                    var evt = new ReviewFindingEvent
                    {
                        Id = Guid.NewGuid(),
                        FindingId = finding.Id,
                        Action = action,
                        ReasonCategory = ReviewReplyEffects.ReasonFor(action),
                        ImportedCommentId = comment.CommentId,
                        ActorLogin = comment.AuthorLogin,
                        Text = $"{comment.Body.Trim()}\n\n{marker}",
                        SyncState = ReviewSyncState.NotApplicable,
                        CreatedAt = comment.CreatedAt == DateTime.MinValue ? now : comment.CreatedAt,
                    };
                    if (classification is not null)
                        ReviewReplyIntents.Stamp(evt, classification);
                    addEvent(evt);
                    if (classification is not null)
                    {
                        addSignal?.Invoke(ReviewReplyIntents.Signal(run, finding, evt, comment, classification, now));
                        // Keep the reply and its reading, but let the observed resolution alone settle the finding.
                        if (!dismissOnResolution)
                            ReviewReplyEffects.Apply(run, finding, evt, trusted, disputes, now, addEvent);
                    }
                    replies++;
                    MarkChange(comment.CreatedAt);
                }

                if (FollowState(finding, thread, external, now, addEvent, HostName(run), dismissOnResolution))
                {
                    resolved++;
                    untimed = true;
                }
                // GitHub #146: the person said fixed and the code host says the code under the thread changed: confirmed.
                // CARD-2184 (GitHub #93): not when the outdated line is the proxy host: that line is not the finding's subject.
                if (!trustAuthor && !external && thread.IsOutdated && !thread.IsResolved && ReviewRoundsPolicy.IsClaimedFixed(finding)
                    && !ReviewProxyAnchor.OutdatedLineIsProxyHost(finding.HostAnchorJson, thread.Path, thread.Line))
                {
                    finding.UpdatedAt = now;
                    ReviewFixVerifier.AddBotEvent(finding, ReviewFindingAction.Fixed,
                        $"The thread is outdated: the code it was on has changed since, and {ReviewRoundsPolicy.ClaimedBy(finding)} marked this fixed.",
                        reply: true, now, (_, e) => addEvent(e));
                    resolved++;
                    untimed = true;
                }

                continue;
            }

            if (IsPostingIdentity(first.AuthorLogin, postingLogin))
                continue;
            var title = FirstLine(first.Body);
            // GitHub #262: a thread linked to Antiphon's finding by an earlier sync stays linked, never imported later.
            if (findings.Any(f => f.Events.Any(e => e.ImportedCommentId == first.CommentId)))
                continue;
            if (dedupe is not null && thread.Path is { Length: > 0 } threadPath && thread.Line is { } threadLine
                && ReviewCrossCheckDedupe.OpenTwin(ReviewExternalTwins.AsCandidate(
                        new ReviewExternalThread(thread.ThreadId, first.CommentId, first.AuthorLogin, threadPath, threadLine, title, first.Body.Trim(), first.Url), 0),
                    findings.Where(f => !IsExternal(f) && ReviewRoundsPolicy.OpenStatuses.Contains(f.Status)), dedupe.CrossCheckDedupeLines,
                    dedupe.CrossCheckDedupeTitleOverlap, dedupe.CrossCheckDedupeWideLines, dedupe.CrossCheckDedupeWideTitleOverlap) is { } own)
            {
                addEvent(new ReviewFindingEvent
                {
                    Id = Guid.NewGuid(),
                    FindingId = own.Id,
                    Action = ReviewFindingAction.Reply,
                    ImportedCommentId = first.CommentId,
                    ActorLogin = first.AuthorLogin,
                    Text = $"Also raised by {first.AuthorLogin} in a thread of their own{(first.Url is null ? "" : $" ({first.Url})")}: {title}\n\n{Marker(first.CommentId)}",
                    SyncState = ReviewSyncState.NotApplicable,
                    CreatedAt = first.CreatedAt == DateTime.MinValue ? now : first.CreatedAt,
                });
                if (!own.Flags.Contains(ReviewExternalTwins.AlsoRaisedFlag, StringComparer.Ordinal))
                    own.Flags = [.. own.Flags, ReviewExternalTwins.AlsoRaisedFlag];
                own.UpdatedAt = now;
                linked++;
                MarkChange(first.CreatedAt);
                continue;
            }

            var importedFinding = new ReviewFinding
            {
                Id = Guid.NewGuid(),
                RunId = run.Id,
                Key = $"F{next++}",
                CheckId = ExternalCheckPrefix + first.AuthorLogin,
                Severity = ReviewSeverity.Minor,
                Flags = [ExternalFlag],
                Confidence = 0,
                FilePath = thread.Path ?? "",
                LineStart = thread.Line,
                Anchor = $"(code host thread {thread.ThreadId})",
                Title = title.Length <= 1000 ? title : title[..1000],
                Body = $"Raised by {first.AuthorLogin} on the PR.\n\n{first.Body.Trim()}",
                Status = ReviewFindingStatus.Open,
                RoundRaised = run.Round,
                Posted = true,
                PostingMode = "external_thread",
                ExternalCommentId = first.CommentId,
                ExternalThreadId = thread.ThreadId,
                ExternalThreadUrl = first.Url,
                SyncState = ReviewSyncState.NotApplicable,
                CreatedAt = first.CreatedAt == DateTime.MinValue ? now : first.CreatedAt,
                UpdatedAt = now,
            };
            // The state it is imported in is not a change: no event.
            FollowState(importedFinding, thread, external: true, now, addEvent, host: null);
            addFinding(importedFinding);
            byComment[first.CommentId] = importedFinding;
            imported++;
            MarkChange(first.CreatedAt);
        }

        return new ReviewThreadSyncResult(threads.Count, imported, replies, resolved)
        {
            LatestChangeAt = latestChange, HasUntimedChange = untimed, Linked = linked,
        };
    }

    /// <summary>
    /// GitHub #190: the replies <see cref="Apply"/> would record on Antiphon's own findings (not on other reviewers' threads), so they
    /// can be classified before it runs. Collect eligible resolutions in the same pass for the scope check.
    /// </summary>
    public static IReadOnlyList<ReviewPendingReply> PendingReplies(List<ReviewFinding> findings, IReadOnlyList<CodeHostReviewThread> threads,
        List<ReviewFinding>? resolved = null)
    {
        var byComment = ByComment(findings);
        var pending = new List<ReviewPendingReply>();
        foreach (var thread in threads.Where(t => t.Comments.Count > 0))
        {
            if (!byComment.TryGetValue(thread.Comments[0].CommentId, out var finding) || IsExternal(finding))
                continue;
            pending.AddRange(NewReplies(finding, thread, external: false).Select(c => new ReviewPendingReply(finding, c) { Thread = thread.Comments }));
            if (thread.IsResolved && finding.Severity != ReviewSeverity.Blocker && ReviewRoundsPolicy.OpenStatuses.Contains(finding.Status))
                resolved?.Add(finding);
        }

        return pending;
    }

    // CARD-2219: a duplicate comment id (two findings mapped to one thread) must not make every later sync throw.
    private static Dictionary<string, ReviewFinding> ByComment(List<ReviewFinding> findings) =>
        findings.Where(f => f.ExternalCommentId is not null).GroupBy(f => f.ExternalCommentId!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.OrderBy(f => f.CreatedAt).First(), StringComparer.Ordinal);

    /// <summary>Whether the finding is another reviewer's thread imported by the sync (flagged <see cref="ExternalFlag"/>).</summary>
    internal static bool IsExternal(ReviewFinding finding) => finding.Flags.Contains(ExternalFlag, StringComparer.OrdinalIgnoreCase);

    // Later comments by someone other than the thread's opener (every comment on another reviewer's thread), not yet recorded.
    private static IEnumerable<CodeHostThreadComment> NewReplies(ReviewFinding finding, CodeHostReviewThread thread, bool external)
    {
        var first = thread.Comments[0];
        return thread.Comments.Skip(1)
            .Where(c => external || !string.Equals(c.AuthorLogin, first.AuthorLogin, StringComparison.OrdinalIgnoreCase))
            .Where(c => !finding.Events.Any(e => e.Text?.EndsWith(Marker(c.CommentId), StringComparison.Ordinal) == true));
    }

    /// <summary>How many of the run's findings came from other reviewers (the "found by others" count).</summary>
    public static int FoundByOthers(IEnumerable<ReviewFinding> findings) =>
        findings.Count(f => f.Flags.Contains(ExternalFlag, StringComparer.OrdinalIgnoreCase)
            || f.Flags.Contains(ReviewExternalTwins.AlsoRaisedFlag, StringComparer.OrdinalIgnoreCase));

    public static string Marker(string commentId) => $"(code host comment {commentId})";

    private const string MarkerPrefix = "(code host comment ";

    /// <summary>GitHub #204: the code-host comment id in an imported reply's <see cref="Marker"/> (the event text's end); null for any other event.</summary>
    public static string? CommentIdOf(string? text)
    {
        var at = text?.LastIndexOf(MarkerPrefix, StringComparison.Ordinal) ?? -1;
        return at < 0 || !text!.EndsWith(')') || text.Length - 1 <= at + MarkerPrefix.Length ? null : text[(at + MarkerPrefix.Length)..^1];
    }

    /// <summary>GitHub #204: an imported reply's body: its event text without the trailing <see cref="Marker"/>.</summary>
    public static string ReplyBody(string text, string commentId)
    {
        var marker = Marker(commentId);
        return (text.EndsWith(marker, StringComparison.Ordinal) ? text[..^marker.Length] : text).Trim();
    }

    /// <summary>
    /// CARD-2219: whether <paramref name="login"/> is Antiphon's posting identity (<paramref name="postingLogin"/>, else
    /// <see cref="ReviewWalk.BotLogin"/>). GitHub's GraphQL names an app's bot by its slug and REST by <c>&lt;slug&gt;[bot]</c>,
    /// so both forms match.
    /// </summary>
    public static bool IsPostingIdentity(string login, string? postingLogin) =>
        string.Equals(Bare(login), Bare(string.IsNullOrWhiteSpace(postingLogin) ? ReviewWalk.BotLogin : postingLogin), StringComparison.OrdinalIgnoreCase);

    /// <summary>A login without a trailing <c>[bot]</c>, trimmed (CARD-2154 D-4 compares approval logins the same way).</summary>
    internal static string Bare(string login)
    {
        var trimmed = login.Trim();
        return trimmed.EndsWith("[bot]", StringComparison.OrdinalIgnoreCase) ? trimmed[..^"[bot]".Length] : trimmed;
    }

    /// <summary>
    /// GitHub #64: a reply's intent from its wording (GitHub #190: the fast path and the fallback of the decision model). "Fixed in abc1234", "done", "addressed": Fixed. "By design", "intended",
    /// "won't fix", "not a bug", "false positive": Dispute. Anything else: Reply. A negated "not fixed" stays a reply.
    /// </summary>
    public static ReviewFindingAction Classify(string body)
    {
        var text = body.Trim().ToLowerInvariant();
        if (System.Text.RegularExpressions.Regex.IsMatch(text, @"\b(by design|as designed|intended|intentional|won'?t fix|wontfix|not a (bug|problem|defect|issue)|false positive)\b"))
            return ReviewFindingAction.Dispute;
        if (System.Text.RegularExpressions.Regex.IsMatch(text, @"\b(not|isn'?t|wasn'?t|un)\s*(yet\s+)?(fixed|done|addressed)\b"))
            return ReviewFindingAction.Reply;
        if (System.Text.RegularExpressions.Regex.IsMatch(text, @"\b(fixed|done|addressed|resolved)\b"))
            return ReviewFindingAction.Fixed;
        return ReviewFindingAction.Reply;
    }

    /// <summary>The text every thread-state event ends with: <c>(code host thread &lt;id&gt; resolved)</c>, reopened or outdated.</summary>
    public static string StateMarker(string threadId, string state) => $"(code host thread {threadId} {state})";

    /// <summary>GitHub #336: true for an event thread sync wrote because the thread's state moved the finding.</summary>
    public static bool IsStateEvent(ReviewFindingEvent evt) =>
        evt.ImportedCommentId is null && evt.Text is { } text && text.TrimEnd().EndsWith(")", StringComparison.Ordinal)
        && text.Contains("(code host thread ", StringComparison.Ordinal);

    private static string? HostName(ReviewRun run) => run.Subject?.Host switch
    {
        null => null,
        ReviewHost.Local => "the code host",
        { } host => host.ToString(),
    };

    /// <param name="host">The code host's name for the event text (GitHub); null writes no event (a thread imported in this state).</param>
    private static bool FollowState(ReviewFinding finding, CodeHostReviewThread thread, bool external, DateTime now, Action<ReviewFindingEvent> addEvent,
        string? host, bool dismissOnResolution = false)
    {
        var on = host ?? "the code host";
        // GitHub #363: a resolve that failed (or was skipped for access) is done once the thread is resolved, by anyone.
        if (thread.IsResolved)
            ReviewFindingSync.SettleResolvedThread(finding, thread.ResolvedBy, now);
        var resolvedThreadId = thread.IsResolved ? thread.ThreadId : null;
        if (finding.ObservedResolvedThreadId != resolvedThreadId)
        {
            // Accepted comes from host resolution. Verified and manually dismissed findings keep their disposition.
            if (resolvedThreadId is null && finding.Status == ReviewFindingStatus.Accepted)
            {
                finding.Status = ReviewFindingStatus.Open;
                StateEvent(finding, thread, null, $"The thread was reopened on {on}, so the finding is open again.", "reopened");
            }
            finding.ObservedResolvedThreadId = resolvedThreadId;
            finding.UpdatedAt = now;
        }

        var open = ReviewRoundsPolicy.OpenStatuses.Contains(finding.Status);
        if (open && thread.IsResolved && !external && finding.Severity == ReviewSeverity.Blocker)
        {
            // CARD-2221: resolving the thread never clears a blocker: that takes a fix a round verifies or a NotABlocker reason
            // (design 11.6, D-21). The resolution is recorded once and the finding stays open.
            var note = $"The thread was resolved on the code host; a blocker stays open until a round verifies the fix or it is cleared with NotABlocker. (code host thread {thread.ThreadId} resolved)";
            if (finding.Events.All(e => e.Text != note))
            {
                addEvent(new ReviewFindingEvent
                {
                    Id = Guid.NewGuid(),
                    FindingId = finding.Id,
                    Action = ReviewFindingAction.Reply,
                    ObservedResolvedThreadId = thread.ThreadId,
                    ActorLogin = ReviewWalk.BotLogin,
                    Text = note,
                    SyncState = ReviewSyncState.NotApplicable,
                    CreatedAt = now,
                });
            }

            return false;
        }

        if (open && thread.IsResolved)
        {
            // GitHub #336: the status change is an event too, saying who resolved the thread, so the finding page shows how it was
            // settled (and a disputed findings gate shows who settled it).
            var by = string.IsNullOrWhiteSpace(thread.ResolvedBy) ? "" : $" by {thread.ResolvedBy}";
            var disposition = dismissOnResolution ? $"dismissed because {ReviewDisputeScope.Location(finding)} is outside this PR's change"
                : finding.Status == ReviewFindingStatus.Disputed ? "accepted and its dispute settled" : "accepted";
            finding.Status = dismissOnResolution ? ReviewFindingStatus.Dismissed : ReviewFindingStatus.Accepted;
            finding.UpdatedAt = dismissOnResolution ? ReviewDisputes.SettlementTime(finding, now) : now;
            StateEvent(finding, thread, thread.ResolvedBy, $"The thread was resolved on {on}{by}, so the finding is {disposition}.",
                "resolved", dismissOnResolution);
            return true;
        }

        if (open && thread.IsOutdated && external)
        {
            finding.Status = ReviewFindingStatus.Outdated;
            finding.UpdatedAt = now;
            StateEvent(finding, thread, null, $"The thread is outdated on {on}: the code it was on has changed, so the finding is outdated.", "outdated");
            return true;
        }

        return false;

        void StateEvent(ReviewFinding target, CodeHostReviewThread source, string? actor, string text, string state, bool dismissed = false)
        {
            if (host is null)
                return;
            var person = !string.IsNullOrWhiteSpace(actor);
            var evt = new ReviewFindingEvent
            {
                Id = Guid.NewGuid(),
                FindingId = target.Id,
                Action = dismissed ? ReviewFindingAction.Dismiss : ReviewFindingAction.Reply,
                ReasonCategory = dismissed ? ReviewReasonCategory.OutOfScope : null,
                Scope = dismissed ? ReviewDismissScope.Instance : null,
                ObservedResolvedThreadId = source.ThreadId,
                ActorLogin = person ? actor! : ReviewWalk.BotLogin,
                ActorDisplayName = person ? null : "Antiphon",
                Text = $"{text} {StateMarker(source.ThreadId, state)}",
                SyncState = ReviewSyncState.NotApplicable,
                CreatedAt = dismissed ? target.UpdatedAt : now,
            };
            addEvent(evt);
            if (!target.Events.Contains(evt))
                target.Events.Add(evt);
        }
    }

    private static string FirstLine(string body)
    {
        var line = body.Trim().Split('\n', 2)[0].Trim();
        return line.Length == 0 ? "(empty comment)" : line;
    }
}
