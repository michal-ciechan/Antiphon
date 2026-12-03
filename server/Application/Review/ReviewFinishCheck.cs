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
        var addressed = Verdicts.Count(v => v.Verdict == "addressed");
        var notAddressed = Verdicts.Count(v => v.Verdict == "not-addressed");
        var unclear = Verdicts.Count(v => v.Verdict == "unclear");
        if (addressed + notAddressed + unclear > 0)
            text += $"\nOther reviewers' threads (GitHub #66): {addressed} addressed, {notAddressed} not addressed, {unclear} unclear";
        if (ExternalOpen > 0)
            text += $"\n{ExternalOpen} threads from other reviewers are still unresolved";
        return text;
    }
}

/// <summary>
/// GitHub #65: a run that ends on merge or close checks its open findings against the final head first, with a rule and no
/// model: the finding's anchor line is looked for in its file at that head, ignoring spacing (CARD-2221). Gone: <c>Fixed</c>,
/// with a bot <c>Fixed</c> event that finding sync posts to the thread and resolves; on a live PR (a reconcile) only
/// <c>WillFix</c>, left for the next round's check. Still there: open, reported with its current line. File
/// removed: <c>Outdated</c>. Findings imported from other reviewers (#64) keep their thread's state and are counted.
/// </summary>
public static class ReviewFinishCheck
{
    public static async Task<ReviewFinishReport> CheckAsync(string outcome, string reviewedHead, string finalHead, IReadOnlyList<ReviewFinding> findings,
        Func<string, Task<string?>> readAtFinalHead, DateTime now, Action<ReviewFindingEvent> addEvent, bool replyStillPresent = false,
        bool livePullRequest = false)
    {
        var moved = !string.Equals(reviewedHead, finalHead, StringComparison.OrdinalIgnoreCase);
        var files = new Dictionary<string, string?>(StringComparer.Ordinal);
        var verdicts = new List<ReviewFinishVerdict>();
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
                if (replyStillPresent && finding.ExternalCommentId is not null && finding.Events.All(e => e.Text != note))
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

                verdicts.Add(new(finding.Key, "still-present", $"{finding.FilePath}:{at + 1}"));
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

    private static string Squash(string line) => string.Concat(line.Where(c => !char.IsWhiteSpace(c)));
}
