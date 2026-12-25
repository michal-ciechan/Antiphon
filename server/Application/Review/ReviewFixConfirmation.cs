using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review;

/// <summary>One finding's latest fix-check verdict, the head it was checked at and when.</summary>
public sealed record ReviewLatestFixVerdict(FixVerdict Verdict, string Head, DateTime CheckedAt);

/// <summary>
/// GitHub #320: a finding's latest fix-check verdict, and a person's one-click answer to an unconfirmed one. <b>Confirm fixed</b>
/// records the person's <c>Fixed</c> whose text starts with <see cref="ConfirmedPrefix"/>: unlike a plain Fixed (a claim, GitHub #146)
/// it is not checked again, and finding sync resolves the thread. <b>Still present</b> records the person's reply starting with
/// <see cref="StillPresentPrefix"/>, reopens a claimed or will-fix finding, and posts the reply on the thread.
/// </summary>
public static class ReviewFixConfirmation
{
    public const string Fixed = "fixed";
    public const string Present = "present";

    public const string ConfirmedPrefix = "Confirmed fixed. ";
    public const string StillPresentPrefix = "Still present. ";

    private const int MaxExcerpt = 1500;

    /// <summary>A person's <c>Fixed</c> made by Confirm fixed: settled, not a claim.</summary>
    public static bool IsConfirmation(ReviewFindingEvent evt) =>
        evt.Action == ReviewFindingAction.Fixed && evt.ActorLogin != ReviewWalk.BotLogin
        && evt.Text?.StartsWith(ConfirmedPrefix, StringComparison.Ordinal) == true;

    private static bool IsStillPresent(ReviewFindingEvent evt) =>
        evt.Action == ReviewFindingAction.Reply && evt.ActorLogin != ReviewWalk.BotLogin
        && evt.Text?.StartsWith(StillPresentPrefix, StringComparison.Ordinal) == true;

    /// <summary>
    /// Each finding key's latest judged verdict across fix-verify nodes, manual fix checks and reconcile or finish reports. An
    /// untouched verdict (no model call) counts only when nothing judged the finding.
    /// </summary>
    public static IReadOnlyDictionary<string, ReviewLatestFixVerdict> Latest(IEnumerable<ReviewNodeExecution> executions)
    {
        var latest = new Dictionary<string, ReviewLatestFixVerdict>(StringComparer.Ordinal);
        foreach (var execution in executions.OrderBy(At).ThenBy(e => e.Sequence))
        {
            var report = ReportOf(execution);
            if (report is null)
                continue;
            var at = At(execution);
            foreach (var verdict in report.Verdicts)
            {
                if (verdict.Verdict == FixVerifyVerdicts.Untouched && latest.ContainsKey(verdict.Key))
                    continue;
                latest[verdict.Key] = new ReviewLatestFixVerdict(verdict, report.Head, at);
            }
        }

        return latest;
    }

    /// <summary>
    /// GitHub #384: the keys whose last judged verdict was not a yes (partly fixed, still present, exempted, or below the bar). The flagged
    /// line being gone does not make such a finding fixed; only a new check, or a person, does. A check with no answer judges nothing.
    /// </summary>
    public static IReadOnlySet<string> HeldOpen(IEnumerable<ReviewNodeExecution> executions, FixVerifyReport? now = null) =>
        executions.OrderBy(At).ThenBy(e => e.Sequence).Select(ReportOf).Append(now).OfType<FixVerifyReport>()
            .SelectMany(r => r.Verdicts).Where(v => v.Verdict != FixVerifyVerdicts.Untouched && (v.Verdict != FixVerifyVerdicts.Unverified || v.Confidence is not null))
            .GroupBy(v => v.Key, StringComparer.Ordinal).Where(g => g.Last().Verdict is not (FixVerifyVerdicts.Fixed or FixVerifyVerdicts.Outdated))
            .Select(g => g.Key).ToHashSet(StringComparer.Ordinal);

    private static DateTime At(ReviewNodeExecution e) => e.CompletedAt ?? e.StartedAt ?? DateTime.MinValue;

    private static FixVerifyReport? ReportOf(ReviewNodeExecution execution) =>
        execution.NodeId is ReviewService.ReconcileNode or ReviewService.FinishReportNode
            ? ReviewWalk.Output<ReviewFinishReport>(execution)?.FixCheck
            : ReviewWalk.Output<FixVerifyReport>(execution);

    /// <summary>A verdict below the bar that a person may settle: judged with a probability, not acted on.</summary>
    public static bool IsUnconfirmed(FixVerdict verdict) => verdict.Verdict == FixVerifyVerdicts.Unverified && verdict.Confidence is not null;

    /// <summary>The finding's statuses a person's answer applies to: open, a person's unconfirmed Fixed, and agreed or deferred.</summary>
    public static bool Answerable(ReviewFinding finding) =>
        ReviewRoundsPolicy.OpenStatuses.Contains(finding.Status) || ReviewRoundsPolicy.IsClaimedFixed(finding)
        || finding.Status is ReviewFindingStatus.Accepted or ReviewFindingStatus.Deferred;

    public static ReviewFindingFixCheckDto? Dto(ReviewFinding finding, ReviewLatestFixVerdict? latest, double threshold)
    {
        if (latest is null)
            return null;
        var v = latest.Verdict;
        var answer = finding.Events.Where(e => e.CreatedAt >= latest.CheckedAt && (IsConfirmation(e) || IsStillPresent(e)))
            .OrderBy(e => e.CreatedAt).LastOrDefault();
        return new ReviewFindingFixCheckDto(v.Verdict, v.Leaning, v.Confidence, threshold, v.Commit, v.Citation, latest.Head, v.Detail,
            Excerpt(v.Evidence), latest.CheckedAt)
        {
            Decision = answer is null ? null : IsConfirmation(answer) ? Fixed : Present,
            DecidedBy = answer is null ? null : answer.ActorDisplayName ?? answer.ActorLogin,
            DecidedAt = answer?.CreatedAt,
            CanDecide = answer is null && IsUnconfirmed(v) && Answerable(finding),
        };
    }

    /// <summary>The hunk with the flagged line, else the first hunk, else the head lines around it; cut to a short excerpt.</summary>
    private static string? Excerpt(FixEvidence? evidence)
    {
        var text = evidence?.Hunks.FirstOrDefault(h => h.Tag == "anchor")?.Text ?? evidence?.Hunks.FirstOrDefault()?.Text ?? evidence?.HeadExcerpt;
        if (string.IsNullOrWhiteSpace(text))
            return null;
        return text.Length <= MaxExcerpt ? text : text[..MaxExcerpt] + "\n...";
    }

    /// <summary>"looks addressed (p=0.65, below the 0.80 bar) at `src/A.cs:42`": what the check said, for the person's event.</summary>
    public static string Said(FixVerdict verdict, double threshold)
    {
        var leaning = verdict.Leaning switch
        {
            FixVerifyVerdicts.Fixed => "looks addressed",
            FixVerifyVerdicts.Partly => "possibly partly fixed",
            FixVerifyVerdicts.NotFixed => "probably not fixed",
            FixVerifyVerdicts.Outdated => "possibly outdated",
            _ => "not verified",
        };
        var p = verdict.Confidence is { } c ? $" (p={c:0.00}, below the {threshold:0.00} bar)" : "";
        var at = verdict.Citation is { } citation ? $" at `{citation}`" : "";
        return $"{leaning}{p}{at}";
    }
}
