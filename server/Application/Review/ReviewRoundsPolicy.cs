using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review;

/// <summary>Where a new finding goes when it is published (design 4.9).</summary>
public enum ReviewPlacement
{
    /// <summary>Clears the round's bar: an inline comment in the PR review.</summary>
    Inline,

    /// <summary>Clears the bar but is listed in the summary comment only: a round-1 nit, or a line outside the diff.</summary>
    SummaryOnly,

    /// <summary>Below the bar: stored, not posted.</summary>
    BelowBar,
}

/// <summary>GitHub #155: the placement names a finding records and an eval expectation states.</summary>
public static class ReviewPlacementNames
{
    public const string Inline = "inline";
    public const string Summary = "summary";
    public const string BelowBar = ReviewOpenFindingCounts.BelowBarPlacement;

    /// <summary>An eval expectation only: inline or in the summary.</summary>
    public const string Posted = "posted";

    public static readonly IReadOnlyList<string> Expectable = [Inline, Summary, Posted, BelowBar];

    public static string Name(ReviewPlacement placement) => placement switch
    {
        ReviewPlacement.Inline => Inline,
        ReviewPlacement.SummaryOnly => Summary,
        _ => BelowBar,
    };

    /// <summary>True when <paramref name="actual"/> (a recorded placement) satisfies <paramref name="expected"/>.</summary>
    public static bool Satisfies(string? actual, string expected) =>
        expected == Posted ? actual is Inline or Summary : string.Equals(actual, expected, StringComparison.Ordinal);
}

/// <summary>
/// The rounds policy (design 5) as pure rules: the posting bar per round, bypass categories (D-35),
/// what blocks a clean round, and the route after a round. Defaults come from
/// <see cref="ReviewPolicySettings"/> until <c>policy.yaml</c> is read.
/// </summary>
public static class ReviewRoundsPolicy
{
    public const string RouteFindings = "findings";
    public const string RouteClean = "clean";
    public const string RouteBotRoundLimit = "bot-round-limit";

    /// <summary>Statuses a finding is still open in: it can block a round.</summary>
    public static readonly IReadOnlyList<ReviewFindingStatus> OpenStatuses =
        [ReviewFindingStatus.Open, ReviewFindingStatus.WillFix, ReviewFindingStatus.Disputed];

    /// <summary>The verifier needs reply history to select claims. Settled findings still never block a round.</summary>
    internal static readonly IReadOnlyList<ReviewFindingStatus> FixCheckStatuses =
        [.. OpenStatuses, ReviewFindingStatus.Fixed, ReviewFindingStatus.Accepted, ReviewFindingStatus.Deferred];

    /// <summary>
    /// GitHub #267: the flag on a major the verifier rated below <see cref="ReviewPolicySettings.WorthAdviceBelow"/> when it was
    /// raised: advice, never blocking (<see cref="IsBlocking"/>), and counted apart from the run's open findings.
    /// </summary>
    public const string WorthAdviceFlag = ReviewOpenFindingCounts.WorthAdviceFlag;

    /// <summary>GitHub #267: the finding carries <see cref="WorthAdviceFlag"/>.</summary>
    public static bool IsWorthAdvice(ReviewFinding finding) => finding.Flags.Contains(WorthAdviceFlag, StringComparer.Ordinal);

    /// <summary>GitHub #348: the original line was outside the PR diff and the verifier did not justify a thread.</summary>
    internal static bool IsOutOfDiffAdvice(ReviewFinding finding) =>
        finding.Flags.Contains(ReviewOpenFindingCounts.OutOfDiffAdviceFlag, StringComparer.Ordinal);

    /// <summary>
    /// GitHub #266 point 5: the flag the fix check sets, with <see cref="ReviewFixVerifySettings.OutdatedLeanAdvice"/>, on an open
    /// finding whose flagged line is gone and whose check leaned outdated below the bar: advice, never blocking (<see cref="IsBlocking"/>).
    /// </summary>
    public const string OutdatedLeanFlag = "outdated-lean";

    /// <summary>GitHub #266 point 5: the finding carries <see cref="OutdatedLeanFlag"/>.</summary>
    public static bool IsOutdatedLean(ReviewFinding finding) => finding.Flags.Contains(OutdatedLeanFlag, StringComparer.Ordinal);

    /// <summary>
    /// GitHub #365: the flag the regex-checks step sets on a finding of a <c>kind: regex</c> check with <c>requiresHuman: true</c>. Such a
    /// finding asks for a person, not a fix: it never blocks (<see cref="IsBlocking"/>), whatever its severity, so the run goes to the
    /// human gate instead of waiting in await-fixes, and needs-human-approval names its check.
    /// </summary>
    public const string HumanGateFlag = "human-gate";

    /// <summary>GitHub #365: the finding carries <see cref="HumanGateFlag"/>.</summary>
    public static bool IsHumanGate(ReviewFinding finding) => finding.Flags.Contains(HumanGateFlag, StringComparer.Ordinal);

    /// <summary>
    /// GitHub #146: a person marked the finding <c>Fixed</c> and nothing has confirmed it since: its status is <c>Fixed</c>, its
    /// latest <c>Fixed</c> event is a person's (not <see cref="Execution.ReviewWalk.BotLogin"/>'s), and no bot <c>Fixed</c>
    /// event came at or after it. Finding sync only replies on a person's <c>Fixed</c> and leaves the thread open, so such a
    /// finding is a candidate for the next fix check, the finish check, and the thread-sync outdated rule; a bot <c>Fixed</c>
    /// from any of them resolves the thread. Findings imported from other reviewers are never claims.
    /// </summary>
    public static bool IsClaimedFixed(ReviewFinding finding)
    {
        if (finding.Status != ReviewFindingStatus.Fixed || finding.Flags.Contains(ReviewThreadSync.ExternalFlag, StringComparer.OrdinalIgnoreCase))
            return false;
        var claim = ClaimedFixedEvent(finding);
        // GitHub #320: a person's Confirm fixed after reading an unconfirmed verdict settles it; it is not a claim to check again.
        return claim is not null && !ReviewFixConfirmation.IsConfirmation(claim) && !finding.Events.Any(e => e.Action == ReviewFindingAction.Fixed
            && e.ActorLogin == Execution.ReviewWalk.BotLogin && e.CreatedAt >= claim.CreatedAt);
    }

    /// <summary>
    /// GitHub #146: the person's latest <c>Fixed</c> response on the finding, or null. A thread reply imported from the code host
    /// (GitHub #64; its text ends with the comment marker) is not a response: it only moves an open finding to <c>WillFix</c>.
    /// </summary>
    public static ReviewFindingEvent? ClaimedFixedEvent(ReviewFinding finding) =>
        finding.Events.Where(e => e.Action == ReviewFindingAction.Fixed && e.ActorLogin != Execution.ReviewWalk.BotLogin && !Imported(e))
            .OrderBy(e => e.CreatedAt).LastOrDefault();

    private static bool Imported(ReviewFindingEvent e) =>
        e.Text is { } text && text.EndsWith(')') && text.Contains("\n\n(code host comment ", StringComparison.Ordinal);

    /// <summary>GitHub #146: who claimed the fix, for a reply: the claim's display name or login, else "the author".</summary>
    public static string ClaimedBy(ReviewFinding finding) =>
        ClaimedFixedEvent(finding) is { } claim ? claim.ActorDisplayName ?? claim.ActorLogin : "the author";

    /// <summary>The bar of the last <c>rounds.post</c> row at or before <paramref name="round"/>; the first row before it.</summary>
    public static ReviewRoundBarSettings BarFor(ReviewPolicySettings policy, int round)
    {
        var rows = policy.EffectivePost;
        return rows.LastOrDefault(r => r.Round <= round) ?? rows[0];
    }

    public static ReviewSeverity MinSeverity(ReviewRoundBarSettings bar) =>
        Enum.TryParse<ReviewSeverity>(bar.MinSeverity, ignoreCase: true, out var severity) ? severity : ReviewSeverity.Nit;

    /// <summary>True when any flag is a bypass category.</summary>
    public static bool IsBypass(IEnumerable<string> flags, ReviewPolicySettings policy) =>
        flags.Any(f => policy.EffectiveBypassCategories.Contains(f, StringComparer.OrdinalIgnoreCase));

    /// <summary>Clears the round's bar: a bypass finding always does (D-35).</summary>
    public static bool AboveBar(ReviewSeverity severity, double confidence, bool bypass, ReviewRoundBarSettings bar) =>
        bypass || (severity >= MinSeverity(bar) && confidence >= bar.MinConfidence);

    /// <summary>
    /// GitHub #155: the score the round's bar compares and which one it is (<c>reviewer</c> or <c>facts</c>), by the row's
    /// <see cref="ReviewRoundBarSettings.PlacementScore"/>: the reviewer's confidence, the verifier's facts score (0 when the
    /// verifier did not score it), the higher of the two (the reviewer's on a tie), or facts when the verifier scored it.
    /// An unknown value reads as <c>reviewer</c> (startup refuses it).
    /// </summary>
    public static (double Score, string By) PlacementScore(ReviewRoundBarSettings bar, double reviewer, double? facts) =>
        ReviewPlacementScore.Parse(bar.PlacementScore) switch
        {
            ReviewPlacementScore.Facts => (facts ?? 0, ReviewPlacementScore.Facts),
            ReviewPlacementScore.Max when facts > reviewer => (facts.Value, ReviewPlacementScore.Facts),
            ReviewPlacementScore.FactsWhenVerified when facts is { } verified => (verified, ReviewPlacementScore.Facts),
            _ => (reviewer, ReviewPlacementScore.Reviewer),
        };

    /// <summary>GitHub #155: the score a stored finding is held to in <paramref name="bar"/>'s round.</summary>
    public static double PlacementScore(ReviewRoundBarSettings bar, ReviewFinding finding) =>
        PlacementScore(bar, finding.Confidence, finding.VerifierFacts).Score;

    /// <summary>
    /// GitHub #200: whether <paramref name="finding"/>, raised in an earlier round than <paramref name="round"/>, is held to the bar of
    /// the round that raised it (<c>Rounds:CarryForward raisedRound</c>, the default). Findings imported from other reviewers were
    /// never placed by a round's bar and keep the current round's.
    /// </summary>
    public static bool CarriesRaisedBar(ReviewFinding finding, int round, ReviewPolicySettings policy) =>
        finding.RoundRaised < round && policy.EffectiveCarryForward == ReviewCarryForward.RaisedRound
        && !finding.Flags.Contains(ReviewThreadSync.ExternalFlag, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// GitHub #200: the bar an open finding is held to in <paramref name="round"/> and the score compared with it. A carried finding
    /// (<see cref="CarriesRaisedBar"/>) keeps its raised round's row and the score that row placed it on (<see cref="ReviewFinding.PlacedBy"/>,
    /// else the row's placement score); any other finding gets the current round's row and score (GitHub #155).
    /// </summary>
    public static (ReviewRoundBarSettings Bar, double Score, bool Carried) HeldTo(ReviewFinding finding, int round, ReviewPolicySettings policy)
    {
        var held = Held(finding, round, policy);
        return (held.Bar, held.Score, held.Carried);
    }

    /// <summary><see cref="HeldTo"/> and which score it is (<c>reviewer</c> or <c>facts</c>), for the FactsBlock rule.</summary>
    private static HeldBar Held(ReviewFinding finding, int round, ReviewPolicySettings policy)
    {
        if (!CarriesRaisedBar(finding, round, policy))
        {
            var current = BarFor(policy, round);
            var (score, by) = PlacementScore(current, finding.Confidence, finding.VerifierFacts);
            return new(current, score, by, false);
        }

        var raised = BarFor(policy, finding.RoundRaised);
        var (held, heldBy) = finding.PlacedBy switch
        {
            ReviewPlacementScore.Facts => (finding.VerifierFacts ?? 0, ReviewPlacementScore.Facts),
            ReviewPlacementScore.Reviewer => (finding.Confidence, ReviewPlacementScore.Reviewer),
            _ => PlacementScore(raised, finding.Confidence, finding.VerifierFacts),
        };
        return new(raised, held, heldBy, true);
    }

    private sealed record HeldBar(ReviewRoundBarSettings Bar, double Score, string By, bool Carried);

    /// <summary>
    /// Outside advice stays nonblocking across rounds (#348). Otherwise an open blocker (D-21) or bypass finding
    /// blocks, and any other open finding does when it clears its bar (<see cref="HeldTo"/>): this round's,
    /// or (GitHub #200, <c>Rounds:CarryForward raisedRound</c>) the bar of the earlier round that raised it, so a finding's blocking
    /// state does not flip because the round number rose. A carried finding publish placed below its round's bar (the nit cap) stays
    /// out. With <c>currentRound</c>, a round-1 nit left open is below the bar from round 2 on. The bar compares the row's placement
    /// score (GitHub #155); a finding placed on its facts score that the row's <c>FactsBlock</c> rule holds back
    /// (<see cref="FactsBlockHold"/>) does not block. GitHub #249: with <c>approval.blockAtLeast: none</c> (<see cref="NoFindingBlocks"/>)
    /// no open finding blocks, blockers and bypass findings included; they are advice, and the human gates still apply.
    /// </summary>
    public static bool IsBlocking(ReviewFinding finding, int round, ReviewPolicySettings policy)
    {
        if (!OpenStatuses.Contains(finding.Status) || NoFindingBlocks(policy) || IsOutOfDiffAdvice(finding) || IsHumanGate(finding)
            || ReviewOutOfDiff.WaitsForPerson(finding))
            return false;
        if (finding.Severity == ReviewSeverity.Blocker || finding.BypassesRoundBar)
            return true;
        // GitHub #267: a major the verifier rated below WorthAdviceBelow is advice, whatever bar it clears.
        if (IsWorthAdvice(finding))
            return false;
        // GitHub #266 point 5 (opt-in FixVerify:OutdatedLeanAdvice): the fix check leaned outdated, below the bar, on a gone line.
        if (IsOutdatedLean(finding))
            return false;
        var held = Held(finding, round, policy);
        if (held.Carried && finding.Placement == ReviewPlacementNames.BelowBar)
            return false;
        return AboveBar(finding.Severity, held.Score, bypass: false, held.Bar) && AboveApprovalBar(finding, held.Score, policy)
            && FactsHold(finding, held, policy) is null;
    }

    /// <summary>
    /// GitHub #155 follow-up: why the row's <see cref="ReviewRoundBarSettings.FactsBlock"/> rule keeps an open finding placed on the
    /// verifier's facts score from blocking although it clears its bar and the approval bar, for example <c>placed on facts 0.90, but
    /// worth 0.50 is below the blocking floor 0.60 (FactsBlock worthFloor)</c>. Facts answer "is it true", not "should it block". Null
    /// when the finding blocks or does not block for another reason, and when the rule does not apply: the row says <c>placement</c>
    /// (the default), the finding is a blocker or bypasses the bar, it was placed on the reviewer's confidence, or it has no stored worth
    /// score. Such a finding is still shown (inline or in the summary), as advice.
    /// </summary>
    public static string? FactsBlockHold(ReviewFinding finding, int round, ReviewPolicySettings policy)
    {
        if (!OpenStatuses.Contains(finding.Status) || finding.Severity == ReviewSeverity.Blocker || finding.BypassesRoundBar)
            return null;
        var held = Held(finding, round, policy);
        if (held.Carried && finding.Placement == ReviewPlacementNames.BelowBar)
            return null;
        return AboveBar(finding.Severity, held.Score, bypass: false, held.Bar) && AboveApprovalBar(finding, held.Score, policy)
            ? FactsHold(finding, held, policy)
            : null;
    }

    /// <summary>
    /// GitHub #155 follow-up: the open findings <see cref="FactsBlockHold"/> keeps from blocking, each as
    /// <c>F2 minor: placed on facts 0.90, but worth 0.50 is below the blocking floor 0.60 (FactsBlock worthFloor)</c>; empty when none.
    /// </summary>
    public static IReadOnlyList<string> FactsHeld(IEnumerable<ReviewFinding> findings, int round, ReviewPolicySettings policy) =>
        findings.Select(f => (Finding: f, Why: FactsBlockHold(f, round, policy)))
            .Where(h => h.Why is not null)
            .Select(h => $"{h.Finding.Key} {h.Finding.Severity.ToString().ToLowerInvariant()}: {h.Why}")
            .ToList();

    private static string? FactsHold(ReviewFinding finding, HeldBar held, ReviewPolicySettings policy)
    {
        if (held.By != ReviewPlacementScore.Facts || finding.VerifierWorth is not { } worth)
            return null;
        var bar = held.Bar;
        switch (ReviewFactsBlock.Parse(bar.FactsBlock))
        {
            case ReviewFactsBlock.WorthFloor when bar.FactsBlockWorthAtLeast is { } floor && worth < floor:
                return $"placed on facts {Number(held.Score)}, but worth {Number(worth)} is below the blocking floor {Number(floor)} (FactsBlock worthFloor)";
            case ReviewFactsBlock.MinFactsWorth:
                var least = Math.Min(held.Score, worth);
                var needed = Math.Max(bar.MinConfidence, policy.Approval?.BlockMinConfidence ?? 0);
                return least < needed
                    ? $"placed on facts {Number(held.Score)}, but min(facts, worth {Number(worth)}) {Number(least)} is below {Number(needed)} (FactsBlock minFactsWorth)"
                    : null;
            default:
                return null;
        }
    }

    private static string Number(double value) => value.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// GitHub #91: an open finding posted this round that does not block approval because it is below
    /// <c>Review:Policy:Approval</c>: advice the bot approves over. GitHub #200: a carried finding is measured against its own bar.
    /// </summary>
    public static bool IsAdvice(ReviewFinding finding, int round, ReviewPolicySettings policy)
    {
        // AboveBar cannot reconstruct the nit cap. Keep scoped advice that Publish hid out of the approval.
        if (finding.Placement == ReviewPlacementNames.BelowBar && IsOutOfDiffAdvice(finding))
            return false;
        var (bar, score, carried) = HeldTo(finding, round, policy);
        return OpenStatuses.Contains(finding.Status)
            && !(carried && finding.Placement == ReviewPlacementNames.BelowBar && !finding.BypassesRoundBar)
            && AboveBar(finding.Severity, score, finding.BypassesRoundBar, bar)
            && !IsBlocking(finding, round, policy);
    }

    /// <summary>GitHub #249: <c>approval.blockAtLeast: none</c>: no open finding blocks bot approval (the human gates still apply).</summary>
    public static bool NoFindingBlocks(ReviewPolicySettings policy) =>
        string.Equals(policy.Approval?.BlockAtLeast, ReviewRiskTiers.NoBlock, StringComparison.Ordinal);

    private static bool AboveApprovalBar(ReviewFinding finding, double score, ReviewPolicySettings policy)
    {
        if (policy.Approval is not { } approval)
            return true;
        if (NoFindingBlocks(policy))
            return false;
        var severityOk = approval.BlockAtLeast is not { } raw
            || !Enum.TryParse<ReviewSeverity>(raw, ignoreCase: true, out var least)
            || finding.Severity >= least;
        return severityOk && score >= (approval.BlockMinConfidence ?? 0);
    }

    /// <summary>
    /// Inline, summary-only or below the bar. A nit that clears the bar goes in the summary when the
    /// bar says <c>nitsInline: false</c>, and only <c>maxNits</c> of them are posted at all; a finding
    /// whose line is not in the diff cannot be an inline comment.
    /// </summary>
    public static ReviewPlacement Place(ReviewSeverity severity, double confidence, bool bypass, bool lineInDiff, ReviewRoundBarSettings bar,
        ref int nitsPosted)
    {
        if (!AboveBar(severity, confidence, bypass, bar))
            return ReviewPlacement.BelowBar;
        if (severity == ReviewSeverity.Nit && !bypass)
        {
            if (bar.MaxNits is { } max && nitsPosted >= max)
                return ReviewPlacement.BelowBar;
            nitsPosted++;
            if (!bar.NitsInline)
                return ReviewPlacement.SummaryOnly;
        }

        return lineInDiff ? ReviewPlacement.Inline : ReviewPlacement.SummaryOnly;
    }

    /// <summary>The route after a round (design 3.3 <c>route</c>): findings wait for fixes unless the bot-only limit is reached.</summary>
    public static string Route(int blocking, int botOnlyRounds, ReviewPolicySettings policy) =>
        blocking == 0 ? RouteClean
        : botOnlyRounds >= Math.Max(1, policy.HumanGateAfterBotOnlyRounds) ? RouteBotRoundLimit
        : RouteFindings;
}
