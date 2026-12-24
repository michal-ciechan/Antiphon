using System.Globalization;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #167: the posting bar of the round a finding was placed in (<c>rounds.post</c>'s row at or before that round, from the
/// run's stamped policy, else the instance policy), and the score the bar compared.
/// </summary>
/// <param name="Round">The round the finding was raised and placed in.</param>
/// <param name="Row">The <c>rounds.post</c> row that applied to it.</param>
/// <param name="Score">The score compared with <paramref name="MinConfidence"/>.</param>
/// <param name="ScoredBy"><c>reviewer</c> or <c>facts</c>: the recorded one, else the one the row's placement score picks.</param>
public sealed record ReviewRoundBarDto(int Round, int Row, string MinSeverity, double MinConfidence, string PlacementScore,
    bool NitsInline, int? MaxNits, double Score, string ScoredBy);

/// <summary>One finding's placement as the API names it, why, and the bar applied.</summary>
public sealed record ReviewFindingPlacement(string Placement, string Reason, ReviewRoundBarDto? RoundBar);

/// <summary>
/// GitHub #167: where publish put a finding, read from what GitHub #155 stores on it (<see cref="ReviewFinding.Placement"/>,
/// <see cref="ReviewFinding.PlacedBy"/>, <see cref="ReviewFinding.VerifierFacts"/>), with no second store. The names are
/// <c>inline</c>, <c>summary</c>, <c>belowBar</c> and <c>notPosted</c> (publish has not placed it: no publish since it was
/// raised, or another reviewer's thread imported from the code host). A finding posted before placements were recorded is
/// read from its thread: inline when it has a code-host comment, else the summary. The reason names the bar's rule that
/// decided it; the round bar is left out when no policy is given.
/// </summary>
public static class ReviewFindingPlacementView
{
    public const string Inline = "inline";
    public const string Summary = "summary";
    public const string BelowBar = "belowBar";
    public const string NotPosted = "notPosted";

    public static ReviewFindingPlacement Describe(ReviewFinding finding, ReviewPolicySettings? policy,
        ReviewVerification? verification = null, bool proxied = false, bool noDiff = false)
    {
        var bar = policy is null ? null : ReviewRoundsPolicy.BarFor(policy, finding.RoundRaised);
        ReviewRoundBarDto? applied = null;
        if (bar is not null)
        {
            var (score, by) = finding.PlacedBy switch
            {
                ReviewPlacementScore.Facts => (finding.VerifierFacts ?? 0, ReviewPlacementScore.Facts),
                ReviewPlacementScore.Reviewer => (finding.Confidence, ReviewPlacementScore.Reviewer),
                _ => ReviewRoundsPolicy.PlacementScore(bar, finding.Confidence, finding.VerifierFacts),
            };
            applied = new ReviewRoundBarDto(finding.RoundRaised, bar.Round, bar.MinSeverity, bar.MinConfidence, bar.PlacementScore,
                bar.NitsInline, bar.MaxNits, score, by);
        }

        if (finding.Flags.Contains(ReviewThreadSync.ExternalFlag, StringComparer.OrdinalIgnoreCase))
            return new(NotPosted, "Another reviewer's thread, imported from the code host; publish did not place it.", applied);

        var placement = finding.Placement switch
        {
            ReviewPlacementNames.Inline => Inline,
            ReviewPlacementNames.Summary => Summary,
            ReviewPlacementNames.BelowBar => BelowBar,
            _ when finding.Posted => finding.ExternalCommentId is not null ? Inline : Summary,
            _ => NotPosted,
        };
        var reason = placement switch
        {
            NotPosted => "Publish has not placed it: no publish ran after it was raised.",
            _ when finding.Placement is null =>
                $"Posted before placements were recorded; read from its thread ({(placement == Inline ? "a code-host comment" : "no comment of its own")}).",
            BelowBar => BelowBarReason(finding, bar, applied),
            Summary => SummaryReason(finding, bar, policy, verification, noDiff),
            _ => InlineReason(finding, bar, applied, proxied) + AdviceReason(finding, policy, verification, proxied),
        };
        if (placement is Inline or Summary && !finding.Posted)
            reason += " Kept in Antiphon, not posted to the code host (a dry run, or the host takes no reviews).";
        // GitHub #155 follow-up: shown on its facts score, but its round row's FactsBlock rule keeps it from blocking.
        if (placement is Inline or Summary && policy is not null && !ReviewRoundsPolicy.IsOutOfDiffAdvice(finding)
            && ReviewRoundsPolicy.FactsBlockHold(finding, finding.RoundRaised, policy) is { } held)
            reason += $" Shown as advice, not blocking: {held}.";
        if (placement is Inline or Summary && ReviewRoundsPolicy.IsHumanGate(finding))
            reason += $" Not blocking: {HumanGateReason}.";
        if (placement is Inline && ReviewRoundsPolicy.IsOutOfDiffAdvice(finding))
            reason += " Shown as advice, not blocking: it is outside this PR's diff (OutOfDiffFindings).";
        if (placement is Inline or Summary && ReviewOutOfDiff.WaitsForPerson(finding))
            reason += $" Not blocking: {ReviewOutOfDiff.GateReason}.";
        return new(placement, reason, applied);
    }

    /// <summary>GitHub #365: why a finding of a regex check that requires a human does not block.</summary>
    internal const string HumanGateReason = "its regex check requires a human, so a person decides it at the human gate instead of waiting for a fix";

    private static string BelowBarReason(ReviewFinding f, ReviewRoundBarSettings? bar, ReviewRoundBarDto? applied)
    {
        if (bar is null || applied is null)
            return $"Below round {f.RoundRaised}'s posting bar: stored, not posted.";
        var round = f.RoundRaised;
        if (f.Severity < ReviewRoundsPolicy.MinSeverity(bar))
            return $"{Name(f.Severity)} is below round {round}'s minimum severity {bar.MinSeverity}: stored, not posted.";
        if (applied.Score < bar.MinConfidence)
            return $"The {ScoreName(applied.ScoredBy)} {Number(applied.Score)} is below round {round}'s minimum {Number(bar.MinConfidence)}: stored, not posted.";
        if (f.Severity == ReviewSeverity.Nit && bar.MaxNits is { } max)
            return $"A nit over round {round}'s cap of {max} posted nits: stored, not posted.";
        return $"Below round {round}'s posting bar: stored, not posted.";
    }

    /// <summary>GitHub #193: why a finding that cleared its round's bar is listed in the summary only, checked in this order.</summary>
    private enum SummaryCause { Nit, Worth, Analyzer, OutsideDiff }

    private static (SummaryCause Cause, double Worth) CauseOf(ReviewFinding f, ReviewRoundBarSettings? bar, ReviewPolicySettings? policy,
        ReviewVerification? verification)
    {
        if (bar is not null && f.Severity == ReviewSeverity.Nit && !f.BypassesRoundBar && !bar.NitsInline)
            return (SummaryCause.Nit, 0);
        if (WorthDemoted(f, policy, verification) is { } worth)
            return (SummaryCause.Worth, worth.Worth);
        // GitHub #80: SARIF findings carry the static-analysis flag and are only kept on diff lines, so with Sarif:Placement
        // summary that, not the diff, is why one is in the summary.
        if (string.Equals(policy?.Sarif?.Placement, "summary", StringComparison.OrdinalIgnoreCase)
            && f.Flags.Contains(ReviewSarif.Group, StringComparer.OrdinalIgnoreCase))
            return (SummaryCause.Analyzer, 0);
        return (SummaryCause.OutsideDiff, 0);
    }

    /// <summary>
    /// The verifier's worth score and the threshold it fell below when the worth rule demotes the finding: a verified minor or nit
    /// outside the bypass categories rated below <see cref="ReviewPolicySettings.WorthSummaryBelow"/> (GitHub #108), or a verified
    /// major below the opt-in <see cref="ReviewPolicySettings.WorthAdviceBelow"/> (GitHub #267). Null when it does not.
    /// </summary>
    internal static (double Worth, double Below)? WorthDemoted(ReviewFinding f, ReviewPolicySettings? policy, ReviewVerification? verification)
    {
        if (policy is null || verification is not { Facts: not null, Worth: { } worth } || f.BypassesRoundBar)
            return null;
        if (f.Severity < ReviewSeverity.Major && worth < policy.WorthSummaryBelow)
            return (worth, policy.WorthSummaryBelow);
        if (f.Severity == ReviewSeverity.Major && policy.WorthAdviceBelow is { } floor && worth < floor)
            return (worth, floor);
        return null;
    }

    // GitHub #348: explain the stored verdict even when publish had no assessment. Never quote the model as policy.
    internal static string OutsideAdviceReason(ReviewFinding f, ReviewPolicySettings? policy, ReviewVerification? verification = null,
        bool noDiff = false)
    {
        var location = noDiff ? "The code host gave no diff for this file" : "Outside this PR's diff";
        var worth = verification?.Worth ?? f.VerifierWorth;
        var facts = verification?.Facts ?? f.VerifierFacts;
        var reason = worth is { } score && score < policy?.WorthSummaryBelow ? $"low worth {Number(score)}"
            // GitHub #381: the verifier did link it to the change; the policy makes it advice.
            : worth is not null && policy is not null && facts > (policy.FactsDropBelow ?? policy.VerifyDropBelow)
                && ReviewOutOfDiff.Mode(policy) is not ReviewOutOfDiff.Block and var mode
                ? $"such a finding does not block here (OutOfDiffFindings {mode})"
            : "insufficient evidence for a thread";
        return $"{location} — {reason}. Listed as advice only.";
    }

    private static string SummaryReason(ReviewFinding f, ReviewRoundBarSettings? bar, ReviewPolicySettings? policy, ReviewVerification? verification,
        bool noDiff = false)
    {
        if (ReviewRoundsPolicy.IsOutOfDiffAdvice(f))
            return OutsideAdviceReason(f, policy, verification, noDiff);
        var round = f.RoundRaised;
        var (cause, worth) = CauseOf(f, bar, policy, verification);
        return cause switch
        {
            SummaryCause.Nit => $"A nit that cleared round {round}'s bar; the round lists nits in the summary (nitsInline: false).",
            SummaryCause.Worth =>
                $"Cleared round {round}'s bar, but the verifier rated it worth {Number(worth)}, below {Number(Below(f, policy, verification))}: listed in the summary only"
                + (f.Severity == ReviewSeverity.Major ? ", as advice that does not block (WorthAdviceBelow)." : "."),
            SummaryCause.Analyzer =>
                $"Cleared round {round}'s bar, but analyzer findings are set to the summary (Sarif:Placement summary): listed in the summary only.",
            // GitHub #296: a changed file the code host gave no diff text for is not "outside the diff".
            _ when noDiff => $"Cleared round {round}'s bar, but the code host gave no diff for this file, so its line could not be placed: listed in the summary only.",
            _ => $"Cleared round {round}'s bar, but its line is not in the diff and no proxy line took it: listed in the summary only.",
        };
    }

    /// <summary>
    /// GitHub #193: the reason a summary-only finding is not inline, worded for the PR author: the same rule
    /// <see cref="Describe"/> names on the run page. <paramref name="location"/> is the finding's <c>path:line</c> as the summary
    /// shows it (already escaped for the summary's mode).
    /// </summary>
    internal static string NotInlineReason(ReviewFinding f, ReviewPolicySettings? policy, ReviewVerification? verification, string location,
        bool noDiff = false)
    {
        if (ReviewRoundsPolicy.IsOutOfDiffAdvice(f))
            return OutsideAdviceReason(f, policy, verification, noDiff);
        var bar = policy is null ? null : ReviewRoundsPolicy.BarFor(policy, f.RoundRaised);
        var (cause, worth) = CauseOf(f, bar, policy, verification);
        return cause switch
        {
            SummaryCause.Nit => "this round lists nits in the summary",
            SummaryCause.Worth => $"the verifier rated it worth {Number(worth)}, below {Number(Below(f, policy, verification))}",
            SummaryCause.Analyzer => "analyzer findings are listed in the summary",
            _ when noDiff => $"the code host gave no diff for {location}'s file",
            _ => $"{location} is outside this PR's diff",
        };
    }

    /// <summary>
    /// GitHub #193: the note an in-diff finding the worth rule demoted carries when <see cref="ReviewPolicySettings.WorthDemotedInline"/>
    /// posts it inline as advice instead of in the summary only; null when the finding is not such advice.
    /// </summary>
    internal static string? AdviceNote(ReviewFinding f, ReviewPolicySettings policy, ReviewVerification? verification) =>
        policy.WorthDemotedInline && WorthDemoted(f, policy, verification) is { } worth
            ? $"Advice: the verifier rated it worth {Number(worth.Worth)}, below {Number(worth.Below)}."
            : null;

    private static string AdviceReason(ReviewFinding f, ReviewPolicySettings? policy, ReviewVerification? verification, bool proxied) =>
        !proxied && policy is not null && AdviceNote(f, policy, verification) is not null
            ? $" Posted as advice: the verifier rated it worth {Number(verification!.Worth!.Value)}, below {Number(Below(f, policy, verification))} (WorthDemotedInline)."
            : "";

    private static double Below(ReviewFinding f, ReviewPolicySettings? policy, ReviewVerification? verification) =>
        WorthDemoted(f, policy, verification)?.Below ?? policy?.WorthSummaryBelow ?? 0;

    private static string InlineReason(ReviewFinding f, ReviewRoundBarSettings? bar, ReviewRoundBarDto? applied, bool proxied)
    {
        var where = proxied ? "posted as a thread on a proxy diff line (its own line is not in the diff)" : "its line is in the diff";
        if (f.BypassesRoundBar)
            return $"Bypasses the round bar ({string.Join(", ", f.Flags)}); {where}.";
        if (f.Severity == ReviewSeverity.Blocker && bar is null)
            return $"A blocker; {where}.";
        if (bar is null || applied is null)
            return $"Cleared round {f.RoundRaised}'s bar; {where}.";
        return $"Cleared round {f.RoundRaised}'s bar ({Name(f.Severity)} at least {bar.MinSeverity}, {ScoreName(applied.ScoredBy)} {Number(applied.Score)} at least {Number(bar.MinConfidence)}); {where}.";
    }

    private static string ScoreName(string by) =>
        by == ReviewPlacementScore.Facts ? "verifier's facts score" : "reviewer's confidence";

    private static string Name(ReviewSeverity severity) => severity.ToString().ToLowerInvariant();

    private static string Number(double value) => value.ToString("0.00", CultureInfo.InvariantCulture);
}
