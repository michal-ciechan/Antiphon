using System.Globalization;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #387: the <c>replyIntent</c> block of an eval case: replies on finding threads as the reply classifier (#190) sees them, each with
/// what it means. Such a case needs no pull request, run or code host; its replies are classified together, so a case with several
/// replies measures the batch as production asks it.
/// </summary>
public sealed class ReviewEvalReplyIntentCase
{
    /// <summary>The most replies one case holds (production asks at most ten per call, so this is five calls).</summary>
    public const int MaxReplies = 50;

    /// <summary>The finding every reply without its own is about.</summary>
    public ReviewEvalReplyFinding? Finding { get; set; }

    public List<ReviewEvalReply> Replies { get; set; } = [];
}

/// <summary>GitHub #387: a finding as the reply classifier is told about it.</summary>
public sealed class ReviewEvalReplyFinding
{
    public string Key { get; set; } = "F1";
    public string? Check { get; set; }
    public string File { get; set; } = "";
    public int? Line { get; set; }
    public string Title { get; set; } = "";
    public string Body { get; set; } = "";
    public string? Suggestion { get; set; }
}

/// <summary>GitHub #387: one reply and what it means.</summary>
public sealed class ReviewEvalReply
{
    public string Author { get; set; } = "author";

    /// <summary>Who the author is to the pull request (GitHub #385): <c>author</c>, <c>agent</c>, <c>reviewBot</c> or <c>reviewer</c>; absent, not said.</summary>
    public string? Role { get; set; }

    public string Body { get; set; } = "";

    /// <summary>The finding this reply is about, when it is not the case's.</summary>
    public ReviewEvalReplyFinding? Finding { get; set; }

    /// <summary>The acceptable outcomes, by the names the classifier answers (<c>will_fix</c>, <c>requested</c>, ...).</summary>
    public List<string> OutcomeIn { get; set; } = [];

    /// <summary>Whether it also gives a standing instruction; absent, not checked.</summary>
    public bool? Standing { get; set; }

    /// <summary>Where its instruction may apply: <c>pr</c>, <c>path</c>, <c>repo</c> or <c>team</c>; empty, not checked.</summary>
    public List<string> ScopeIn { get; set; } = [];

    /// <summary>False: the text alone does not say what happened, so the reply is asked and shown but not scored.</summary>
    public bool TextJudgeable { get; set; } = true;

    /// <summary>Where the reply came from (a person's correction), so a later correction updates it.</summary>
    public string? Source { get; set; }
}

/// <summary>GitHub #387: how the classifier read one reply of a case.</summary>
public sealed record ReviewReplyIntentReading(string Outcome, bool Standing, string? Scope, double? Confidence, string Classifier, string? Provider, string? Model)
{
    /// <summary>The chain gave no answer; the outcome is what production's regexes read instead.</summary>
    public bool Unanswered { get; init; }

    /// <summary>GitHub #388: the first reading against the bar and the judge's; null when no bar applied.</summary>
    public ReviewReplyJudgement? Judgement { get; init; }
}

/// <summary>GitHub #387: one model call of a reply-intent case; a call the cache served has no latency of its own.</summary>
public sealed record ReviewReplyIntentCall(string Chain, string Provider, string? Model, string Outcome, long InputTokens, long OutputTokens, decimal CostUsd,
    double? LatencySeconds, bool Cached);

/// <summary>GitHub #387: what one run of a reply-intent case recorded: a reading per reply, in order, and the calls.</summary>
public sealed record ReviewReplyIntentCaseRun(IReadOnlyList<ReviewReplyIntentReading> Replies, IReadOnlyList<ReviewReplyIntentCall> Calls, string? Failure = null);

/// <summary>GitHub #387: one scored reply. <see cref="Right"/> is null when the case says its text cannot be judged.</summary>
public sealed record ReviewReplyIntentAnswer(int Reply, string Author, string Expected, ReviewReplyIntentReading Reading, bool? Right)
{
    /// <summary>The expectation leaves the finding open, so an answer that closes it is a mistake that costs.</summary>
    public bool MustStayOpen { get; init; }

    public bool WrongClose { get; init; }
}

/// <summary>GitHub #387: how often replies meant <paramref name="Expected"/> and were read as <paramref name="Answered"/>.</summary>
public sealed record ReviewReplyIntentConfusion(string Expected, string Answered, int Count, bool Right);

/// <summary>GitHub #387: the figures of one or more scored replies.</summary>
/// <param name="Right">Judged replies whose outcome is one of the acceptable ones.</param>
/// <param name="MustStayOpen">Judged replies whose finding must stay open; <paramref name="WrongCloses"/> of them were read as closing it.</param>
/// <param name="Calibration">How well confidence separates right from wrong model answers: the chance that a right one is the surer of the two
/// (1 best, 0.5 no better than a coin); null without both.</param>
/// <param name="Calls">The calls a provider answered; the ones the cache served are among them.</param>
/// <param name="LatencySeconds">The mean time of a call the cache did not serve; null when it served them all.</param>
public sealed record ReviewReplyIntentFigures(int Judged, int Right, int NotJudged, int MustStayOpen, int WrongCloses, int ByRule, int Unanswered,
    double? Calibration, int Calls, int CachedCalls, decimal CostUsd, double? LatencySeconds, IReadOnlyList<ReviewReplyIntentConfusion> Confusion)
{
    public double? Accuracy => Judged == 0 ? null : Math.Round((double)Right / Judged, 4);

    public decimal? CostPerCallUsd => Calls == CachedCalls ? null : Math.Round(CostUsd / (Calls - CachedCalls), 6);
}

/// <summary>GitHub #387: a reply-intent case's answers and calls, on its score.</summary>
public sealed record ReviewReplyIntentCaseScore(IReadOnlyList<ReviewReplyIntentAnswer> Answers, IReadOnlyList<ReviewReplyIntentCall> Calls)
{
    public ReviewReplyIntentFigures Figures => ReviewReplyIntentEvals.Figures([this])!;
}

/// <summary>GitHub #387: a column's or cell's reply-intent figures over repeats (mean and range); the confusion table sums every repeat.</summary>
public sealed record ReviewReplyIntentStats(ReviewEvalStat Accuracy, ReviewEvalStat WrongCloses, ReviewEvalStat Calibration, ReviewEvalStat CostPerCallUsd,
    ReviewEvalStat LatencySeconds, int Judged, int MustStayOpen, IReadOnlyList<ReviewReplyIntentConfusion> Confusion);

/// <summary>
/// GitHub #387: checks and scores reply-intent eval cases, and writes one from a person's correction. Pure; the calls are made by
/// <see cref="ReviewReplyIntentEvalRunner"/>.
/// </summary>
public static class ReviewReplyIntentEvals
{
    /// <summary>The prefix of a reply's checks, which the A/B gates guard like a must-find.</summary>
    public const string CheckPrefix = "reply ";

    /// <summary>The outcomes that close a finding unless <c>Review:Evals:ReplyIntentCloses</c> says otherwise.</summary>
    public static readonly IReadOnlyList<string> DefaultCloses = ["fixed"];

    public static ReviewReplyRole? RoleOf(string? role) =>
        Enum.TryParse<ReviewReplyRole>(role?.Trim(), ignoreCase: true, out var parsed) && Enum.IsDefined(parsed) && !int.TryParse(role, out _) ? parsed : null;

    /// <summary>The case's field errors; the block is <c>replyIntent</c> under the case's name.</summary>
    internal static IEnumerable<ReviewEvalProblem> Problems(string at, string field, ReviewEvalReplyIntentCase c)
    {
        if (c.Replies.Count is 0 or > ReviewEvalReplyIntentCase.MaxReplies)
            yield return new($"{field}.replies", $"{at} replyIntent needs 1 to {ReviewEvalReplyIntentCase.MaxReplies} replies.");
        var outcomes = string.Join(", ", ReviewReplyIntents.Outcomes.Select(o => o.Value));
        for (var i = 0; i < c.Replies.Count; i++)
        {
            var (reply, path) = (c.Replies[i], $"{field}.replies[{i}]");
            if (string.IsNullOrWhiteSpace(reply.Body))
                yield return new($"{path}.body", $"{at} a reply needs a body.");
            if ((reply.Finding ?? c.Finding) is not { } finding || string.IsNullOrWhiteSpace(finding.Title + finding.Body))
                yield return new($"{path}.finding", $"{at} a reply needs a finding with a title or body, its own or the case's.");
            if (reply.Role is not null && RoleOf(reply.Role) is null)
                yield return new($"{path}.role", $"{at} role '{reply.Role}' is not one of author, agent, reviewBot, reviewer.");
            if (reply.TextJudgeable && reply.OutcomeIn.Count == 0)
                yield return new($"{path}.outcomeIn", $"{at} a reply needs outcomeIn, or textJudgeable: false.");
            foreach (var outcome in reply.OutcomeIn.Where(o => ReviewReplyIntents.ParseOutcome(o) is null))
                yield return new($"{path}.outcomeIn", $"{at} outcome '{outcome}' is not one of {outcomes}.");
            foreach (var scope in reply.ScopeIn.Where(s => ReviewReplyIntents.ParseScope(s) is null))
                yield return new($"{path}.scopeIn", $"{at} scope '{scope}' is not one of {string.Join(", ", ReviewReplyIntents.Scopes.Select(s => s.Value))}.");
        }
    }

    /// <summary>The case's replies as the classifier takes them; the comment ids are the replies' numbers.</summary>
    internal static IReadOnlyList<ReviewPendingReply> Pending(ReviewEvalReplyIntentCase c) => c.Replies.Select((reply, i) =>
    {
        var f = reply.Finding ?? c.Finding ?? new ReviewEvalReplyFinding();
        return new ReviewPendingReply(new ReviewFinding
        {
            Key = f.Key, CheckId = f.Check, FilePath = f.File, LineStart = f.Line, Title = f.Title, Body = f.Body, Suggestion = f.Suggestion,
        }, new CodeHostThreadComment(CommentId(i), reply.Author, reply.Body, DateTime.UnixEpoch, null)) { Role = RoleOf(reply.Role) };
    }).ToList();

    internal static string CommentId(int index) => (index + 1).ToString(CultureInfo.InvariantCulture);

    internal static ReviewReplyIntentReading Reading(ReviewReplyClassification c, bool unanswered) =>
        new(ReviewReplyIntents.OutcomeName(c.Outcome == ReviewReplyIntent.FixClaimed ? ReviewReplyIntent.Fixed : c.Outcome), c.StandingInstruction, c.Scope is { } scope ? ReviewReplyIntents.Scopes[(int)scope].Value : null,
            c.Confidence, c.Classifier, c.Provider, c.Model) { Unanswered = unanswered, Judgement = c.Judgement };

    /// <summary>
    /// One run of the case scored: a check per judged reply for its outcome, and one each for <c>standing</c> and <c>scopeIn</c> when stated.
    /// A reply the chain did not answer fails, whatever the regexes made of it.
    /// </summary>
    public static ReviewEvalCaseScore Score(ReviewEvalCase @case, ReviewReplyIntentCaseRun? run, ReviewRunStatus status, decimal costUsd, decimal savedUsd,
        IReadOnlyList<string>? closes = null)
    {
        if (@case.ReplyIntent is not { } c)
            return new(@case.Name, null, "missing", [], null, 0, costUsd);
        if (status is ReviewRunStatus.Queued or ReviewRunStatus.Running)
            return new(@case.Name, null, "pending", [], null, 0, 0m);
        if (status == ReviewRunStatus.SkippedBudget)
            return new(@case.Name, null, "skipped-budget", [], null, 0, 0m);

        bool Closes(string outcome) => (closes ?? DefaultCloses).Contains(outcome.Trim(), StringComparer.OrdinalIgnoreCase);
        var checks = new List<ReviewEvalCheck>();
        var answers = new List<ReviewReplyIntentAnswer>();
        if (run is null || run.Failure is not null)
            checks.Add(new("run completes", false, run?.Failure ?? "the case failed"));
        for (var i = 0; i < c.Replies.Count; i++)
        {
            var reply = c.Replies[i];
            var name = $"{CheckPrefix}{i + 1} ({reply.Author})";
            var reading = run?.Replies.ElementAtOrDefault(i);
            var expected = string.Join(" or ", reply.OutcomeIn.Select(o => o.Trim().ToLowerInvariant()));
            var answered = reading is { Unanswered: false };
            var right = answered && reply.OutcomeIn.Any(o => string.Equals(o.Trim(), reading!.Outcome, StringComparison.OrdinalIgnoreCase));
            if (reading is not null)
            {
                var mustStayOpen = reply.TextJudgeable && !reply.OutcomeIn.Any(Closes);
                answers.Add(new(i + 1, reply.Author, expected, reading, reply.TextJudgeable ? right : null)
                    { MustStayOpen = mustStayOpen, WrongClose = mustStayOpen && answered && Closes(reading.Outcome) });
            }

            if (!reply.TextJudgeable)
                continue;
            checks.Add(new($"{name} means {expected}", right, Detail(reading)));
            if (reply.Standing is { } standing)
                checks.Add(new($"{name} {(standing ? "is" : "is not")} a standing instruction", answered && reading!.Standing == standing,
                    !answered ? Detail(reading) : reading!.Standing ? "read as a standing instruction" : "not read as a standing instruction"));
            if (reply.ScopeIn.Count > 0)
                checks.Add(new($"{name} applies to {string.Join(" or ", reply.ScopeIn.Select(s => s.Trim().ToLowerInvariant()))}",
                    answered && reply.ScopeIn.Any(s => string.Equals(s.Trim(), reading!.Scope, StringComparison.OrdinalIgnoreCase)),
                    !answered ? Detail(reading) : reading!.Scope is { } scope ? $"read as {scope}" : "read with no scope"));
        }

        var score = new ReviewReplyIntentCaseScore(answers, run?.Calls ?? []);
        return new(@case.Name, null, "scored", checks, null, 0, costUsd)
        {
            SavedUsd = savedUsd, ReplyIntent = score, LatencySeconds = score.Figures.LatencySeconds,
        };
    }

    private static string Detail(ReviewReplyIntentReading? reading) => reading is null ? "not classified"
        : reading.Unanswered ? $"the chain gave no answer (the regexes read {reading.Outcome})"
        : $"read as {reading.Outcome}" + (reading.Confidence is { } p ? $" at p={p.ToString("0.00", CultureInfo.InvariantCulture)}" : "")
            + $" by {reading.Provider ?? reading.Classifier}";

    /// <summary>The figures over the answers and calls of <paramref name="scores"/>; null when none is a reply-intent case.</summary>
    public static ReviewReplyIntentFigures? Figures(IEnumerable<ReviewReplyIntentCaseScore?> scores)
    {
        var list = scores.OfType<ReviewReplyIntentCaseScore>().ToList();
        if (list.Count == 0)
            return null;
        var answers = list.SelectMany(s => s.Answers).ToList();
        var judged = answers.Where(a => a.Right is not null).ToList();
        // A chain entry that was skipped or failed over is no answered call; what it cost still counts.
        var spent = list.SelectMany(s => s.Calls).Sum(c => c.CostUsd);
        var calls = list.SelectMany(s => s.Calls).Where(c => c.Outcome == "ok").ToList();
        var timed = calls.Where(c => c.LatencySeconds is not null).Select(c => c.LatencySeconds!.Value).ToList();
        return new ReviewReplyIntentFigures(judged.Count, judged.Count(a => a.Right == true), answers.Count - judged.Count,
            judged.Count(a => a.MustStayOpen), judged.Count(a => a.WrongClose),
            answers.Count(a => a.Reading.Classifier is ReviewReplyIntents.RegexClassifier or ReviewReplyIntents.ScopeClassifier), answers.Count(a => a.Reading.Unanswered),
            Calibration(judged.Where(a => a.Reading is { Unanswered: false, Classifier: ReviewReplyIntents.ModelClassifier, Confidence: not null })
                .Select(a => (a.Reading.Confidence!.Value, a.Right == true)).ToList()),
            calls.Count, calls.Count(c => c.Cached), spent, timed.Count == 0 ? null : Math.Round(timed.Average(), 2),
            judged.GroupBy(a => (a.Expected, Answered: a.Reading.Unanswered ? "no answer" : a.Reading.Outcome, Right: a.Right == true))
                .OrderBy(g => g.Key.Expected, StringComparer.Ordinal).ThenByDescending(g => g.Count()).ThenBy(g => g.Key.Answered, StringComparer.Ordinal)
                .Select(g => new ReviewReplyIntentConfusion(g.Key.Expected, g.Key.Answered, g.Count(), g.Key.Right)).ToList());
    }

    /// <summary>The area under the ROC curve of confidence against being right; ties count half.</summary>
    internal static double? Calibration(IReadOnlyList<(double Confidence, bool Right)> answers)
    {
        var (right, wrong) = (answers.Where(a => a.Right).ToList(), answers.Where(a => !a.Right).ToList());
        if (right.Count == 0 || wrong.Count == 0)
            return null;
        var wins = right.Sum(r => wrong.Sum(w => r.Confidence > w.Confidence ? 1 : r.Confidence < w.Confidence ? 0 : 0.5));
        return Math.Round(wins / ((double)right.Count * wrong.Count), 4);
    }

    /// <summary>The figures of each repeat as mean and range; null when no repeat scored a reply-intent case.</summary>
    internal static ReviewReplyIntentStats? Stats(IEnumerable<IEnumerable<ReviewReplyIntentCaseScore?>> repeats)
    {
        var all = repeats.Select(r => r.ToList()).ToList();
        var each = all.Select(Figures).OfType<ReviewReplyIntentFigures>().ToList();
        if (each.Count == 0)
            return null;
        return new ReviewReplyIntentStats(ReviewEvalStat.Of(each.Select(f => f.Accuracy)), ReviewEvalStat.Of(each.Select(f => (double?)f.WrongCloses)),
            ReviewEvalStat.Of(each.Select(f => f.Calibration)), ReviewEvalStat.Of(each.Select(f => (double?)f.CostPerCallUsd)),
            ReviewEvalStat.Of(each.Select(f => f.LatencySeconds)), each.Max(f => f.Judged), each.Max(f => f.MustStayOpen),
            Figures(all.SelectMany(r => r))!.Confusion);
    }

    // ---- A person's correction as a case ----

    /// <summary>The case name of a corrected reply: <c>&lt;repo name, 14&gt;-&lt;number&gt;-&lt;event, 8&gt;</c>.</summary>
    internal static string CaseName(string repo, int? prNumber, Guid eventId)
    {
        var name = new string(repo[(repo.LastIndexOf('/') + 1)..].ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray()).Trim('-');
        name = name.Length == 0 ? "repo" : name[..Math.Min(14, name.Length)].Trim('-');
        return $"{name}-{(prNumber is { } n ? n.ToString(CultureInfo.InvariantCulture) : "local")}-{eventId.ToString("N")[..8]}";
    }

    /// <summary>
    /// <paramref name="existing"/> (or a new case) with the corrected reply's expectations set to what the person said. A reply already in the
    /// case keeps its text and any <c>textJudgeable: false</c> a person gave it.
    /// </summary>
    internal static ReviewEvalCase FromCorrection(ReviewEvalCase? existing, ReviewLearnSignal correction, ReviewHost host, ReviewFinding finding, string body,
        string author, ReviewReplyRole role)
    {
        var c = existing ?? new ReviewEvalCase { Host = host, Repo = correction.Repo, PrNumber = correction.PrNumber };
        c.ReplyIntent ??= new ReviewEvalReplyIntentCase();
        var source = $"correction of event {correction.FindingEventId:N}";
        if (c.ReplyIntent.Replies.FirstOrDefault(r => r.Source == source) is not { } reply)
        {
            reply = new ReviewEvalReply
            {
                Author = author, Role = char.ToLowerInvariant(role.ToString()[0]) + role.ToString()[1..], Body = body, Source = source,
                Finding = new ReviewEvalReplyFinding
                {
                    Key = finding.Key, Check = finding.CheckId, File = finding.FilePath, Line = finding.LineStart, Title = finding.Title,
                    Body = finding.Body ?? "", Suggestion = finding.Suggestion,
                },
            };
            c.ReplyIntent.Replies.Add(reply);
        }

        // An outcome the classifier does not answer by name is the one it stands for: a claimed fix is what the reply says.
        reply.OutcomeIn = correction.Outcome switch
        {
            ReviewReplyIntent.FixClaimed => ["fixed"],
            ReviewReplyIntent.FixedOrWillFix => ["fixed", "will_fix"],
            _ => [ReviewReplyIntents.OutcomeName(correction.Outcome)],
        };
        reply.Standing = correction.StandingInstruction;
        reply.ScopeIn = correction is { StandingInstruction: true, Scope: { } scope } ? [ReviewReplyIntents.Scopes[(int)scope].Value] : [];
        return c;
    }
}
