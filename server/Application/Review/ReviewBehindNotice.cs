using Antiphon.Server.Application.Core;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #277: the texts of the "review is behind" PR comment (which names why no round starts by itself, when the trigger policy
/// says) and of its edit once the next round starts.
/// </summary>
public static class ReviewBehindNotice
{
    /// <summary>Why no round starts by itself when the poller's debounced round for the head failed (CARD-2479).</summary>
    public const string RoundFailed = "the automatic round for these commits did not start";

    public static string GateAdvice(bool offersRound) => offersRound
        ? "Choose Another round at the gate to review them."
        : "Open the gate to see the available decisions.";

    public static string Status(string? refusal, string? gateAdvice) =>
        ReviewPause.StatusDescriptionOf(refusal, gateAdvice)
        ?? (gateAdvice is null ? ReviewService.BehindDescription : $"New commits since the review. {gateAdvice}");

    /// <summary>Keep the short head even when the host cannot count commits since the last review.</summary>
    public static string Comment(string head, string? refusal, int? commits = null, string? gateAdvice = null)
    {
        var changes = commits switch
        {
            1 => "1 new commit since the last review",
            > 1 => $"{commits} new commits since the last review",
            _ => "New commits since the review",
        };
        var summary = $"**Antiphon review is behind**\n\n{changes} (`{ReviewIntake.Short(head)}`)";
        if (gateAdvice is not null)
        {
            var why = refusal is null ? "" : $" No round starts by itself: {refusal.TrimEnd('.')}.";
            return $"{summary}.{why} {gateAdvice}";
        }
        return refusal is null
            ? $"{summary}; comment `/antiphon recheck` to review them."
            : $"{summary}. No round starts by itself: {refusal.TrimEnd('.')}. Comment `/antiphon recheck` to review them.";
    }

    /// <summary>The notice once the next round started: struck through, with the round that reviews the new commits.</summary>
    public static string CaughtUp(int round, string head) =>
        $"~~**Antiphon review is behind**~~\n\nRound {round} is reviewing the new commits (`{ReviewIntake.Short(head)}`); no recheck is needed.";

    /// <summary>
    /// Why a push decision did not start a round: its reason (which names the deciding scope) and a manual update mode. A skip or a
    /// pause (CARD-2540) is its own reason: the update mode it forces says nothing more.
    /// </summary>
    public static string Refusal(ReviewTriggerOutcome outcome) =>
        outcome.Effective.Updates is { } updates && updates != ReviewUpdateMode.Auto && !outcome.Reason.StartsWith("Review skipped", StringComparison.Ordinal)
            && !outcome.Reason.StartsWith(ReviewPause.DescribedAs, StringComparison.Ordinal)
            ? $"{outcome.Reason}; updates: {updates}"
            : outcome.Reason;

    /// <summary>Why active trigger overrides on the PR held a debounced round; each reason is posted inert (CARD-2540 review D-1).</summary>
    public static string Overrides(IReadOnlyList<ReviewTriggerOverride> overrides) =>
        "a trigger override on this PR holds automatic rounds ("
        + string.Join("; ", overrides.Select(o => $"{string.Join(", ", o.Fields)} by {o.Actor}{(o.Reason.Length > 0 ? $": {ReviewPause.Inert(o.Reason)}" : "")}"))
        + ")";
}
