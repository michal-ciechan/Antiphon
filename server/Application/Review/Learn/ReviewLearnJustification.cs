using System.Globalization;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Review.Learn;

/// <summary>
/// GitHub #204 (owner steer 2026-12-08: "just want the PR / commit reasoning to have enough info in it to justify in future"): the
/// justification a learn proposal's pull request and its merge commit carry, in the summary-first format of the layer re-merge (GitHub #68):
/// a summary line, then per proposal the source threads with the quoted replies, the classifier's outcome, confidence and model, the kind
/// and rationale, the layer and scope, the patch, the A/B table, the cost, and the rule that merged it without a person (or why a person
/// was needed).
/// </summary>
public static class ReviewLearnJustification
{
    /// <summary>The rule under which a passing proposal is merged without a person.</summary>
    public const string AutoMergeRule = "learn-ab-pass";

    /// <summary>Who merges under <see cref="AutoMergeRule"/>.</summary>
    public const string Actor = "antiphon:learn-ab";

    /// <summary>The provenance key of the quoted replies (kept in the proposal's provenance, not in the file it writes).</summary>
    public const string RepliesKey = "replies";

    /// <summary>The quoted reply of each signal: the finding, who replied, the thread, the outcome and the reply's text (else its instruction).</summary>
    public static List<Dictionary<string, string?>> Replies(IEnumerable<ReviewLearnSignal> signals, IReadOnlyDictionary<Guid, string?> texts) =>
        signals.Select(s => new Dictionary<string, string?>
        {
            ["finding"] = s.FindingKey,
            ["actor"] = s.ActorLogin,
            ["url"] = s.SourceUrl,
            ["outcome"] = ReviewLearnProposals.OutcomeName(s.Outcome),
            ["text"] = Cap(ReplyText(s, texts), 600),
        }).ToList();

    private static string? ReplyText(ReviewLearnSignal s, IReadOnlyDictionary<Guid, string?> texts)
    {
        var text = s.FindingEventId is { } id ? texts.GetValueOrDefault(id) : null;
        if (text is not null && ReviewThreadSync.CommentIdOf(text) is { } comment)
            text = ReviewThreadSync.ReplyBody(text, comment);
        return string.IsNullOrWhiteSpace(text) ? s.Instruction : text.Trim();
    }

    /// <summary>One quoted reply as Markdown list lines under <paramref name="indent"/>.</summary>
    public static string QuoteText(JsonElement reply, string indent)
    {
        string? Get(string name) => reply.ValueKind == JsonValueKind.Object && reply.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;
        var text = new StringBuilder().Append(indent).Append("- ").Append(Get("finding")).Append(" by ").Append(Get("actor"))
            .Append(" (").Append(Get("outcome")).Append(')').Append(Get("url") is { Length: > 0 } url ? $" on {url}" : "").AppendLine(":");
        if (Get("text") is not { Length: > 0 } said)
            text.Append(indent).AppendLine("  > (the reply's text was not recorded)");
        else
            foreach (var line in said.ReplaceLineEndings("\n").Split('\n'))
                text.Append(indent).Append("  > ").AppendLine(line);
        return text.ToString();
    }

    /// <summary>The layer a proposal is written on, its bundle and repo, and (when sent up) the signals' own layer.</summary>
    public static string LayerText(ReviewLearnProposal p)
    {
        var written = ReviewLearnPullRequests.WrittenLayer(p);
        return $"the {written} layer `{p.Layer}` in `{p.LayerRepo}`"
            + (p.TargetLayer is not null ? $" (the signals' own layer is {p.LayerKind}; Review:Learn:TargetLayer or TargetBundle sends it to the {written} layer)" : "")
            + (p.Team is { } team ? $", team `{team}`" : "")
            + $"; signals from {string.Join(", ", p.Repos.Select(r => $"`{r}`"))}";
    }

    /// <summary>What the proposal and its A/B cost, and the caps that bound the A/B.</summary>
    public static string CostText(ReviewLearnProposal p, ReviewLearnEvalSettings? eval) =>
        $"proposal ${Money(p.CostUsd)} ({p.Model ?? "no model"}); A/B estimated ${Money(p.EvalEstimateUsd)}, spent ${Money(p.EvalCostUsd)}"
        + (eval is null ? "" : $" (caps: ${Money(eval.MaxProposalUsd)} per proposal, ${Money(eval.MaxDailyUsd)} per UTC day)");

    /// <summary>The line that heads the pull request body and is the merge commit's title.</summary>
    public static string SummaryLine(string layerKind, string? layer, IReadOnlyList<ReviewLearnProposal> proposals, string? decision)
    {
        var what = proposals.Count == 1
            ? $"{proposals[0].Kind} on `{proposals[0].Target ?? proposals[0].CheckId ?? "?"}`" + (proposals[0].Summary is { Length: > 0 } s ? $" ({s})" : "")
            : $"{proposals.Count} proposals ({string.Join(", ", proposals.Select(p => p.Kind).Distinct())})";
        var signals = proposals.SelectMany(p => p.SignalIds).Distinct().Count();
        var repos = proposals.SelectMany(p => p.Repos).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var outcomes = proposals.Select(ReviewLearnEvals.OutcomeOf).ToList();
        var ab = outcomes.All(o => o is null) ? "A/B pending" : outcomes.All(o => o is { Passed: true }) ? "A/B passed with no regression" : "A/B gated";
        return $"Review learn: {what} on the {layerKind} layer{(layer is null ? "" : $" `{layer}`")}, from {signals} signal{(signals == 1 ? "" : "s")} in "
            + $"{string.Join(", ", repos)}; {ab}{(decision is null ? "" : $"; {decision}")}.";
    }

    /// <summary>
    /// How a proposal is (to be) merged: by the auto-merge rule (and the switch that allows it), or by a person and why. <paramref name="decidedBy"/>
    /// names the person who approved its gate.
    /// </summary>
    public static string MergePlan(ReviewLearnProposal p, ReviewLearnEffective switches, double minConfidence, string? decidedBy)
    {
        if (decidedBy is not null)
            return $"approved by {decidedBy} at its `LearnProposal` gate (a person was needed: {WhyPerson(p, switches)})";
        if (p.AutoMergeBlock is { } block)
            return $"a person decides: {block}";
        if (!switches.AutoMerge.Value)
            return $"a person decides: auto-merge is {switches.AutoMerge.Describe()}";
        if (!switches.EvalEnabled.Value)
            return $"a person decides: the A/B gate is {switches.EvalEnabled.Describe()}, so nothing shows the change is safe";
        return ReviewLearnEvals.OutcomeOf(p) switch
        {
            { Passed: true } => $"merged without a person by `{Actor}` under rule `{AutoMergeRule}` (the A/B passed; auto-merge {switches.AutoMerge.Describe()})",
            { } => $"a person decides: {p.EvalResult}",
            _ => $"merged without a person under rule `{AutoMergeRule}` if the A/B shows no regression of an existing must-find, must-not-post, "
                + $"must-not-suggest or direction, its new cases pass and every signal was read at confidence {Num(minConfidence)} or more "
                + $"(auto-merge {switches.AutoMerge.Describe()}); otherwise a person decides at a `LearnProposal` gate",
        };
    }

    /// <summary>Why a proposal needed a person: a guard, the A/B, or a switch.</summary>
    public static string WhyPerson(ReviewLearnProposal p, ReviewLearnEffective switches) =>
        p.AutoMergeBlock
        ?? (ReviewLearnEvals.OutcomeOf(p) is { Passed: false } ? p.EvalResult : null)
        ?? (p.EvalResult is { } result && !result.StartsWith("A/B passed", StringComparison.Ordinal) ? result : null)
        ?? (!switches.AutoMerge.Value ? $"auto-merge is {switches.AutoMerge.Describe()}" : null)
        ?? (!switches.EvalEnabled.Value ? $"the A/B gate is {switches.EvalEnabled.Describe()}" : null)
        ?? "the proposal was approved before the A/B decided";

    /// <summary>The decision line of an auto-merge under <see cref="AutoMergeRule"/>.</summary>
    public static string AutoMergeDecision(ReviewLearnEffective switches, double minConfidence) =>
        $"merged without a person by `{Actor}` under rule `{AutoMergeRule}`: every proposal's A/B passed (no existing must-find, must-not-post, "
        + $"must-not-suggest or direction regressed, its new cases pass, every signal read at confidence {Num(minConfidence)} or more), none touches "
        + $"a locked or requiresHuman check, and auto-merge is {switches.AutoMerge.Describe()}";

    /// <summary>
    /// The merge (or squash) commit: the summary line with <paramref name="shortDecision"/> as its title, then <paramref name="decision"/> and
    /// the full justification as its message.
    /// </summary>
    public static CodeHostMergeCommit MergeCommit(string layerKind, string? layer, IReadOnlyList<ReviewLearnProposal> proposals, string decision,
        string shortDecision, Func<ReviewLearnProposal, string?> merge, ReviewLearnEvalSettings? eval)
    {
        var title = SummaryLine(layerKind, layer, proposals, shortDecision);
        var message = new StringBuilder().Append("Decision: ").AppendLine(decision).AppendLine()
            .Append(ReviewLearnProposals.PullRequestBody(layerKind, layer, proposals, merge, eval)).ToString().ReplaceLineEndings("\n");
        return new CodeHostMergeCommit(title.Length <= 250 ? title : title[..249] + "…", message);
    }

    private static string Money(decimal value) => value.ToString("0.####", CultureInfo.InvariantCulture);

    private static string Num(double value) => value.ToString("0.00", CultureInfo.InvariantCulture);

    private static string? Cap(string? text, int max) => text is null ? null : text.Length <= max ? text : text[..max] + "…";
}

/// <summary>
/// GitHub #204 (owner steer 2026-12-08): what the self-learning loop needs. The scheduled pass runs only with every prerequisite of what is
/// switched on: <c>Review:Layers</c>; with the A/B gate on, <c>Review:EvalSuitesPath</c> and its golden suite; with pull requests on, a
/// configured code host that can open them. A missing one skips the pass (logged once), it never fails it.
/// </summary>
public static class ReviewLearnPrerequisites
{
    /// <summary>Why the A/B cannot run at all; null when it can. Without it the A/B gate is skipped as if off (pull requests open at once).</summary>
    public static string? EvalProblem(ReviewSettings settings) => string.IsNullOrWhiteSpace(settings.EvalSuitesPath)
        ? "Review:EvalSuitesPath is not set (the A/B replays the golden set and the learn cases from there)"
        : null;

    public static bool EvalReady(ReviewSettings settings) => EvalProblem(settings) is null;

    /// <summary>The scheduled pass's missing prerequisites, each naming its setting and how to turn the part off; empty when it can run.</summary>
    public static IReadOnlyList<string> Missing(ReviewSettings settings, CodeHostRouter? router)
    {
        var learn = settings.Learn ?? new ReviewLearnSettings();
        var missing = new List<string>();
        if (settings.Layers is not { IsConfigured: true })
            missing.Add("Review:Layers is not configured (a learn proposal is a file on a layer bundle; Review:Layers:RepoBundle true reads each repo's .antiphon/review)");
        if (learn.EvalEnabledAnywhere(settings.Layers))
        {
            if (EvalProblem(settings) is { } problem)
                missing.Add($"{problem}; or turn the A/B gate off with Review:Learn:Eval:Enabled false");
            else
            {
                var golden = (learn.Eval ?? new ReviewLearnEvalSettings()).GoldenSuite.Trim();
                var folder = Path.Combine(settings.EvalSuitesPath!, golden);
                if (golden.Length == 0 || !Directory.Exists(folder))
                    missing.Add($"the golden suite '{golden}' (Review:Learn:Eval:GoldenSuite) is missing under Review:EvalSuitesPath ({folder}); "
                        + "without it an A/B cannot show that nothing regressed");
            }
        }

        var pullRequests = learn.OpenPullRequests || learn.RepoTargets.Any(e => e.OpenPullRequests == true)
            || settings.Layers is { } layers && (layers.Org?.LearnOpenPullRequests == true || layers.Teams.Values.Any(t => t.LearnOpenPullRequests == true));
        if (pullRequests && router?.PullRequestProblem() is { } host)
            missing.Add($"{host}, and learn proposals open pull requests (or set Review:Learn:OpenPullRequests false)");
        return missing;
    }
}
