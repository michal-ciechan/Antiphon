using System.Text;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #66: a verdict on each open thread another reviewer opened (imported by #64). One batched decision call asks, per
/// thread, whether the comment is addressed in the code at the head, given the comment and the code around its line. A
/// confident yes replies "looks addressed" and, when <c>Review:Policy:ResolveOthersThreads</c> allows, resolves the thread; a
/// confident no replies "still open" when <c>ReplyToOthersThreads</c> allows; anything else is left unclear and unanswered.
/// Replies are once per head.
/// </summary>
public static class ReviewThreadVerdicts
{
    public const double AddressedAt = 0.8;
    public const double OpenAt = 0.2;
    private const int Context = 12;

    public static string QuestionName(string key) => $"addressed_{key.ToLowerInvariant()}";

    private static readonly System.Text.RegularExpressions.Regex Probability =
        new(@"\bp=\d+(\.\d+)?", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// CARD-2220: what makes a bot reply a repeat: its text without the model's probability, which differs between two checks of
    /// the same head. Replies are once per head and verdict, not once per probability.
    /// </summary>
    public static string RepeatKey(string? text) => text is null ? "" : Probability.Replace(text, "p=?");

    public static async Task<IReadOnlyList<ReviewFinishVerdict>> ApplyAsync(IReadOnlyList<ReviewFinding> findings, string head, ReviewPolicySettings policy,
        DecisionChain? chain, Func<string, Task<string?>> readAtHead, DateTime now, Action<ReviewFindingEvent> addEvent, CancellationToken ct)
    {
        var external = findings.Where(f => f.Flags.Contains(ReviewThreadSync.ExternalFlag, StringComparer.OrdinalIgnoreCase)
            && ReviewRoundsPolicy.OpenStatuses.Contains(f.Status) && f.FilePath.Length > 0).ToList();
        if (external.Count == 0)
            return [];
        if (chain is null)
            return external.Select(f => new ReviewFinishVerdict(f.Key, "unclear", "no decision chain")).ToList();

        var state = new StringBuilder().Append("Review comments by other reviewers, and the code at ").Append(ReviewIntake.Short(head)).AppendLine(".");
        foreach (var finding in external)
        {
            string? text;
            try
            {
                text = await readAtHead(finding.FilePath);
            }
            catch (CodeHostException)
            {
                text = null;
            }

            state.AppendLine().Append("### ").Append(finding.Key).Append(" on ").Append(finding.FilePath)
                .Append(finding.LineStart is { } l ? $":{l}" : "").AppendLine().AppendLine(finding.Body.Trim()).AppendLine("Code now:").AppendLine("```")
                .AppendLine(Snippet(text, finding.LineStart)).AppendLine("```");
        }

        var questions = external.Select(f => DecisionQuestion.Noul(QuestionName(f.Key),
            $"Has the review comment {f.Key} on {f.FilePath} been addressed in the code shown for it? Answer from the code, not the comment's tone.")).ToList();
        DecisionChainResult decided;
        try
        {
            decided = await chain.DecideAsync(policy.ThreadVerdictChain, new DecisionRequest(state.ToString(), questions), ct);
        }
        catch (DecisionChainException ex)
        {
            return external.Select(f => new ReviewFinishVerdict(f.Key, "unclear", $"no verdict: {ex.Message}")).ToList();
        }

        var verdicts = new List<ReviewFinishVerdict>();
        foreach (var finding in external)
        {
            if (!decided.Answers.TryGetValue(QuestionName(finding.Key), out var answer) || answer.Refused)
            {
                verdicts.Add(new(finding.Key, "unclear", "no answer"));
                continue;
            }

            var p = ReviewIntakeSteps.YesProbability(answer);
            if (p >= AddressedAt)
            {
                var resolve = policy.ResolveOthersThreads;
                Event(finding, resolve ? ReviewFindingAction.Fixed : ReviewFindingAction.Reply,
                    $"Looks addressed at {ReviewIntake.Short(head)} (Antiphon's check, p={p:0.00}).", reply: resolve || policy.ReplyToOthersThreads);
                if (resolve)
                {
                    finding.Status = ReviewFindingStatus.Fixed;
                    finding.UpdatedAt = now;
                }

                verdicts.Add(new(finding.Key, "addressed", $"p={p:0.00}{(resolve ? ", resolved" : "")}"));
            }
            else if (p <= OpenAt)
            {
                Event(finding, ReviewFindingAction.Reply, $"Still open at {ReviewIntake.Short(head)} (Antiphon's check, p={p:0.00}).",
                    reply: policy.ReplyToOthersThreads);
                verdicts.Add(new(finding.Key, "not-addressed", $"{finding.FilePath}:{finding.LineStart} p={p:0.00}"));
            }
            else
            {
                verdicts.Add(new(finding.Key, "unclear", $"p={p:0.00}"));
            }
        }

        return verdicts;

        void Event(ReviewFinding finding, ReviewFindingAction action, string text, bool reply)
        {
            if (finding.Events.Any(e => RepeatKey(e.Text) == RepeatKey(text)))
                return;
            var evt = new ReviewFindingEvent
            {
                Id = Guid.NewGuid(),
                FindingId = finding.Id,
                Action = action,
                ActorLogin = ReviewWalk.BotLogin,
                Text = text,
                SyncState = reply && finding.ExternalCommentId is not null ? ReviewSyncState.Pending : ReviewSyncState.NotApplicable,
                CreatedAt = now,
            };
            finding.Events.Add(evt);
            addEvent(evt);
        }
    }

    private static string Snippet(string? text, int? line)
    {
        if (text is null)
            return "(the file is not at the head)";
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        var at = Math.Clamp((line ?? 1) - 1, 0, Math.Max(0, lines.Length - 1));
        var from = Math.Max(0, at - Context);
        var to = Math.Min(lines.Length - 1, at + Context);
        return string.Join("\n", Enumerable.Range(from, to - from + 1).Select(i => $"{i + 1,5}: {lines[i]}"));
    }
}
