using System.Text.RegularExpressions;

namespace Antiphon.Server.Application.Review;

/// <summary>GitHub #352: what a comment addressed to the bot asks for.</summary>
public enum ReviewMentionIntentKind
{
    /// <summary>Start or rerun a review (the default for anything not matched below).</summary>
    RequestReview,

    /// <summary>"Can you approve this PR": never approves on request; says what approval depends on.</summary>
    RequestApproval,

    /// <summary>"Why haven't you approved?": the blocking reasons.</summary>
    WhyNotApproved,

    /// <summary>"Where is the review?": stage, round and the run link.</summary>
    Status,

    /// <summary>A question about one finding (<c>F3</c>).</summary>
    ExplainFinding,

    /// <summary>Thanks or an acknowledgement: no reply and no round.</summary>
    ThanksOrAck,
}

/// <summary>A classified mention: the intent and, for <see cref="ReviewMentionIntentKind.ExplainFinding"/>, the finding key.</summary>
public sealed record ReviewMentionIntent(ReviewMentionIntentKind Kind, string? FindingKey = null);

/// <summary>
/// GitHub #352: deterministic intent rules for the text of a comment that mentions the bot (the steer, without the mention). They
/// settle the common cases with no model call; anything else is a review request, which is what a mention did before (#351).
/// </summary>
public static partial class ReviewMentionIntents
{
    public static ReviewMentionIntent Classify(string? text)
    {
        var t = (text ?? "").Trim();
        if (t.Length == 0)
            return new(ReviewMentionIntentKind.RequestReview);
        var lower = t.ToLowerInvariant();
        if (Thanks().IsMatch(lower))
            return new(ReviewMentionIntentKind.ThanksOrAck);
        if (FindingKey().Match(t) is { Success: true } finding && !Approve().IsMatch(lower))
            return new(ReviewMentionIntentKind.ExplainFinding, finding.Value.ToUpperInvariant());
        if (Approve().IsMatch(lower))
            return Why().IsMatch(lower) ? new(ReviewMentionIntentKind.WhyNotApproved) : new(ReviewMentionIntentKind.RequestApproval);
        if (Status().IsMatch(lower))
            return new(ReviewMentionIntentKind.Status);
        return new(ReviewMentionIntentKind.RequestReview);
    }

    // The whole comment is thanks or a short acknowledgement ("thanks!", "ty", "cheers, will fix", "ok thanks").
    [GeneratedRegex(@"^(?:(?:ok(?:ay)?|great|cool|nice|perfect|awesome|got it)[\s,.!]*)?(?:thanks?(?:\s+you)?|thx|ty|cheers|much appreciated|lgtm)\b[^?]{0,40}$")]
    private static partial Regex Thanks();

    [GeneratedRegex(@"(?<![A-Za-z0-9])[Ff][0-9]{1,4}(?![A-Za-z0-9])")]
    private static partial Regex FindingKey();

    [GeneratedRegex(@"\b(?:approv\w*|lgtm|sign[\s-]?off|merge\s+it)\b")]
    private static partial Regex Approve();

    [GeneratedRegex(@"\b(?:why|what(?:'s| is)\s+(?:blocking|missing|left)|blocking|blocked)\b|(?:haven'?t|hasn'?t|not|didn'?t|won'?t|isn'?t)\b")]
    private static partial Regex Why();

    [GeneratedRegex(@"\b(?:status|progress|where\s+(?:is|are)|how\s+long|eta|still\s+(?:running|reviewing)|done\s+yet|finished)\b")]
    private static partial Regex Status();
}
