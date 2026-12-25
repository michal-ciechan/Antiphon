using System.Globalization;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #200: a still-open finding raised in an earlier round, as a round's summary, route and gate list it: the round that
/// raised it, its severity, whether it blocks this round (<see cref="ReviewRoundsPolicy.IsBlocking"/>, so text and blocking agree),
/// why not when it does not, and this iteration's fix verdict with its confidence.
/// </summary>
public sealed record ReviewCarriedFinding(string Key, int RoundRaised, ReviewSeverity Severity, bool Blocking, string? NotBlocking,
    string? Verdict, double? Confidence)
{
    /// <summary>
    /// GitHub #66: for a finding with no thread (summary-only), what the fix check would have replied on its thread
    /// (<see cref="FixVerdict.Detail"/>, for example <c>still present at `abc1234` at `src/A.cs:42`</c>); null otherwise.
    /// </summary>
    public string? Detail { get; init; }

    /// <summary>GitHub #384: for a partly fixed finding, what is left (the reply's words, else empty); null when it is not partly fixed.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Remaining { get; init; }
}

/// <summary>GitHub #200: the findings a round carries from earlier rounds, and the line that lists them.</summary>
public static class ReviewCarriedFindings
{
    /// <summary>
    /// The still-open findings (Open, WillFix, Disputed) raised before <paramref name="round"/> that the author was shown (placed
    /// inline or in the summary, or posted before placements were recorded) or that block anyway, oldest round first. Findings
    /// imported from other reviewers are left out. <paramref name="report"/> is this iteration's fix check, null when it did not run.
    /// </summary>
    public static IReadOnlyList<ReviewCarriedFinding> Of(IEnumerable<ReviewFinding> findings, int round, ReviewPolicySettings policy,
        FixVerifyReport? report)
    {
        var verdicts = new Dictionary<string, FixVerdict>(StringComparer.OrdinalIgnoreCase);
        foreach (var verdict in report?.Verdicts ?? [])
            verdicts[verdict.Key] = verdict;
        return findings
            .Where(f => f.RoundRaised < round && ReviewRoundsPolicy.OpenStatuses.Contains(f.Status)
                && !f.Flags.Contains(ReviewThreadSync.ExternalFlag, StringComparer.OrdinalIgnoreCase))
            .Select(f => (Finding: f, Blocking: ReviewRoundsPolicy.IsBlocking(f, round, policy)))
            .Where(c => c.Blocking || Shown(c.Finding))
            .OrderBy(c => c.Finding.RoundRaised).ThenBy(c => c.Finding.CreatedAt).ThenBy(c => c.Finding.Key, StringComparer.Ordinal)
            .Select(c =>
            {
                verdicts.TryGetValue(c.Finding.Key, out var verdict);
                return new ReviewCarriedFinding(c.Finding.Key, c.Finding.RoundRaised, c.Finding.Severity, c.Blocking,
                    c.Blocking ? null : NotBlocking(c.Finding, round, policy), verdict?.Verdict, verdict?.Confidence)
                {
                    Detail = SummaryDetail(c.Finding, verdict),
                    Remaining = c.Finding.PartlyFixed ? c.Finding.Remaining ?? "" : null,
                };
            })
            .ToList();
    }

    /// <summary>
    /// GitHub #66: the verdict line a finding with no thread gets in the round summary instead of a thread reply: still open after a
    /// not-fixed, partly or unverified verdict the check said something about. Null for a finding with a thread.
    /// </summary>
    public static string? SummaryDetail(ReviewFinding finding, FixVerdict? verdict) =>
        finding.ExternalCommentId is null && verdict is { Detail: { } detail }
            && verdict.Verdict is FixVerifyVerdicts.NotFixed or FixVerifyVerdicts.Partly or FixVerifyVerdicts.Unverified or FixVerifyVerdicts.Exempted
            ? detail : null;

    /// <summary>
    /// The carried findings by round, for example <c>carried from round 1: F5 major, fix not verified (p=0.60); F3 minor, not fixed
    /// (p=0.87)</c>; a finding that does not block says why (<c>, below round 2's bar</c>). Null when there are none.
    /// </summary>
    public static string? Describe(IReadOnlyList<ReviewCarriedFinding>? carried) => carried is not { Count: > 0 }
        ? null
        : string.Join("; ", carried.GroupBy(c => c.RoundRaised).OrderBy(g => g.Key)
            .Select(g => $"carried from round {g.Key.ToString(CultureInfo.InvariantCulture)}: " + string.Join("; ", g.Select(Line))));

    /// <summary>The round summary's line for the carried findings, for the PR; null when there are none.</summary>
    public static string? SummarySection(IReadOnlyList<ReviewCarriedFinding> carried) =>
        Describe(carried) is { } text ? $"**Still open from earlier rounds** · {text}" : null;

    /// <summary>
    /// One carried finding: <c>F5 major, fix not verified (p=0.60)</c>. GitHub #66: a finding with no thread adds what the check found,
    /// <c>F3 minor, not fixed (p=0.87): still present at `abc1234` at `src/A.cs:42`</c>.
    /// </summary>
    public static string Line(ReviewCarriedFinding c) =>
        $"{c.Key} {c.Severity.ToString().ToLowerInvariant()}, {VerdictText(c.Verdict)}"
        + (c.Confidence is { } p ? $" (p={p.ToString("0.00", CultureInfo.InvariantCulture)})" : "")
        + (c.NotBlocking is { } why ? $", {why}" : "")
        // GitHub #384: the check's own detail already ends with what is left.
        + (c.Detail is { } detail ? $": {detail}"
            : c.Remaining is not { } left ? ""
            : (c.Verdict == FixVerifyVerdicts.Partly ? "" : ", partly fixed") + (left.Length > 0 ? $": {left}" : ""));

    private static string VerdictText(string? verdict) => verdict switch
    {
        FixVerifyVerdicts.NotFixed => "not fixed",
        FixVerifyVerdicts.Partly => "partly fixed",
        FixVerifyVerdicts.Exempted => "exempted by configuration, not fixed",
        FixVerifyVerdicts.Unverified => "fix not verified",
        FixVerifyVerdicts.Untouched => "fix not verified (its files are unchanged)",
        FixVerifyVerdicts.Fixed => "reopened after a fixed verdict",
        FixVerifyVerdicts.Outdated => "still open after an outdated verdict",
        null => "no fix check this round",
        _ => verdict,
    };

    private static bool Shown(ReviewFinding f) =>
        f.Placement is ReviewPlacementNames.Inline or ReviewPlacementNames.Summary || (f.Placement is null && f.Posted);

    private static string NotBlocking(ReviewFinding f, int round, ReviewPolicySettings policy)
    {
        if (ReviewRoundsPolicy.IsOutOfDiffAdvice(f))
            return ReviewFindingPlacementView.OutsideAdviceReason(f, policy);
        if (ReviewRoundsPolicy.IsHumanGate(f))
            return ReviewFindingPlacementView.HumanGateReason;
        if (ReviewOutOfDiff.WaitsForPerson(f))
            return ReviewOutOfDiff.GateReason;
        var (bar, score, carried) = ReviewRoundsPolicy.HeldTo(f, round, policy);
        if (!ReviewRoundsPolicy.AboveBar(f.Severity, score, bypass: false, bar))
            return carried ? $"below round {f.RoundRaised.ToString(CultureInfo.InvariantCulture)}'s bar"
                : $"below round {round.ToString(CultureInfo.InvariantCulture)}'s bar (Rounds:CarryForward currentRound)";
        // GitHub #155 follow-up: shown on its facts score, but the row's FactsBlock rule keeps it from blocking.
        if (ReviewRoundsPolicy.FactsBlockHold(f, round, policy) is { } held)
            return $"advice, {held}";
        return "advice, below the approval bar";
    }
}
