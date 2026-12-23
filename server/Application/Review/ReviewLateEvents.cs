using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #354: a start-capable event (opened, reopened, ready for review, labeled) handled after its PR closed. When the rules would
/// have started a review, the decision keeps the original event and says the PR merged (or closed) before review, how long after the
/// event it was handled and how long after the close, so trigger lag that cost a review is visible instead of a plain Closed ignore.
/// </summary>
public static class ReviewLateEvents
{
    public const string MergedBeforeReview = "Merged before review";
    public const string ClosedBeforeReview = "Closed before review";

    /// <summary>A PR merged within <see cref="TooFast"/> of the event: no reviewer could have acted on it whatever the lag.</summary>
    public const string MergedTooFast = "Merged too fast to review";

    public static readonly TimeSpan TooFast = TimeSpan.FromMinutes(2);

    public static bool StartCapable(ReviewTriggerEvent trigger) =>
        trigger is ReviewTriggerEvent.Opened or ReviewTriggerEvent.Reopened or ReviewTriggerEvent.ReadyForReview or ReviewTriggerEvent.Labeled;

    /// <summary>Whether a decision reason is one of these (for counting them).</summary>
    public static bool IsLate(string? reason) =>
        reason is not null && (reason.StartsWith(MergedBeforeReview, StringComparison.Ordinal)
            || reason.StartsWith(ClosedBeforeReview, StringComparison.Ordinal) || reason.StartsWith(MergedTooFast, StringComparison.Ordinal));

    /// <summary>The decision reason for an event handled at <paramref name="handledAt"/> after the PR closed at <paramref name="closedAt"/>.</summary>
    public static string Reason(ReviewTriggerEvent trigger, CodeHostPullRequestState state, DateTimeOffset? eventAt, DateTimeOffset? closedAt,
        DateTimeOffset handledAt)
    {
        var merged = state == CodeHostPullRequestState.Merged;
        var verb = merged ? "merged" : "closed";
        var label = merged
            ? eventAt is { } e && closedAt is { } c && c - e < TooFast ? MergedTooFast : MergedBeforeReview
            : ClosedBeforeReview;
        var facts = new List<string>();
        if (eventAt is { } at && closedAt is { } close && close >= at)
            facts.Add($"{verb} {Span(close - at)} after the {trigger} event");
        if (closedAt is { } closed && handledAt >= closed)
            facts.Add($"handled {Span(handledAt - closed)} after it {verb}");
        if (eventAt is { } sent && handledAt >= sent)
            facts.Add($"{Span(handledAt - sent)} after the event");
        var detail = facts.Count == 0 ? $"the PR {verb} before this {trigger} event was handled" : string.Join(", ", facts);
        return $"{label}: {detail}; it would have started a review";
    }

    private static string Span(TimeSpan span) =>
        span.TotalMinutes < 1 ? $"{Math.Max(0, (int)span.TotalSeconds)} s"
        : span.TotalHours < 2 ? $"{(int)Math.Round(span.TotalMinutes)} min"
        : $"{span.TotalHours:0.#} h";
}
