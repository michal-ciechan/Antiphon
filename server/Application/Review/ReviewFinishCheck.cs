using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review;

/// <summary>One finding's verdict when a run finishes (GitHub #65).</summary>
public sealed record ReviewFinishVerdict(string Key, string Verdict, string Detail);

/// <summary>What a finishing run found: the head it checked, each open finding's verdict, and what is still open.</summary>
public sealed record ReviewFinishReport(string Outcome, string ReviewedHead, string FinalHead, bool HeadMoved, IReadOnlyList<ReviewFinishVerdict> Verdicts,
    int ExternalOpen)
{
    /// <summary>GitHub #115: the fix check's report (each finding's verdict, confidence, evidence and model); null when it did not run.</summary>
    public FixVerifyReport? FixCheck { get; init; }

    public string Summary()
    {
        var fixedCount = Verdicts.Count(v => v.Verdict == "fixed");
        var open = Verdicts.Where(v => v.Verdict == "still-present").ToList();
        var outdated = Verdicts.Count(v => v.Verdict == "outdated");
        var text = $"{Outcome} at {ReviewIntake.Short(FinalHead)}"
            + (HeadMoved ? $"; the head moved after the last review ({ReviewIntake.Short(ReviewedHead)}), so open findings were checked against it" : "")
            + $": {fixedCount} fixed, {open.Count} still open, {outdated} outdated";
        if (open.Count > 0)
            text += "\nStill open: " + string.Join("; ", open.Select(v => $"{v.Key} {v.Detail}"));
        text += KeyLines("fixed", "outdated");
        var addressed = Verdicts.Count(v => v.Verdict == "addressed");
        var notAddressed = Verdicts.Count(v => v.Verdict == "not-addressed");
        var unclear = Verdicts.Count(v => v.Verdict == "unclear");
        if (addressed + notAddressed + unclear > 0)
            text += $"\nOther reviewers' threads (GitHub #66): {addressed} addressed, {notAddressed} not addressed, {unclear} unclear";
        text += KeyLines("addressed", "not-addressed", "unclear");
        if (ExternalOpen > 0)
            text += $"\n{ExternalOpen} threads from other reviewers are still unresolved";
        return text;
    }

    /// <summary>CARD-2154: one line per finding whose verdict is one of <paramref name="kinds"/>: its key, its verdict and the detail.</summary>
    private string KeyLines(params string[] kinds) =>
        string.Concat(Verdicts.Where(v => kinds.Contains(v.Verdict, StringComparer.Ordinal))
            .Select(v => $"\n{v.Key} {v.Verdict}{(string.IsNullOrWhiteSpace(v.Detail) ? "" : $": {v.Detail}")}"));
}

/// <summary>
/// GitHub #65: a run that ends on merge or close checks its open findings against the final head first, with a rule and no
/// model: the finding's anchor line is looked for in its file at that head, ignoring spacing (CARD-2221). Gone: <c>Fixed</c>,
/// with a bot <c>Fixed</c> event that finding sync posts to the thread and resolves; on a live PR (a reconcile) only
/// <c>WillFix</c>, left for the next round's check. Still there: open, reported with its current line. File
/// removed: <c>Outdated</c>. Findings imported from other reviewers (#64) keep their thread's state and are counted.
/// GitHub #146: a person's unconfirmed <c>Fixed</c> is checked first (<see cref="CheckClaimsAsync"/>), unless the instance trusts
/// the author (<c>Review:Policy:FixVerify:TrustAuthorFixed</c>).
/// GitHub #384: a finding the last fix check did not call fixed (<c>heldOpen</c>), or that is marked partly fixed, is never <c>Fixed</c>
/// here: it keeps its status, and a merge or close says on its thread how it was left.
/// </summary>
public static class ReviewFinishCheck
{
    public static async Task<ReviewFinishReport> CheckAsync(string outcome, string reviewedHead, string finalHead, IReadOnlyList<ReviewFinding> findings,
        Func<string, Task<string?>> readAtFinalHead, DateTime now, Action<ReviewFindingEvent> addEvent, bool replyStillPresent = false,
        bool livePullRequest = false, bool trustAuthor = false, IReadOnlySet<string>? heldOpen = null)
    {
        var moved = !string.Equals(reviewedHead, finalHead, StringComparison.OrdinalIgnoreCase);
        var files = new Dictionary<string, string?>(StringComparer.Ordinal);
        var verdicts = new List<ReviewFinishVerdict>();
        if (!trustAuthor)
            await CheckClaimsAsync(outcome, finalHead, findings, readAtFinalHead, now, addEvent, livePullRequest, files, verdicts, heldOpen);
        var open = findings.Where(f => ReviewRoundsPolicy.OpenStatuses.Contains(f.Status)).OrderBy(f => f.CreatedAt).ToList();
        foreach (var finding in open.Where(f => !f.Flags.Contains(ReviewThreadSync.ExternalFlag, StringComparer.OrdinalIgnoreCase)))
        {
            var anchor = finding.Anchor.Trim();
            if (anchor.Length == 0 || finding.FilePath.Length == 0)
            {
                verdicts.Add(new(finding.Key, "still-present", $"{finding.FilePath}: no anchor to check"));
                continue;
            }

            if (!files.TryGetValue(finding.FilePath, out var text))
                files[finding.FilePath] = text = await readAtFinalHead(finding.FilePath);
            if (text is null)
            {
                finding.Status = ReviewFindingStatus.Outdated;
                finding.UpdatedAt = now;
                verdicts.Add(new(finding.Key, "outdated", $"{finding.FilePath} is gone at {ReviewIntake.Short(finalHead)}"));
                continue;
            }

            var lines = text.ReplaceLineEndings("\n").Split('\n');
            var at = Array.FindIndex(lines, l => l.Contains(anchor, StringComparison.Ordinal));
            // CARD-2221: a line whose only change is its spacing is the same line, not a fix.
            if (at < 0)
            {
                var squashed = Squash(anchor);
                at = Array.FindIndex(lines, l => Squash(l).Contains(squashed, StringComparison.Ordinal));
            }

            if (at >= 0)
            {
                // GitHub #66: a reconcile tells the thread it is still open, once per head.
                var note = $"Still present in {ReviewIntake.Short(finalHead)} at {finding.FilePath}:{at + 1}.";
                // GitHub #228: not on a disputed finding: the dispute settles it, and the reply would read as ignoring the author's.
                if (replyStillPresent && finding.ExternalCommentId is not null && finding.Status != ReviewFindingStatus.Disputed
                    && finding.Events.All(e => e.Text != note))
                {
                    addEvent(new ReviewFindingEvent
                    {
                        Id = Guid.NewGuid(),
                        FindingId = finding.Id,
                        Action = ReviewFindingAction.Reply,
                        ActorLogin = ReviewWalk.BotLogin,
                        Text = note,
                        SyncState = ReviewSyncState.Pending,
                        CreatedAt = now,
                    });
                }

                if (finding.PartlyFixed && !livePullRequest)
                    LeftOpen(finding, outcome, finalHead, now, addEvent);
                verdicts.Add(new(finding.Key, "still-present", $"{finding.FilePath}:{at + 1}{PartlyNote(finding)}"));
                continue;
            }

            if (livePullRequest)
            {
                // CARD-2221: on a live PR a gone line is a claim, not a verdict (it may have been reworded): the finding waits as
                // WillFix for the next round's still_present check, and with FinishModelCheck it is asked now.
                if (finding.Status == ReviewFindingStatus.Open)
                    (finding.Status, finding.UpdatedAt) = (ReviewFindingStatus.WillFix, now);
                verdicts.Add(new(finding.Key, "still-present",
                    $"{finding.FilePath}: the flagged line is gone at {ReviewIntake.Short(finalHead)}, not yet verified"));
                continue;
            }

            if (Held(finding, heldOpen))
            {
                LeftOpen(finding, outcome, finalHead, now, addEvent);
                verdicts.Add(new(finding.Key, "still-present",
                    $"{finding.FilePath}: the flagged line is gone, but the last fix check did not call it fixed{PartlyNote(finding)}"));
                continue;
            }

            finding.Status = ReviewFindingStatus.Fixed;
            finding.UpdatedAt = now;
            addEvent(new ReviewFindingEvent
            {
                Id = Guid.NewGuid(),
                FindingId = finding.Id,
                Action = ReviewFindingAction.Fixed,
                ActorLogin = ReviewWalk.BotLogin,
                Text = $"Fixed in {ReviewIntake.Short(finalHead)}: the flagged line is no longer in {finding.FilePath} (checked when the PR was {outcome.ToLowerInvariant()}).",
                SyncState = finding.ExternalCommentId is null ? ReviewSyncState.NotApplicable : ReviewSyncState.Pending,
                CreatedAt = now,
            });
            verdicts.Add(new(finding.Key, "fixed", $"anchor gone at {ReviewIntake.Short(finalHead)}"));
        }

        var externalOpen = open.Count(f => f.Flags.Contains(ReviewThreadSync.ExternalFlag, StringComparer.OrdinalIgnoreCase));
        return new ReviewFinishReport(outcome, reviewedHead, finalHead, moved, verdicts, externalOpen);
    }

    private static bool Held(ReviewFinding finding, IReadOnlySet<string>? heldOpen) => finding.PartlyFixed || heldOpen?.Contains(finding.Key) == true;

    private static string PartlyNote(ReviewFinding finding) =>
        !finding.PartlyFixed ? "" : finding.Remaining is { } left ? $" (partly fixed: {left})" : " (partly fixed)";

    /// <summary>GitHub #384: the last word on a finding that ends open. Nothing when the fix check has just answered it, or a dispute settles it.</summary>
    private static void LeftOpen(ReviewFinding finding, string outcome, string finalHead, DateTime now, Action<ReviewFindingEvent> addEvent)
    {
        if (finding.Status == ReviewFindingStatus.Disputed
            || finding.Events.Any(e => e.ActorLogin == ReviewWalk.BotLogin && e.CreatedAt == now && e.SyncState == ReviewSyncState.Pending))
            return;
        var left = !finding.PartlyFixed ? "still open: the last fix check did not confirm a fix"
            : finding.Remaining is { } remaining ? $"partly fixed; still open: {remaining.TrimEnd('.')}" : "partly fixed";
        ReviewFixVerifier.AddBotEvent(finding, ReviewFindingAction.Reply,
            $"The PR was {outcome.ToLowerInvariant()} at `{ReviewIntake.Short(finalHead)}` with this {left}.", reply: true, now, (_, e) => addEvent(e));
    }

    /// <summary>
    /// GitHub #146: a person's unconfirmed <c>Fixed</c> (<see cref="ReviewRoundsPolicy.IsClaimedFixed"/>) that the fix check left as
    /// it was. Its file gone, or its flagged line gone (ignoring spacing), at the final head confirms it with a bot <c>Fixed</c>
    /// event (finding sync resolves the thread), on a live PR too. Otherwise a merged PR resolves it as well, saying the fix was
    /// not rechecked; a closed PR gets one final reply and the thread stays open; a live PR (reconcile) leaves it for the next push.
    /// A file the host cannot read counts as "not rechecked". GitHub #384: when the last fix check did not call it fixed, only a file that is
    /// gone confirms it; on a merge or close the claim stays as it is, with one final reply.
    /// </summary>
    private static async Task CheckClaimsAsync(string outcome, string finalHead, IReadOnlyList<ReviewFinding> findings,
        Func<string, Task<string?>> readAtFinalHead, DateTime now, Action<ReviewFindingEvent> addEvent, bool livePullRequest,
        Dictionary<string, string?> files, List<ReviewFinishVerdict> verdicts, IReadOnlySet<string>? heldOpen)
    {
        var head = ReviewIntake.Short(finalHead);
        foreach (var finding in findings.Where(ReviewRoundsPolicy.IsClaimedFixed).OrderBy(f => f.CreatedAt).ToList())
        {
            var who = ReviewRoundsPolicy.ClaimedBy(finding);
            string? gone = null;
            var held = Held(finding, heldOpen);
            var where = "could not be checked";
            if (finding.FilePath.Length > 0)
            {
                var read = true;
                if (!files.TryGetValue(finding.FilePath, out var text))
                {
                    try
                    {
                        text = await readAtFinalHead(finding.FilePath);
                        files[finding.FilePath] = text;
                    }
                    catch (CodeHostException)
                    {
                        read = false;
                    }
                }

                var anchor = finding.Anchor.Trim();
                if (read && text is null)
                    gone = $"{finding.FilePath} is gone";
                else if (read && anchor.Length > 0)
                {
                    var lines = text!.ReplaceLineEndings("\n").Split('\n');
                    var squashed = Squash(anchor);
                    var at = Array.FindIndex(lines, l => l.Contains(anchor, StringComparison.Ordinal) || Squash(l).Contains(squashed, StringComparison.Ordinal));
                    if (at < 0 && held)
                        where = "is gone, but the last fix check did not call it fixed";
                    else if (at < 0)
                        gone = $"the flagged line is no longer in {finding.FilePath}";
                    else
                        where = $"is still at {finding.FilePath}:{at + 1}";
                }
            }

            if (gone is not null)
            {
                Event(ReviewFindingAction.Fixed, $"At `{head}`: {gone}; {who} marked this fixed (checked when the PR was {outcome.ToLowerInvariant()}).");
                verdicts.Add(new(finding.Key, "fixed", $"{who}'s Fixed confirmed: {gone} at {head}"));
            }
            else if (livePullRequest)
            {
                verdicts.Add(new(finding.Key, "claimed", $"{who} marked it fixed; the next push rechecks it"));
            }
            else if (held)
            {
                Event(ReviewFindingAction.Reply, $"The PR was {outcome.ToLowerInvariant()} at `{head}`; {who} marked this fixed, and the last fix check did not confirm it (the flagged line {where}).");
                verdicts.Add(new(finding.Key, "claimed", $"{who} marked it fixed; the last fix check did not confirm it"));
            }
            else if (string.Equals(outcome, "Merged", StringComparison.OrdinalIgnoreCase))
            {
                Event(ReviewFindingAction.Fixed, $"Resolved when the PR was merged at `{head}`: {who} marked this fixed; it was not rechecked (the flagged line {where}).");
                verdicts.Add(new(finding.Key, "fixed", $"{who}'s Fixed, resolved on merge without a recheck"));
            }
            else
            {
                Event(ReviewFindingAction.Reply, $"The PR was {outcome.ToLowerInvariant()} at `{head}`; {who} marked this fixed and it was not rechecked.");
                verdicts.Add(new(finding.Key, "claimed", $"{who} marked it fixed; not rechecked before the PR was {outcome.ToLowerInvariant()}"));
            }

            void Event(ReviewFindingAction action, string body)
            {
                finding.UpdatedAt = now;
                ReviewFixVerifier.AddBotEvent(finding, action, body, reply: true, now, (_, e) => addEvent(e));
            }
        }
    }

    private static string Squash(string line) => string.Concat(line.Where(c => !char.IsWhiteSpace(c)));
}
