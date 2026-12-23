using System.Text;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review;

/// <summary>GitHub #352: one finding as a mention reply names it.</summary>
public sealed record ReviewMentionFinding(string Key, string Severity, string Title, string? Location = null, string? Url = null, string? Body = null);

/// <summary>GitHub #352: the run state a mention reply states. Facts only; nothing here is model-written.</summary>
public sealed record ReviewMentionFacts
{
    public ReviewRunStatus Status { get; init; }
    public int Round { get; init; }
    public string? RunUrl { get; init; }
    public string? GateTitle { get; init; }
    public IReadOnlyList<string> GateReasons { get; init; } = [];

    /// <summary>The logins or team the open gate is addressed to.</summary>
    public IReadOnlyList<string> GateWaitingOn { get; init; } = [];

    /// <summary><c>passed</c>, <c>failed</c>, <c>pending</c>, <c>none</c>, <c>off</c>, or null when not read.</summary>
    public string? ChecksState { get; init; }
    public string? ChecksSummary { get; init; }
    public int? BehindCommits { get; init; }
    public string? PausedBy { get; init; }
    public string? PauseReason { get; init; }
    public int? QueueAhead { get; init; }
    public string? FailureReason { get; init; }

    /// <summary>Open findings above the bar.</summary>
    public IReadOnlyList<ReviewMentionFinding> Blockers { get; init; } = [];
}

/// <summary>
/// GitHub #352: the text of a reply to a comment that mentions the bot. Templated from run state: what happens next, why the bot has
/// not approved, where the review is, or what a finding says. The bot never approves because someone asked.
/// </summary>
public static class ReviewMentionReplies
{
    public const string ApprovalRule =
        "I approve only when the review is clean: no open finding above the bar, the required checks passed, and no human gate "
        + "applies. Asking does not approve.";

    /// <summary>A run was started or a round queued for the mention.</summary>
    public static string Queued(ReviewMentionIntent intent, bool started, int round, string? steer, string? runUrl)
    {
        var text = new StringBuilder(started ? $"Starting a review now: round {round} queued" : $"Round {round} queued");
        if (!string.IsNullOrWhiteSpace(steer) && intent.Kind == ReviewMentionIntentKind.RequestReview)
            text.Append(" with your note as guidance");
        text.Append('.');
        if (intent.Kind == ReviewMentionIntentKind.RequestApproval)
            text.Append(' ').Append(ApprovalRule);
        return WithLink(text.ToString(), runUrl);
    }

    /// <summary>No run on the PR yet, for a question that needs one.</summary>
    public static string NoRun(string prefix) =>
        $"There is no Antiphon review of this PR yet. Mention me and ask for a review, or comment `{prefix} review`, to start one.";

    /// <summary>An answer from the latest run's state, without starting a round.</summary>
    public static string State(ReviewMentionIntent intent, ReviewMentionFacts facts, string prefix, ReviewMentionFinding? finding = null)
    {
        if (intent.Kind == ReviewMentionIntentKind.ExplainFinding)
            return WithLink(Explain(intent.FindingKey ?? "", finding), facts.RunUrl);
        var text = new StringBuilder(Where(facts));
        if (intent.Kind is ReviewMentionIntentKind.RequestApproval or ReviewMentionIntentKind.WhyNotApproved)
        {
            if (facts.Status is ReviewRunStatus.Approved or ReviewRunStatus.AwaitingMerge or ReviewRunStatus.Merged)
                text.Append("\n\nThis PR is already approved by the review.");
            else
            {
                var reasons = Reasons(facts, prefix);
                text.Append(reasons.Count == 0
                    ? "\n\nNothing is blocking approval that I can see; the workflow approves when the round finishes."
                    : "\n\nWhat approval is waiting on:\n" + string.Join('\n', reasons.Select(r => "- " + r)));
                if (facts.Blockers.Count > 0)
                    text.Append($"\n\nTo resolve a finding: fix it and push, reply in its thread, or have an eligible person comment `{prefix} accept F1 <reason>`.");
                text.Append("\n\n").Append(ApprovalRule);
            }
        }
        else if (facts.QueueAhead is > 0)
            text.Append($" {facts.QueueAhead} review(s) are ahead of it in the queue.");
        return WithLink(text.ToString(), facts.RunUrl);
    }

    private static string Where(ReviewMentionFacts facts) => facts.Status switch
    {
        ReviewRunStatus.Queued => $"Round {facts.Round} is queued.",
        ReviewRunStatus.Running => $"Round {facts.Round} is running.",
        ReviewRunStatus.AwaitingFixes => $"Round {facts.Round} is done and waiting for fixes.",
        ReviewRunStatus.AtGate => $"Round {facts.Round} is waiting at a human gate" + Gate(facts) + ".",
        ReviewRunStatus.AwaitingChecks => $"Round {facts.Round} passed review and is waiting for the required checks"
            + (string.IsNullOrWhiteSpace(facts.ChecksSummary) ? "" : $" ({facts.ChecksSummary})") + ".",
        ReviewRunStatus.Approved => $"The review approved this PR in round {facts.Round}.",
        ReviewRunStatus.AwaitingMerge => $"The review approved this PR in round {facts.Round}; it is waiting to merge.",
        ReviewRunStatus.Merged => "This PR is merged.",
        ReviewRunStatus.Closed => "This PR's review is closed.",
        ReviewRunStatus.Failed => $"Round {facts.Round} failed" + (string.IsNullOrWhiteSpace(facts.FailureReason) ? "" : $": {facts.FailureReason}") + ".",
        ReviewRunStatus.SkippedBudget => "The review was skipped because a daily budget was reached.",
        _ => $"The review is at round {facts.Round}.",
    };

    private static string Gate(ReviewMentionFacts facts)
    {
        var text = string.IsNullOrWhiteSpace(facts.GateTitle) ? "" : $" ({facts.GateTitle})";
        if (facts.GateWaitingOn.Count > 0)
            text += ", waiting on " + string.Join(", ", facts.GateWaitingOn.Select(w => w.Contains('/') ? w : "@" + w));
        return text;
    }

    private static List<string> Reasons(ReviewMentionFacts facts, string prefix)
    {
        var reasons = new List<string>();
        if (facts.Status is ReviewRunStatus.Queued or ReviewRunStatus.Running)
            reasons.Add($"round {facts.Round} has not finished yet");
        foreach (var finding in facts.Blockers)
            reasons.Add($"{finding.Key} ({finding.Severity.ToLowerInvariant()}): {finding.Title}" + (finding.Url is null ? "" : $" ([thread]({finding.Url}))"));
        if (facts.Status == ReviewRunStatus.AtGate)
        {
            reasons.Add("a person must decide the human gate" + Gate(facts));
            reasons.AddRange(facts.GateReasons.Select(r => "gate reason: " + r));
        }
        if (facts.ChecksState == "failed")
            reasons.Add("required checks failed" + (string.IsNullOrWhiteSpace(facts.ChecksSummary) ? "" : $" ({facts.ChecksSummary})"));
        else if (facts.ChecksState == "pending")
            reasons.Add("required checks are still running");
        if (facts.BehindCommits is > 0)
            reasons.Add($"{facts.BehindCommits} new commit(s) are not reviewed yet: comment `{prefix} recheck` to review them");
        if (facts.PausedBy is not null)
            reasons.Add($"automatic rounds are paused by {facts.PausedBy}" + (string.IsNullOrWhiteSpace(facts.PauseReason) ? "" : $": {facts.PauseReason}")
                + $" (comment `{prefix} resume` to resume)");
        if (facts.Status is ReviewRunStatus.Failed or ReviewRunStatus.SkippedBudget or ReviewRunStatus.Closed)
            reasons.Add($"the run is {facts.Status}: comment `{prefix} review` to start again");
        return reasons;
    }

    private static string Explain(string key, ReviewMentionFinding? finding)
    {
        if (finding is null)
            return $"This review has no open finding {key}.";
        var text = new StringBuilder($"**{finding.Key}** ({finding.Severity.ToLowerInvariant()})");
        if (!string.IsNullOrWhiteSpace(finding.Location))
            text.Append(" at `").Append(finding.Location).Append('`');
        text.Append(": ").Append(finding.Title);
        if (!string.IsNullOrWhiteSpace(finding.Body))
        {
            var body = finding.Body.Trim();
            if (body.Length > 800)
                body = body[..797] + "...";
            text.Append("\n\n").Append(string.Join('\n', body.Split('\n').Select(line => "> " + line)));
        }
        text.Append(finding.Url is null
            ? "\n\nReply to the finding to dispute it, or say how you will fix it."
            : $"\n\nReply [in its thread]({finding.Url}) to dispute it, or say how you will fix it.");
        return text.ToString();
    }

    private static string WithLink(string text, string? runUrl) =>
        runUrl is null ? text : $"{text}\n\n[View this review in Antiphon](<{runUrl}>)";
}
