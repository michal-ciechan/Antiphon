using System.Text;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review.Execution;

/// <summary>GitHub #198: one selected check as the approval rationale names it; <see cref="Status"/> is the reviewer's (null: none reported).</summary>
public sealed record ApprovalDetailCheck(string Id, string Title, ReviewSeverity Severity, string? Status);

/// <summary>GitHub #198: the iteration's verify step: <see cref="Skipped"/> when it was skipped or failed and the run went on.</summary>
public sealed record ApprovalDetailVerify(bool Skipped, int Kept, int Dropped, bool Verified);

/// <summary>GitHub #198: what the structured approval rationale is built from; all of it is data the run already has.</summary>
public sealed record ApprovalDetailFacts
{
    public string? ChangeKind { get; init; }
    public IReadOnlyList<string> Categories { get; init; } = [];
    public int? Reach { get; init; }
    public int? Contract { get; init; }
    public int? Data { get; init; }
    public int? Rollback { get; init; }
    public int? Reversal { get; init; }
    public int? Exposure { get; init; }

    /// <summary>The simple-change rules that explained the change (no model review); null for a reviewed change.</summary>
    public IReadOnlyList<string>? SimpleRules { get; init; }

    /// <summary>GitHub #365: the lane checks that reviewed a simple change whose rule names them; null when no lane ran.</summary>
    public IReadOnlyList<string>? SimpleLane { get; init; }

    /// <summary>A simple change with no lane: no model review ran.</summary>
    public bool SkippedReview => SimpleRules is not null && SimpleLane is null;

    public IReadOnlyList<ApprovalDetailCheck> Checks { get; init; } = [];

    /// <summary>Whether the needs-human-approval question was answered (no) this iteration; false when the workflow has none.</summary>
    public bool GatesEvaluated { get; init; } = true;

    /// <summary>Each human-gate rule evaluated and why it did not fire (<see cref="ApprovalVerdict.Evaluated"/>).</summary>
    public IReadOnlyList<string> GateRules { get; init; } = [];

    public IReadOnlyList<string> NotChecked { get; init; } = [];
    public string PolicySource { get; init; } = "instance";
    public ReviewRiskTierOutcome? Tier { get; init; }

    /// <summary>The labelled <c>policyPaths</c> entries (GitHub #197) that applied.</summary>
    public IReadOnlyList<ReviewPolicyAppliedLayer> PathPolicies { get; init; } = [];

    public IReadOnlyList<ReviewFinding> Advice { get; init; } = [];

    /// <summary>
    /// GitHub #155 follow-up: by finding key, why an advice finding shown on its facts score does not block (the round row's
    /// <c>FactsBlock</c> rule, <see cref="ReviewRoundsPolicy.FactsBlockHold"/>); empty when the rule held none back.
    /// </summary>
    public IReadOnlyDictionary<string, string> AdviceWhy { get; init; } = new Dictionary<string, string>();

    /// <summary>GitHub #249: <c>approval.blockAtLeast: none</c>: no open finding blocked approval, so every one is advice.</summary>
    public bool NoBlock { get; init; }

    /// <summary>The iteration's verify step; null when it did not run this iteration.</summary>
    public ApprovalDetailVerify? Verify { get; init; }

    public IReadOnlyList<ReviewFact> Facts { get; init; } = [];
}

/// <summary>
/// GitHub #198: the default structured rationale on a bot approval, folded in a details block after the fixed first line and any
/// configured GitHub #117 rationale: the change (kind, categories, blast radius), the checks that ran and passed, the human-gate
/// rules evaluated and why none fired, the risk tier and path policies that applied (GitHub #196, #197), the open advice approved
/// over (GitHub #91) and the verify outcome. <c>Review:Policy:Approval:RationaleDetail</c> picks <c>minimal</c> (none),
/// <c>standard</c> (the default: counts and the notable items) or <c>full</c> (every check, rule and fact).
/// </summary>
public static class ReviewApprovalDetail
{
    public const string Minimal = "minimal";
    public const string Standard = "standard";
    public const string Full = "full";

    public static readonly IReadOnlyList<string> Levels = [Minimal, Standard, Full];

    /// <summary>The level a configured value names; null (unset) is <see cref="Standard"/>, and an unknown value is null.</summary>
    public static string? Parse(string? value) => value is null
        ? Standard
        : Levels.FirstOrDefault(level => string.Equals(level, value.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>The most notable checks the standard level names: the highest-severity ones, at most this many.</summary>
    public const int NotableChecks = 5;

    private static readonly string[] StatusOrder = ["finding", "unverified", "pass", "n/a"];

    /// <summary>
    /// Gathers the rationale's facts from the walk: the latest categorisation, this iteration's simple-change verdict, selected
    /// checks and their reviewers' statuses, the needs-human-approval verdict, the run's policy stamp and the verify step.
    /// </summary>
    public static ApprovalDetailFacts Gather(ReviewWalk walk, ApprovalVerdict? verdict, IReadOnlyList<ReviewFinding> advice,
        IReadOnlyDictionary<string, string>? adviceWhy = null)
    {
        var run = walk.Run;
        var categorised = ReviewInputResolver.Read<CategorisationOutcome>(
            walk.LatestAnywhereOf("Categorise", n => n.Status == ReviewNodeStatus.Succeeded));
        var simple = ReviewInputResolver.Read<SimpleChangeOutput>(walk.LatestOf("SimpleChange"));
        var selection = ReviewInputResolver.Read<SelectOutput>(walk.LatestOf(ReviewWorkflowSteps.SelectChecks));

        // The reviewers' per-check statuses this iteration; a check two reviewers reported keeps the more telling status.
        var agents = walk.Workflow.Nodes.Where(n => n.Kind == ReviewNodeKind.Agent).Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        var statuses = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var child in run.Nodes.Where(n => agents.Contains(n.NodeId) && n.Iteration == walk.Iteration.Iteration && n.ItemKey != null
                     && n.Status == ReviewNodeStatus.Succeeded))
        {
            foreach (var row in ReviewInputResolver.Read<ReviewerOutput>(child)?.Checks ?? [])
            {
                if (!statuses.TryGetValue(row.CheckId, out var known) || Rank(row.Status) < Rank(known))
                    statuses[row.CheckId] = row.Status;
            }
        }

        var checks = (selection?.Candidates ?? []).Where(c => c.Selected)
            .Select(c => new ApprovalDetailCheck(c.Id, c.Title, c.Severity, statuses.GetValueOrDefault(c.Id))).ToList();

        ApprovalDetailVerify? verify = null;
        if (walk.LatestOf("VerifyFindings") is { } verifyRow)
        {
            var skipped = verifyRow.Status is ReviewNodeStatus.Skipped or ReviewNodeStatus.FailedContinued;
            var output = ReviewInputResolver.Read<VerifyOutput>(verifyRow);
            verify = new ApprovalDetailVerify(skipped || output is null, output?.Kept.Count ?? 0, output?.Dropped.Count ?? 0, output?.Verified ?? false);
        }

        return new ApprovalDetailFacts
        {
            ChangeKind = categorised?.ChangeKind,
            Categories = run.Categories,
            Reach = run.BlastReach,
            Contract = run.BlastExternalContract,
            Data = run.BlastData,
            Rollback = run.BlastRollbackAtRelease,
            Reversal = run.BlastReversalAfterMonths,
            Exposure = run.BlastExposure,
            SimpleRules = simple is { Simple: true } ? simple.RuleIds : null,
            SimpleLane = simple is { Simple: true, Lane.Count: > 0 } ? simple.Lane : null,
            Checks = checks,
            GatesEvaluated = verdict is not null,
            GateRules = verdict?.Evaluated ?? [],
            NotChecked = verdict?.NotChecked ?? [],
            PolicySource = verdict?.PolicySource ?? "instance",
            Tier = ReviewPolicyLayering.RiskTierOf(run.EffectivePolicy),
            PathPolicies = ReviewPolicyLayering.LabelledLayersOf(run.EffectivePolicy),
            Advice = advice,
            AdviceWhy = adviceWhy ?? new Dictionary<string, string>(),
            NoBlock = ReviewRoundsPolicy.NoFindingBlocks(walk.Policy.ForRepo(run.Subject.Repo).Policy),
            Verify = verify,
            Facts = verdict?.Facts?.Facts ?? [],
        };

        static int Rank(string status) => Array.IndexOf(StatusOrder, status) is var i and >= 0 ? i : StatusOrder.Length;
    }

    /// <summary>
    /// The details block for <paramref name="level"/> (<see cref="Standard"/> or <see cref="Full"/>); null for <see cref="Minimal"/>
    /// or an unknown level. Dynamic text (model output, configuration, check ids) is literal Markdown.
    /// </summary>
    public static string? Render(ApprovalDetailFacts facts, string? level, ReviewCheckLinks? links = null)
    {
        var full = string.Equals(level, Full, StringComparison.Ordinal);
        if (!full && !string.Equals(level, Standard, StringComparison.Ordinal))
            return null;
        // GitHub #202: with a public base URL each check id is a link to its detail page.
        var mentions = links?.Body();
        var text = new StringBuilder("<details>\n<summary>").Append(Headline(facts)).Append("</summary>\n\n");
        text.Append("- **Change:** ").Append(Change(facts)).Append('\n');
        text.Append("- **Checks:** ").Append(Checks(facts, full, mentions)).Append('\n');
        if (full)
        {
            foreach (var check in facts.Checks.OrderByDescending(c => c.Severity).ThenBy(c => c.Id, StringComparer.Ordinal))
                text.Append("  - ").Append(mentions?.Link(check.Id) ?? L(check.Id)).Append(" · ").Append(L(check.Title)).Append(" · ")
                    .Append(check.Severity.ToString().ToLowerInvariant()).Append(" · ").Append(check.Status is { } s ? L(s) : "no status reported").Append('\n');
        }

        if (!facts.GatesEvaluated)
            text.Append("- **Human-gate rules:** not evaluated (the workflow asks no needs-human-approval question)\n");
        else if (full)
        {
            text.Append("- **Human-gate rules** (policy: ").Append(L(facts.PolicySource)).Append("): none fired\n");
            foreach (var rule in facts.GateRules)
                text.Append("  - ").Append(L(rule)).Append('\n');
            foreach (var skipped in facts.NotChecked)
                text.Append("  - not checked: ").Append(L(skipped)).Append('\n');
        }
        else
        {
            text.Append("- **Human-gate rules** (policy: ").Append(L(facts.PolicySource)).Append("): none fired");
            if (facts.GateRules.Count > 0)
                text.Append(": ").Append(string.Join("; ", facts.GateRules.Select(L)));
            text.Append('\n');
        }

        text.Append("- **Path policy:** ").Append(PathPolicy(facts, full)).Append('\n');
        text.Append("- **Advice:** ").Append(Advice(facts)).Append('\n');
        text.Append("- **Verify:** ").Append(Verify(facts)).Append('\n');
        if (full && facts.Facts.Count > 0)
            text.Append("- **Facts:** ").Append(string.Join("; ", facts.Facts.Select(f => $"{L(f.Key)} {L(f.Text)} ({L(f.Source)})"))).Append('\n');
        return text.Append("\n</details>").ToString();
    }

    private static string Headline(ApprovalDetailFacts facts)
    {
        var kind = facts.ChangeKind is { Length: > 0 } changeKind ? L(changeKind) : facts.SimpleRules is not null ? "simple change" : "uncategorised change";
        var checks = facts.Checks.Count == 0
            ? facts.SkippedReview ? "no model review" : "no checks ran"
            : $"{facts.Checks.Count(c => c.Status == "pass")} of {facts.Checks.Count} checks passed";
        return $"Why Antiphon approved: {kind} · {checks} · {(facts.GatesEvaluated ? "no human-gate rule fired" : "human-gate rules not evaluated")}";
    }

    private static string Change(ApprovalDetailFacts facts)
    {
        var parts = new List<string>();
        if (facts.ChangeKind is { Length: > 0 } kind)
            parts.Add(L(kind));
        if (facts.SimpleRules is { } rules)
            parts.Add($"simple change ({string.Join(", ", rules.Select(L))})"
                + (facts.SimpleLane is { } lane ? $", reviewed by its lane ({string.Join(", ", lane.Select(L))})" : ""));
        parts.Add("categories: " + (facts.Categories.Count == 0 ? "none" : string.Join(", ", facts.Categories.Select(L))));
        int?[] scores = [facts.Reach, facts.Contract, facts.Data, facts.Rollback, facts.Reversal, facts.Exposure];
        parts.Add("blast radius: " + (scores.All(s => s is null) ? "not scored"
            : string.Join(", ", new[] { "reach", "contract", "data", "rollback", "reversal", "exposure" }
                .Zip(scores, (name, score) => $"{name} {(score is { } value ? value.ToString(System.Globalization.CultureInfo.InvariantCulture) : "?")}"))));
        return string.Join(" · ", parts);
    }

    private static string Checks(ApprovalDetailFacts facts, bool full, ReviewCheckLinks.Mentions? mentions = null)
    {
        if (facts.Checks.Count == 0)
            return facts.SkippedReview ? "none: a simple change takes no model review" : "none selected";
        var count = (string status) => facts.Checks.Count(c => c.Status == status);
        var text = new StringBuilder($"{facts.Checks.Count} ran, {count("pass")} passed");
        if (count("n/a") is > 0 and var na)
            text.Append($", {na} not applicable");
        if (count("finding") is > 0 and var raised)
            text.Append($", {raised} raised findings that do not block");
        if (count("unverified") is > 0 and var unverified)
            text.Append($", {unverified} unverified");
        if (facts.Checks.Count(c => c.Status is null) is > 0 and var unknown)
            text.Append($", {unknown} reported no status");
        if (!full)
        {
            var notable = facts.Checks.Where(c => c.Severity >= ReviewSeverity.Major).OrderByDescending(c => c.Severity)
                .ThenBy(c => c.Id, StringComparer.Ordinal).Take(NotableChecks).ToList();
            if (notable.Count > 0)
                text.Append("; notable: ").Append(string.Join(", ", notable.Select(c => $"{mentions?.Mention(c.Id) ?? L(c.Id)} ({c.Severity.ToString().ToLowerInvariant()}, {(c.Status is { } s ? L(s) : "no status")})")));
        }
        return text.ToString();
    }

    private static string PathPolicy(ApprovalDetailFacts facts, bool full)
    {
        Func<string, string> link = r => ReviewLayerLabel.HttpLink(r) is { } url ? $"[ref]({url})" : L(r);
        var parts = new List<string>();
        if (facts.Tier is { } tier)
        {
            if (full)
                parts.Add(tier.Sentence(L, link));
            else
            {
                var line = new StringBuilder("risk tier '").Append(L(tier.Tier)).Append('\'').Append(tier.AliasText(L));
                if (tier.IsDefault && !tier.Applied)
                    line.Append(" (the default)");
                if (tier.Label.Reason is { } reason)
                    line.Append(": ").Append(L(reason));
                if (tier.Effect is { } effect)
                    line.Append("; ").Append(L(effect));
                parts.Add(line.ToString());
            }
        }

        foreach (var layer in facts.PathPolicies)
        {
            if (full)
                parts.Add(layer.AppliedSentence(L, link) ?? "");
            else
            {
                var name = layer.Label?.Name ?? layer.Detail ?? layer.Key;
                parts.Add($"path policy '{L(name)}'" + (layer.Label?.Reason is { } reason ? $": {L(reason)}" : ""));
            }
        }

        return parts.Count == 0 ? "none applied" : string.Join(" · ", parts.Where(p => p.Length > 0));
    }

    /// <summary>GitHub #155 follow-up: advice the FactsBlock rule held back names why it does not block.</summary>
    private static string Advice(ApprovalDetailFacts facts) => facts.Advice.Count == 0
        ? "none open"
        : $"approved over {facts.Advice.Count} open {(facts.Advice.Count == 1 ? "finding" : "findings")} "
          + (facts.NoBlock ? "as advice, since approval.blockAtLeast is none ("
              : !facts.Advice.Any(f => facts.AdviceWhy.ContainsKey(f.Key)) ? "below the approval bar ("
              : facts.Advice.Count == 1 ? "that does not block (" : "that do not block (")
          + string.Join(facts.AdviceWhy.Count > 0 ? "; " : ", ", facts.Advice.Select(f => $"{L(f.Key)} {f.Severity.ToString().ToLowerInvariant()}"
              + (facts.AdviceWhy.GetValueOrDefault(f.Key) is { } why ? $": {why}" : ""))) + "), listed above";

    private static string Verify(ApprovalDetailFacts facts) => facts.Verify switch
    {
        null => facts.SkippedReview ? "not run: a simple change takes no model review" : "not run this iteration",
        { Skipped: true } => "the findings were not verified (no verifier is configured, or it failed)",
        { Kept: 0, Dropped: 0, Verified: false } => "nothing to verify",
        var v => $"{v.Kept + v.Dropped} findings checked: {v.Kept} kept, {v.Dropped} disproved and dropped"
            + (v.Verified ? "" : "; the verifier could not answer for some"),
    };

    private static string L(string value) => ReviewSummaryRenderer.Literal(value);
}
