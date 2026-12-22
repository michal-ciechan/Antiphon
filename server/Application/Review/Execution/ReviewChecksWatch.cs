using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Review.Execution;

/// <summary>
/// GitHub #337: <c>WaitForChecks: watch</c>. Branch protection already keeps a PR from merging until its required checks pass, so holding the
/// bot approval until CI is green only delays it, and deadlocks on a check that counts approvals. Under watch a clean PR that needs no person
/// is approved while its awaited checks still run; the run then keeps reading them on the approved head (check events, refresh, a due poll),
/// as a run at a person's gate does (GitHub #300), so the badge, <c>clean:</c> and the digest stay accurate. A check that fails afterwards is
/// announced once on the PR, and <c>WatchOnFailure</c> may also set <c>antiphon/approval</c> to failure (success again once every awaited
/// check passed) or dismiss the bot's approval. The approval's summary follows the checks. The merge step merges only once they all passed.
/// </summary>
public static class ReviewChecksWatch
{
    /// <summary>The last line of the bot approval's summary while the checks are watched; it follows each read.</summary>
    public const string Prefix = "CI watched after approval: ";

    /// <summary>Start on the approved head. A failure waived at approval has already been accounted for.</summary>
    public static string Start(ReviewChecksWait.State state, ReviewChecksWait.Spec spec, string head, DateTime now) =>
        ReviewWalk.ToJson(ReviewChecksWait.Kept(state, spec, head, now) with
        {
            Watching = true,
            Announced = ReviewChecksWait.FailureKey(state, head),
        });

    /// <summary>Whether <paramref name="run"/> watches its checks on <paramref name="head"/> (the head the bot approved).</summary>
    public static bool Watching(ReviewRun run, string head) =>
        run.Subject.PrNumber is not null && ReviewChecksWait.Snapshot(run.ChecksJson, head) is { Watching: true };

    /// <summary>
    /// Reads the watched checks on <paramref name="head"/> again and keeps them. A newly failed set is announced once (and acted on under
    /// <c>WatchOnFailure</c>); once every awaited check passed after a failure, a failed <c>antiphon/approval</c> goes back to success. The
    /// bot approval's summary of iteration <paramref name="iteration"/> ends with where the checks stand.
    /// </summary>
    internal static async Task<Change?> RefreshAsync(ICodeHost host, CodeHostTarget target, ReviewRun run, int iteration,
        ReviewChecksWait.Spec spec, string head, DateTime now, CancellationToken ct)
    {
        // Both callers established Watching on this head. Read the private delivery fields with the announcement key.
        var prior = JsonSerializer.Deserialize<Notice>(run.ChecksJson!, ReviewWalk.Json)!;
        var announced = prior.Announced;
        var state = await ReviewChecksWait.ReadStateAsync(host, target, run.Subject.BaseRef, head, spec, ct);
        Decision? decision = null;
        var status = spec.OnFailure == ReviewChecksWait.WatchStatus && host.Capabilities.SupportsCommitStatuses && !run.DryRun;
        if (state.Verdict == ReviewChecksWait.Verdict.Failed)
        {
            var key = ReviewChecksWait.FailureKey(state, head);
            // An announcement only deduplicates the comment. The same failure may overtake a queued restoration.
            if (status)
                decision = new(CodeHostStatusState.Failure, Cap("A required check failed after approval: "
                    + string.Join(", ", state.Failed.Select(c => c.Name))), key, key == announced ? null : FailureComment(state, spec.OnFailure, head));
            else
                announced = await AnnounceAsync(host, target, run, state, spec, head, announced, ct);
        }
        else if (state.Verdict == ReviewChecksWait.Verdict.Passed)
        {
            if (status)
                decision = new(CodeHostStatusState.Success, Restored, null, null);
            else
                announced = null;
        }
        else if (status)
            decision = prior.PendingFailure;

        var checks = ReviewChecksWait.Kept(state, spec, head, now) with { Watching = true, Announced = announced };
        Follow(run, iteration, state);
        if (decision is not null || prior.ConfirmedComments is { Count: > 0 })
            return new(checks, decision, prior.PendingFailure, prior.ConfirmedComments ?? new());
        run.ChecksJson = ReviewWalk.ToJson(checks);
        return null;
    }

    internal const string Restored = "Approved by Antiphon; the required checks passed";

    private sealed record Notice(string? Announced, Decision? PendingFailure, Queue<string>? ConfirmedComments);
    internal sealed record Decision(CodeHostStatusState State, string Description, string? Announcement, string? Comment);
    internal sealed record Change(ReviewRunChecksDto Checks, Decision? Current, Decision? Previous, Queue<string> ConfirmedComments)
    {
        // Persist the exact text until the comment succeeds, independently of the newest observation.
        internal string Keep(ReviewRunChecksDto checks, bool pending)
        {
            if ((!pending || Current?.Comment is null) && ConfirmedComments.Count == 0)
                return ReviewWalk.ToJson(checks);
            var saved = JsonSerializer.SerializeToNode(checks, ReviewWalk.Json)!;
            if (pending && Current?.Comment is not null)
                saved["pendingFailure"] = JsonSerializer.SerializeToNode(Current, ReviewWalk.Json);
            if (ConfirmedComments.Count != 0)
                saved["confirmedComments"] = JsonSerializer.SerializeToNode(ConfirmedComments, ReviewWalk.Json);
            return saved.ToJsonString();
        }
    }

    /// <summary>The PR comment for a check that failed after the approval, and what Antiphon did about it.</summary>
    public static string FailureComment(ReviewChecksWait.State state, string onFailure, string head) =>
        $"**A required check failed on {ReviewIntake.Short(head)} after Antiphon approved it.**\n\n"
        + ReviewChecksWait.FailedList(state) + "\n\n"
        + onFailure switch
        {
            ReviewChecksWait.WatchStatus => "Antiphon set `antiphon/approval` to failure; it goes back to success once every required check passes. "
                + "Push a fix, or re-run the check.",
            ReviewChecksWait.WatchDismiss => "Antiphon dismissed its approval. Push a fix (a new round reviews it), or re-run the check and approve it "
                + "yourself.",
            _ => "The approval stands (WatchOnFailure: comment); branch protection keeps the PR from merging until the check passes. Push a fix, or "
                + "re-run the check.",
        };

    /// <summary>
    /// Announces a failed set once: <c>WatchOnFailure</c>'s action first (a failed <c>antiphon/approval</c>, or the approval dismissed), then
    /// the comment. Returns the key now announced, or <paramref name="announced"/> when it already was or the host refused (tried again).
    /// </summary>
    private static async Task<string?> AnnounceAsync(ICodeHost host, CodeHostTarget target, ReviewRun run, ReviewChecksWait.State state,
        ReviewChecksWait.Spec spec, string head, string? announced, CancellationToken ct)
    {
        var key = ReviewChecksWait.FailureKey(state, head);
        if (key is null || key == announced || run.DryRun)
            return announced;
        var names = string.Join(", ", state.Failed.Select(c => c.Name));
        try
        {
            if (spec.OnFailure == ReviewChecksWait.WatchDismiss && host.Capabilities.CanApprove)
                await host.DismissApprovalAsync(target, head, $"A required check failed on {ReviewIntake.Short(head)} after Antiphon approved it: {names}.", ct);
            if (host.Capabilities.CanPostConversation)
                await host.PostConversationCommentAsync(target, FailureComment(state, spec.OnFailure, head), ct);
            return key;
        }
        catch (CodeHostException)
        {
            return announced;
        }
    }

    private static void Follow(ReviewRun run, int iteration, ReviewChecksWait.State state)
    {
        const string marker = "\n" + Prefix;
        var approval = run.Nodes.Where(n => n.Iteration == iteration && n.ItemKey == null && n.Summary?.Contains(marker, StringComparison.Ordinal) == true)
            .MaxBy(n => n.Sequence);
        if (approval?.Summary is { } summary)
            approval.Summary = summary[..summary.LastIndexOf(marker, StringComparison.Ordinal)] + marker + state.Summary;
    }

    private static string Cap(string text) => text.Length <= 120 ? text : text[..117] + "...";
}
