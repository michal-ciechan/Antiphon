using System.Text;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review;

/// <summary>GitHub #262: an open PR review thread another reviewer opened that no finding of the run holds yet.</summary>
public sealed record ReviewExternalThread(string ThreadId, string CommentId, string Author, string Path, int Line, string Title, string Body,
    string? Url);

/// <summary>
/// GitHub #262: a candidate collate dropped because another reviewer's open thread already raises the defect: the thread (its first
/// comment id, link, author and place), what Antiphon's reviewer said, and how the match was made (<see cref="How"/>).
/// </summary>
public sealed record ReviewExternalTwin(string CommentId, string? Url, string Author, string Path, int Line, string Check, string Severity,
    string Title, string Body, string? Suggestion, string How);

/// <summary>
/// GitHub #262: other reviewers' open threads are open twins from the first round on. Thread sync imports them only once a run
/// settles, so without this a first round posted a second thread at the same line for a defect a person had already raised, and
/// the import then added a second open finding. Collate reads the threads, drops a candidate that matches one (the cross-check near
/// rule, then the semantic pass) and records it in <c>findings/dropped</c>; <c>ExternalTwin: reply</c> has publish put Antiphon's
/// evidence on that thread instead of only listing it. Thread sync links a later thread on a defect an open Antiphon finding holds to
/// that finding rather than importing a second one.
/// </summary>
public static class ReviewExternalTwins
{
    /// <summary><c>ExternalTwin</c> values: drop the candidate and list it (the default), or also reply on the thread.</summary>
    public const string Drop = "drop";
    public const string Reply = "reply";

    /// <summary>The flag on an Antiphon finding another reviewer also raised in a thread of their own (counted as found by others).</summary>
    public const string AlsoRaisedFlag = "also-raised";

    /// <summary>
    /// The threads that can be twins: open (not resolved, not outdated), on a file line, opened by someone other than Antiphon's
    /// posting identity, and not already held by a finding of the run (Antiphon's own thread, or one imported earlier).
    /// </summary>
    public static IReadOnlyList<ReviewExternalThread> Open(IReadOnlyList<CodeHostReviewThread> threads, string? postingLogin,
        IEnumerable<ReviewFinding> findings)
    {
        var held = findings.Where(f => f.ExternalCommentId is not null).Select(f => f.ExternalCommentId!).ToHashSet(StringComparer.Ordinal);
        var result = new List<ReviewExternalThread>();
        foreach (var thread in threads)
        {
            if (thread.IsResolved || thread.IsOutdated || thread.Path is not { Length: > 0 } path || thread.Line is not { } line || thread.Comments.Count == 0)
                continue;
            var first = thread.Comments[0];
            if (held.Contains(first.CommentId) || ReviewThreadSync.IsPostingIdentity(first.AuthorLogin, postingLogin))
                continue;
            result.Add(new ReviewExternalThread(thread.ThreadId, first.CommentId, first.AuthorLogin, path, line, FirstLine(first.Body),
                first.Body.Trim(), first.Url));
        }

        return result;
    }

    /// <summary>
    /// CARD-2489 D-1: a candidate matched to another reviewer's thread that is kept, never dropped: a Blocker, or one in a bypass
    /// category (<paramref name="flags"/> are the candidate's and its check's). The thread is imported as a Minor that never blocks,
    /// so dropping such a candidate would turn the review status green. It is kept at its own severity, flagged
    /// <see cref="AlsoRaisedFlag"/>, and publish lists it in the summary instead of opening a second thread beside the person's.
    /// </summary>
    public static bool KeepsOverTwin(ReviewSeverity severity, IEnumerable<string> flags, ReviewPolicySettings policy) =>
        severity == ReviewSeverity.Blocker || ReviewRoundsPolicy.IsBypass(flags, policy);

    /// <summary>Whether collate kept the candidate over another reviewer's thread (<see cref="KeepsOverTwin"/>).</summary>
    public static bool IsKeptOverTwin(FindingCandidate candidate) => candidate.Flags.Contains(AlsoRaisedFlag, StringComparer.Ordinal);

    /// <summary>
    /// The thread <paramref name="candidate"/> repeats under the cross-check near rule (same file, close, similar title), or null.
    /// CARD-2489 D-1: a thread in <paramref name="used"/> (its comment id) already matched a candidate, so it matches another only
    /// within the near window, never the wide window a short title ("null?") opens to every related candidate.
    /// </summary>
    public static ReviewExternalThread? Twin(FindingCandidate candidate, IReadOnlyList<ReviewExternalThread> threads, ReviewPolicySettings dedupe,
        IReadOnlySet<string>? used = null)
    {
        if (threads.Count == 0)
            return null;
        var standIns = threads.Select(t => (Finding: StandIn(t), Thread: t)).ToList();
        var twin = ReviewCrossCheckDedupe.OpenTwin(candidate, standIns.Where(s => used?.Contains(s.Thread.CommentId) != true).Select(s => s.Finding),
                dedupe.CrossCheckDedupeLines, dedupe.CrossCheckDedupeTitleOverlap, dedupe.CrossCheckDedupeWideLines, dedupe.CrossCheckDedupeWideTitleOverlap)
            ?? ReviewCrossCheckDedupe.OpenTwin(candidate, standIns.Where(s => used?.Contains(s.Thread.CommentId) == true).Select(s => s.Finding),
                dedupe.CrossCheckDedupeLines, dedupe.CrossCheckDedupeTitleOverlap);
        return twin is null ? null : standIns.First(s => ReferenceEquals(s.Finding, twin)).Thread;
    }

    /// <summary>CARD-2489 D-1: the candidate with <see cref="AlsoRaisedFlag"/>, kept over its twin.</summary>
    public static FindingCandidate KeptOverTwin(FindingCandidate candidate) =>
        IsKeptOverTwin(candidate) ? candidate : candidate with { Flags = [.. candidate.Flags, AlsoRaisedFlag] };

    /// <summary>The thread as a collate candidate, for the semantic pass (<c>X1</c>, check <c>external:&lt;login&gt;</c>).</summary>
    public static FindingCandidate AsCandidate(ReviewExternalThread thread, int index) =>
        new($"X{index + 1}", ReviewThreadSync.ExternalCheckPrefix + thread.Author, ReviewThreadSync.ExternalCheckPrefix + thread.Author,
            ReviewSeverity.Minor, 0, thread.Path, thread.Line, null, false, $"(code host thread {thread.ThreadId})", thread.Title,
            $"Raised by {thread.Author} on the PR.\n\n{thread.Body}", null, [ReviewThreadSync.ExternalFlag], null);

    /// <summary>Whether a collate candidate stands for an external thread (<see cref="AsCandidate"/>).</summary>
    public static bool IsThread(FindingCandidate candidate) => candidate.Flags.Contains(ReviewThreadSync.ExternalFlag, StringComparer.Ordinal)
        && candidate.Check.StartsWith(ReviewThreadSync.ExternalCheckPrefix, StringComparison.Ordinal);

    /// <summary>The <c>findings/dropped</c> reason: <c>duplicate of an external thread &lt;url&gt; (raised by @dana at a.cs:12, ...)</c>.</summary>
    public static string DropReason(ReviewExternalThread thread, int candidateLine, string how) =>
        $"duplicate of an external thread {thread.Url ?? thread.ThreadId} (raised by @{thread.Author} at {thread.Path}:{thread.Line}, "
        + $"{Math.Abs(thread.Line - candidateLine)} lines apart, {how})";

    public static ReviewExternalTwin Of(ReviewExternalThread thread, FindingCandidate candidate, string how) =>
        new(thread.CommentId, thread.Url, thread.Author, thread.Path, thread.Line, candidate.Check, candidate.Severity.ToString().ToLowerInvariant(),
            candidate.Title, candidate.Body, candidate.Suggestion, how);

    /// <summary>The reply <c>ExternalTwin: reply</c> posts on the other reviewer's thread: what Antiphon's reviewer found, and its change.</summary>
    public static string ReplyBody(ReviewExternalTwin twin)
    {
        var text = new StringBuilder("Antiphon's review found the same defect")
            .Append(" (").Append(twin.Severity).Append(twin.Check is { Length: > 0 } check && !string.Equals(check, "none", StringComparison.OrdinalIgnoreCase) ? $", check {check}" : "")
            .Append("), so it is not opening a second thread:\n\n**").Append(twin.Title.Trim()).Append("**\n\n").Append(twin.Body.Trim()).Append('\n');
        if (!string.IsNullOrWhiteSpace(twin.Suggestion))
            text.Append("\nSuggested change:\n\n```\n").Append(twin.Suggestion.TrimEnd()).Append("\n```\n");
        return text.ToString();
    }

    private static ReviewFinding StandIn(ReviewExternalThread thread) => new()
    {
        Key = "",
        CheckId = ReviewThreadSync.ExternalCheckPrefix + thread.Author,
        FilePath = thread.Path,
        LineStart = thread.Line,
        Title = thread.Title,
    };

    private static string FirstLine(string body)
    {
        var line = body.Trim().Split('\n', 2)[0].Trim();
        return line.Length == 0 ? "(empty comment)" : line;
    }
}
