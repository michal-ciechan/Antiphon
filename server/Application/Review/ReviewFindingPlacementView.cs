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
        ReviewVerification? verification = null, bool proxied = false)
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
            Summary => SummaryReason(finding, bar, policy, verification),
            _ => InlineReason(finding, bar, applied, proxied),
        };
        if (placement is Inline or Summary && !finding.Posted)
            reason += " Kept in Antiphon, not posted to the code host (a dry run, or the host takes no reviews).";
        return new(placement, reason, applied);
    }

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

    private static string SummaryReason(ReviewFinding f, ReviewRoundBarSettings? bar, ReviewPolicySettings? policy, ReviewVerification? verification)
    {
        var round = f.RoundRaised;
        if (bar is not null && f.Severity == ReviewSeverity.Nit && !f.BypassesRoundBar && !bar.NitsInline)
            return $"A nit that cleared round {round}'s bar; the round lists nits in the summary (nitsInline: false).";
        if (policy is not null && verification is { Facts: not null, Worth: { } worth } && worth < policy.WorthSummaryBelow
            && f.Severity < ReviewSeverity.Major && !f.BypassesRoundBar)
            return $"Cleared round {round}'s bar, but the verifier rated it worth {Number(worth)}, below {Number(policy.WorthSummaryBelow)}: listed in the summary only.";
        return $"Cleared round {round}'s bar, but its line is not in the diff (or analyzer findings are set to the summary) and no proxy line took it: listed in the summary only.";
    }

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
