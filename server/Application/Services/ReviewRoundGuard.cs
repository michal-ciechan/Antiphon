using System.Globalization;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-1647 item 1, refused at create by CARD-2152 (CARD-1635 item 4).
/// docs/orchestration-loop.md#review-rounds caps a Review at three rounds per subject. The server
/// cannot tell which subject a new Review reviews. A brief that declares round 4 or later, or an
/// undeclared Review on a card that already has three Succeeded Reviews, is refused at dispatch
/// with 409 <see cref="Code"/> unless the goal carries its own
/// <c>operator-decision: review-round-limit</c> line. That line admits the create and keeps the
/// warning. A fault in the count query still creates the Review unchecked (CARD-1647 D-1).
/// </summary>
public static partial class ReviewRoundGuard
{
    public const string Code = "review_round_limit";
    public const int MaxRounds = 3;
    /// <summary>The whole-line operator grant that admits one over-limit Review.</summary>
    public const string DecisionToken = "review-round-limit";
    /// <summary>The SQL comment on the guard's card query, so a test can fault exactly that query.</summary>
    public const string QueryTag = ReviewRoundQuery.Tag;

    // CARD-1676: briefs write "REVIEW ROUND 2 OF 3 (...)", "Review round 2 (diff-only)" and "Round 2 of 3"
    // as well as "round: 2 of 3", so the colon is optional and the label may follow "REVIEW ". ASCII digits
    // only (.NET \d matches every Unicode Nd digit, which int.Parse rejects) and no newline between the label
    // and its number: "round:" or "Round" then "7" on the next line is not round 7.
    [GeneratedRegex(@"(?:^[ \t]*|\breview[ \t]+)round[ \t]*:?[ \t]*([0-9]{1,4})\b", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex DeclaredRoundLine();

    // The grant is one whole line: optional horizontal whitespace, the literal label, optional
    // horizontal whitespace, then DecisionToken and nothing else. Case-sensitive, so a different
    // case, the underscore code, a trailing word, or the same words mid-sentence do not match.
    // operator-decision:review-round-limit matches because the space after the colon is optional.
    // Multiline $ matches before LF, so a CRLF line needs the optional CR or the CR stays unmatched.
    [GeneratedRegex(@"^[ \t]*operator-decision:[ \t]*review-round-limit[ \t]*\r?$", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex DecisionLine();

    /// <summary>
    /// The first <c>round N</c> or <c>round: N</c> (any case, optionally <c>of 3</c>) at the start of a line or
    /// after <c>REVIEW </c>, as review-rounds briefs write it. A round that does not parse declares nothing, so
    /// the count rule applies; the guard never throws on brief text.
    /// </summary>
    public static int? DeclaredRound(string goal) =>
        DeclaredRoundLine().Match(goal) is { Success: true } match
            && int.TryParse(match.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var round)
            ? round : null;

    /// <summary>
    /// True when <paramref name="goal"/> has the operator decision as its own line.
    /// </summary>
    public static bool HasDecisionToken(string goal) => DecisionLine().IsMatch(goal);

    public static string? Evaluate(string? cardIdentifier, string goal, IReadOnlyList<string> completedReviewShortIds)
    {
        const string stop = "Do not dispatch another Review; re-slice with a fail-closed or subtractive repair "
            + "and land that slice, or ask the operator (docs/orchestration-loop.md#review-rounds) (next: decide).";
        if (DeclaredRound(goal) is { } declared)
            return declared > MaxRounds ? $"{Code}: this Review brief declares round {declared}. {stop}" : null;
        if (completedReviewShortIds.Count < MaxRounds)
            return null;
        return $"{Code}: {cardIdentifier ?? "this card"} already has {completedReviewShortIds.Count} completed Review tasks "
            + $"({string.Join(", ", completedReviewShortIds)}) and this brief declares no round. If they reviewed this subject "
            + $"this is round {completedReviewShortIds.Count + 1}. {stop}";
    }

    public static async Task<string?> EvaluateAsync(
        IReviewRoundReader reviews, Guid? cardId, string? cardIdentifier, string goal, CancellationToken ct)
    {
        if (cardId is not Guid card)
            return null;
        var completed = await reviews.CompletedReviewIdsAsync(card, ct);
        return Evaluate(cardIdentifier, goal, completed.Select(DelegationReportFormatter.Short).ToList());
    }
}
