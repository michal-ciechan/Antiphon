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
/// confident yes replies "looks addressed" and, when <c>Review:Policy:ResolveOthersThreads</c> allows and the thread's line is in
/// its file at the head (CARD-2154 D-3), resolves the thread; a confident no replies "still open"; a mid-band answer replies
/// "could not decide" and never resolves. Replies cite the file and line when the line is there, and go only to authors
/// <c>OthersReplyAudience</c> allows while <c>ReplyToOthersThreads</c> is on (D-1). No chain, no answer or a refused answer posts
/// nothing. Replies are once per head.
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

    /// <param name="listApprovals">
    /// CARD-2154 (D-4): the PR's approvals, read once per pass when <c>ResolveOthersOnAuthorApproval</c> is on; null reads none.
    /// S3 stub: not read yet.
    /// </param>
    public static async Task<IReadOnlyList<ReviewFinishVerdict>> ApplyAsync(IReadOnlyList<ReviewFinding> findings, string head, ReviewPolicySettings policy,
        DecisionChain? chain, Func<string, Task<string?>> readAtHead, DateTime now, Action<ReviewFindingEvent> addEvent, CancellationToken ct,
        Func<CancellationToken, Task<IReadOnlyList<CodeHostApproval>>>? listApprovals = null)
    {
        var external = findings.Where(f => f.Flags.Contains(ReviewThreadSync.ExternalFlag, StringComparer.OrdinalIgnoreCase)
            && ReviewRoundsPolicy.OpenStatuses.Contains(f.Status) && f.FilePath.Length > 0).ToList();
        if (external.Count == 0)
            return [];
        if (chain is null)
            return external.Select(f => new ReviewFinishVerdict(f.Key, "unclear", "no decision chain")).ToList();

        var state = new StringBuilder().Append("Review comments by other reviewers, and the code at ").Append(ReviewIntake.Short(head)).AppendLine(".");
        var citations = new Dictionary<Guid, string?>();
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

            citations[finding.Id] = Citation(finding, text);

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
            var cited = citations[finding.Id];
            var at = $"{ReviewIntake.Short(head)}{(cited is null ? "" : $" at {cited}")}";
            var replies = Replies(policy, finding);
            if (p >= AddressedAt)
            {
                // D-3: resolve only with a citation; a confident yes on probability alone replies and leaves the thread open.
                var resolve = policy.ResolveOthersThreads && cited is not null;
                Event(finding, resolve ? ReviewFindingAction.Fixed : ReviewFindingAction.Reply,
                    $"Looks addressed at {at} (Antiphon's check, p={p:0.00}).", reply: resolve || replies);
                if (resolve)
                {
                    finding.Status = ReviewFindingStatus.Fixed;
                    finding.UpdatedAt = now;
                }

                verdicts.Add(new(finding.Key, "addressed", $"{(cited is null ? "" : $"{cited} ")}p={p:0.00}{(resolve ? ", resolved" : "")}"));
            }
            else if (p <= OpenAt)
            {
                Event(finding, ReviewFindingAction.Reply, $"Still open at {at} (Antiphon's check, p={p:0.00}).", reply: replies);
                verdicts.Add(new(finding.Key, "not-addressed", $"{finding.FilePath}:{finding.LineStart} p={p:0.00}"));
            }
            else
            {
                // D-2: a mid-band answer is answered as unclear and never resolves.
                Event(finding, ReviewFindingAction.Reply, $"Could not decide at {at} (Antiphon's check, p={p:0.00}).", reply: replies);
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

    /// <summary>
    /// D-1: whether a verdict reply goes to <paramref name="finding"/>'s author. <c>ReplyToOthersThreads</c> must be on and
    /// <c>OthersReplyAudience</c> must allow the author: <c>all</c> anyone, <c>bots</c> a bot login (ending in <c>[bot]</c>, or
    /// Antiphon's own), <c>off</c> and any unknown value no one. A finding with no <c>external:</c> check is a person's.
    /// </summary>
    public static bool Replies(ReviewPolicySettings policy, ReviewFinding finding)
    {
        if (!policy.ReplyToOthersThreads)
            return false;
        return policy.OthersReplyAudience switch
        {
            ReviewOthersReplyAudience.All => true,
            ReviewOthersReplyAudience.Bots => Author(finding) is { } login && IsBot(login),
            _ => false,
        };
    }

    /// <summary>The login after <c>external:</c> on the finding's check, or null when the check has no such prefix.</summary>
    public static string? Author(ReviewFinding finding) =>
        finding.CheckId is { } check && check.StartsWith(ReviewThreadSync.ExternalCheckPrefix, StringComparison.Ordinal)
            ? check[ReviewThreadSync.ExternalCheckPrefix.Length..]
            : null;

    private static bool IsBot(string login) => login == ReviewWalk.BotLogin || login.EndsWith("[bot]", StringComparison.Ordinal);

    /// <summary>
    /// D-3: <c>file:line</c> when the finding names a line and that line is in the file at the head (1 to the line count after
    /// normalising line endings, a final newline ending the last line); null when the line, or the file, is missing.
    /// </summary>
    private static string? Citation(ReviewFinding finding, string? text)
    {
        if (finding.FilePath.Length == 0 || finding.LineStart is not { } line || text is null)
            return null;
        var normal = text.ReplaceLineEndings("\n");
        var count = normal.Length == 0 ? 0 : normal.Split('\n').Length - (normal.EndsWith('\n') ? 1 : 0);
        return line >= 1 && line <= count ? $"{finding.FilePath}:{line}" : null;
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
