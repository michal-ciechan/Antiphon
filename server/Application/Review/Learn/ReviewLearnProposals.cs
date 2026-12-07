using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Layers;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Antiphon.Server.Application.Review.Learn;

/// <summary>GitHub #191: a learn proposal's states (<see cref="ReviewLearnProposal.Status"/>).</summary>
public static class ReviewLearnStatuses
{
    public const string Proposed = "proposed";

    /// <summary>In an open pull request, waiting for the A/B eval gate (GitHub #192, <see cref="ReviewLearnEvalService"/>) to start.</summary>
    public const string AwaitingEval = "awaiting-eval";

    public const string Refused = "refused";
    public const string Failed = "failed";
    public const string Promoted = "promoted";

    /// <summary>GitHub #192: the A/B variants are running.</summary>
    public const string Evaluating = "evaluating";

    /// <summary>GitHub #192: the A/B passed; the pull request waits for its other proposals (or a person, without auto-merge).</summary>
    public const string Passed = "passed";

    /// <summary>GitHub #192: its pull request was merged (by the gate, or after a person approved).</summary>
    public const string Merged = "merged";

    /// <summary>GitHub #192: the A/B, its budget or a low classifier confidence routed it to a <c>LearnProposal</c> gate.</summary>
    public const string Gated = "gated";

    /// <summary>GitHub #192: a person approved (rejected) its <c>LearnProposal</c> gate.</summary>
    public const string Approved = "approved";

    public const string Rejected = "rejected";

    /// <summary>The states of a change that is on its way in or in (it counts for promotion on its layer); a gated one waits for a person.</summary>
    public static readonly IReadOnlyList<string> Open = [Proposed, AwaitingEval, Evaluating, Passed, Approved, Merged];

    /// <summary>
    /// The states that keep the same change from being promoted to this layer again (a gated one waits for its person); <see cref="Open"/>
    /// ones also count for promotion from this layer.
    /// </summary>
    public static bool Live(string status) => Open.Contains(status) || status is Promoted or Gated;
}

/// <summary>GitHub #191: the changes a learn proposal can make.</summary>
public static class ReviewLearnKinds
{
    public const string DoNotFlag = "do-not-flag";
    public const string Example = "example";
    public const string ContextNote = "context-note";
    public const string Severity = "severity";
    public const string NewCheck = "new-check";

    public static readonly IReadOnlyList<string> All = [DoNotFlag, Example, ContextNote, Severity, NewCheck];
}

/// <summary>GitHub #191: one group of learn signals: the same check, path and repo, and the narrowest layer that covers their scope.</summary>
public sealed record ReviewLearnGroup(string Repo, string? CheckId, string? PathGlob, string LayerKind, IReadOnlyList<ReviewLearnSignal> Signals)
{
    public string Key => $"{Repo}|{CheckId}|{PathGlob}";

    /// <summary>The newest signal's run: the configuration the change is checked against.</summary>
    public Guid RunId => Signals.OrderByDescending(s => s.CreatedAt).First().RunId;
}

/// <summary>GitHub #191: proposals of one layer whose normalised change repeats enough to be proposed one layer up.</summary>
public sealed record ReviewLearnPromotion(string Key, string? Team, string ToLayer, IReadOnlyList<ReviewLearnProposal> From);

/// <summary>
/// GitHub #191: the parts of the learn workflow that read no database and call no model: which signals count, how they group, the
/// normalised change, the file each kind writes (with its provenance), what a guard refuses, promotion by repetition, and the pull
/// request's body.
/// </summary>
public static class ReviewLearnProposals
{
    public const string PatchPrefix = "learn-";
    public const string NewCheckFolder = "checks/learn/";
    public const string AwaitingEvalText = "Awaiting the eval gate (GitHub #192): the A/B table is posted on this pull request when it is scored.";

    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, WriteIndented = false };

    private static bool IsDismissal(ReviewReplyIntent outcome) =>
        outcome is ReviewReplyIntent.FalsePositive or ReviewReplyIntent.ByDesign or ReviewReplyIntent.WrongDirection;

    private static bool IsStanding(ReviewLearnSignal s) =>
        (s.StandingInstruction || s.Outcome == ReviewReplyIntent.StandingInstruction) && s.Scope != ReviewInstructionScope.PullRequest;

    /// <summary>
    /// The signals a change can come from: per reply, the latest reading (a person's correction replaces the classifier's), and only
    /// dismissals (false positive, by design, wrong direction) and standing instructions beyond the pull request.
    /// </summary>
    public static IReadOnlyList<ReviewLearnSignal> Effective(IEnumerable<ReviewLearnSignal> signals) => signals
        .GroupBy(s => s.FindingEventId ?? s.Id)
        .Select(g => g.OrderByDescending(s => s.CreatedAt).First())
        .Where(s => IsDismissal(s.Outcome) || IsStanding(s))
        .ToList();

    /// <summary>
    /// The signals grouped by repo, check and path. A group is proposed for when it has a standing instruction, or at least
    /// <paramref name="minDismissals"/> dismissals; its layer is the team when a signal's scope is the team, else the repo.
    /// </summary>
    public static IReadOnlyList<ReviewLearnGroup> Group(IEnumerable<ReviewLearnSignal> signals, int minDismissals) => signals
        .GroupBy(s => (s.Repo, Check: s.CheckId ?? "", Path: s.Scope == ReviewInstructionScope.Path ? s.ScopePath ?? "" : ""))
        .Where(g => g.Any(IsStanding) || g.Count(s => IsDismissal(s.Outcome)) >= Math.Max(1, minDismissals))
        .Select(g => new ReviewLearnGroup(g.Key.Repo, g.Key.Check.Length == 0 ? null : g.Key.Check, g.Key.Path.Length == 0 ? null : g.Key.Path,
            g.Any(s => s.Scope == ReviewInstructionScope.Team) ? ReviewLayerKinds.Team : ReviewLayerKinds.Repo,
            g.OrderBy(s => s.CreatedAt).ToList()))
        .OrderBy(g => g.Signals.Max(s => s.CreatedAt))
        .ToList();

    /// <summary>The outcome's name as the classifier answers it (<c>false_positive</c>).</summary>
    public static string OutcomeName(ReviewReplyIntent outcome) =>
        (int)outcome < ReviewReplyIntents.Outcomes.Count ? ReviewReplyIntents.Outcomes[(int)outcome].Value : outcome.ToString();

    /// <summary>The classifier's answer on one signal, for the provenance: <c>F1 by dana: standing_instruction, scope repo (model jev-1 via decisions-default, p=0.91)</c>.</summary>
    public static string ClassifierAnswer(ReviewLearnSignal s)
    {
        var text = new StringBuilder($"{s.FindingKey} by {s.ActorLogin}: {OutcomeName(s.Outcome)}");
        if (s.StandingInstruction)
            text.Append(", standing");
        if (s.Scope is { } scope)
            text.Append(", scope ").Append(scope.ToString().ToLowerInvariant()).Append(s.ScopePath is { } path ? $" {path}" : "");
        text.Append(" (").Append(s.Classifier);
        if (s.Model is { } model)
            text.Append(' ').Append(model);
        if (s.Chain is { } chain)
            text.Append(" via ").Append(chain);
        if (s.Confidence is { } p)
            text.Append(", p=").Append(p.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture));
        return text.Append(')').ToString();
    }

    /// <summary>
    /// The normalised change: the kind, the check and the change in lower-case words (the agent's <c>normalized</c> statement, else the text).
    /// The same key in several repos (teams) is the repetition promotion counts.
    /// </summary>
    public static string NormalizedKey(string kind, string? checkId, string? normalized, string text)
    {
        var words = new StringBuilder();
        foreach (var c in (string.IsNullOrWhiteSpace(normalized) ? text : normalized).ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(c))
                words.Append(c);
            else if (words.Length > 0 && words[^1] != ' ')
                words.Append(' ');
        }

        var key = $"{kind}|{checkId?.ToUpperInvariant()}|{words.ToString().Trim()}";
        return key.Length <= 500 ? key : key[..500];
    }

    /// <summary>
    /// Where a prompt-text change goes: the check that posted the findings (a do-not-flag line or a context note in its <c>prompt</c>
    /// section, an example in its <c>examples</c> section when it has one), or, with no check, the reviewer brief's <c>do-not-flag</c> or
    /// <c>how-to-review</c> section.
    /// </summary>
    public static (string Target, string Anchor, string Text) PromptChange(string kind, string? checkId, IReadOnlyList<string> checkAnchors, string? pathGlob,
        string text)
    {
        var scoped = pathGlob is null ? text.Trim() : $"In `{pathGlob}`: {text.Trim()}";
        if (checkId is null)
            return kind == ReviewLearnKinds.DoNotFlag
                ? (ReviewPromptTargets.ReviewerBrief, ReviewBriefAnchors.DoNotFlag, "- " + scoped)
                : (ReviewPromptTargets.ReviewerBrief, ReviewBriefAnchors.HowToReview, "- " + scoped);
        var prompt = checkAnchors.Contains("prompt") ? "prompt" : checkAnchors.FirstOrDefault() ?? "prompt";
        return kind switch
        {
            ReviewLearnKinds.DoNotFlag => (ReviewPromptTargets.Check(checkId), prompt, "Do not flag: " + scoped),
            ReviewLearnKinds.Example => (ReviewPromptTargets.Check(checkId), checkAnchors.Contains("examples") ? "examples" : prompt, scoped),
            _ => (ReviewPromptTargets.Check(checkId), prompt, "Context: " + scoped),
        };
    }

    /// <summary>The anchors of a check's text (its <c># @audience: name</c> headings and comment markers).</summary>
    public static IReadOnlyList<string> CheckAnchors(string? checkText) => checkText is null ? []
        : ReviewPromptAnchors.Parse(checkText, "", ReviewPromptAnchors.CheckHeading).Sections.Select(s => s.Anchor).OfType<string>().Distinct().ToList();

    /// <summary>The provenance recorded on the patch (GitHub #177): the proposal, its signals and threads, the classifier's answers, the model and prompt version, the eval result.</summary>
    public static Dictionary<string, object?> Provenance(ReviewLearnProposal proposal, IReadOnlyList<ReviewLearnSignal> signals) => new()
    {
        ["learnProposal"] = proposal.Id.ToString(),
        ["learnRun"] = proposal.LearnRunId.ToString(),
        ["signals"] = proposal.SignalIds.Select(id => id.ToString()).ToList(),
        ["threads"] = proposal.SourceThreads.ToList(),
        ["classifier"] = signals.Select(ClassifierAnswer).ToList(),
        ["model"] = proposal.Model,
        ["chain"] = proposal.Chain,
        ["promptVersion"] = proposal.PromptVersion,
        ["promotedFrom"] = proposal.PromotedFrom.Count == 0 ? null : proposal.Repos.ToList(),
        ["eval"] = proposal.EvalResult ?? "awaiting (GitHub #192)",
    };

    public static string ProvenanceJson(Dictionary<string, object?> provenance) => JsonSerializer.Serialize(provenance, Json);

    /// <summary>The provenance as YAML lines under <c>provenance:</c> (each value a JSON scalar or flow list, which YAML reads as is).</summary>
    private static string ProvenanceYaml(Dictionary<string, object?> provenance, string indent)
    {
        var text = new StringBuilder();
        foreach (var (key, value) in provenance.Where(p => p.Value is not null))
            text.Append(indent).Append(key).Append(": ").Append(JsonSerializer.Serialize(value, Json)).Append('\n');
        return text.ToString();
    }

    /// <summary>The anchored patch (GitHub #176) that appends <paramref name="text"/> to <paramref name="anchor"/> of <paramref name="target"/>, with its provenance in the front matter.</summary>
    public static string PatchText(string target, string anchor, string text, Dictionary<string, object?> provenance) =>
        $"---\npatches: {target}\nprovenance:\n{ProvenanceYaml(provenance, "  ")}---\n@append {anchor}\n{text.ReplaceLineEndings("\n").Trim('\n')}\n";

    /// <summary>
    /// The layer's <c>checks.patch.yaml</c> (GitHub #174) with <paramref name="checkId"/>'s severity set, keeping what the file already
    /// holds; the provenance is a comment above it. Null with why when the existing file does not read.
    /// </summary>
    public static string ChecksPatchText(string? existing, string checkId, ReviewSeverity severity, Dictionary<string, object?> provenance, out string? problem)
    {
        problem = null;
        YamlMappingNode root;
        try
        {
            root = string.IsNullOrWhiteSpace(existing) ? new YamlMappingNode() : ReviewBundleYaml.Root(StripComments(existing)) ?? new YamlMappingNode();
        }
        catch (Exception ex) when (ex is YamlException or FormatException)
        {
            problem = $"the layer's {ReviewBundleLayout.ChecksPatchFile} does not read: {ex.Message}";
            return "";
        }

        if (ReviewBundleYaml.Child(root, "change") is not YamlMappingNode change)
        {
            change = new YamlMappingNode();
            root.Children[new YamlScalarNode("change")] = change;
        }

        var key = change.Children.Keys.OfType<YamlScalarNode>().FirstOrDefault(k => string.Equals(k.Value, checkId, StringComparison.OrdinalIgnoreCase))
            ?? new YamlScalarNode(checkId);
        if (!change.Children.TryGetValue(key, out var node) || node is not YamlMappingNode fields)
        {
            fields = new YamlMappingNode();
            change.Children[key] = fields;
        }

        fields.Children[new YamlScalarNode("severity")] = new YamlScalarNode(severity.ToString().ToLowerInvariant());
        using var writer = new StringWriter();
        new YamlStream(new YamlDocument(root)).Save(writer, assignAnchors: false);
        var yaml = writer.ToString().ReplaceLineEndings("\n");
        if (yaml.EndsWith("...\n", StringComparison.Ordinal))
            yaml = yaml[..^4];
        var header = new StringBuilder();
        foreach (var line in ExistingComments(existing))
            header.Append(line).Append('\n');
        header.Append("# GitHub #191 learn proposal ").Append(provenance["learnProposal"]).Append(" (").Append(checkId).Append(" severity) provenance: ")
            .Append(ProvenanceJson(provenance)).Append('\n');
        return header + yaml.TrimEnd('\n') + "\n";
    }

    private static string StripComments(string text) => string.Join('\n', text.ReplaceLineEndings("\n").Split('\n').Where(l => !l.TrimStart().StartsWith('#')));

    private static IEnumerable<string> ExistingComments(string? text) => (text ?? "").ReplaceLineEndings("\n").Split('\n')
        .TakeWhile(l => l.TrimStart().StartsWith('#'));

    /// <summary>A new candidate check (design 9) from a missed issue or a standing instruction: <c>shadow</c> (evaluated, never posted) once merged.</summary>
    public static string NewCheckText(string id, string title, ReviewSeverity severity, string prompt, string? pathGlob, string why,
        Dictionary<string, object?> provenance)
    {
        var triggers = pathGlob is null ? "{}" : $"{{ globs: [{JsonSerializer.Serialize(pathGlob, Json)}] }}";
        return $"---\nid: {id}\ntitle: {JsonSerializer.Serialize(title, Json)}\nseverity: {severity.ToString().ToLowerInvariant()}\nflags: []\n"
            + $"status: shadow\nrequiresHuman: false\ntriggers: {triggers}\nprovenance:\n{ProvenanceYaml(provenance, "  ")}---\n"
            + $"# @model: Prompt\n{prompt.ReplaceLineEndings("\n").Trim('\n')}\n# @humans: Why this check exists\n{why.ReplaceLineEndings("\n").Trim('\n')}\n"
            + "# @maintainers: Rationale\nProposed by the learn workflow (GitHub #191) from the threads in its provenance.\n";
    }

    /// <summary>A check id the learn agent may create: letters, digits and '-', at most 64.</summary>
    public static bool IsCheckId(string? id) => id is { Length: > 0 and <= 64 } && char.IsAsciiLetterOrDigit(id[0])
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

    /// <summary>
    /// GitHub #179 for learn: why the change may not be made, or null. A learn proposal on an existing check never weakens a locked check
    /// (<c>lockChecks</c>, any layer) or a check that gates on a person (<c>requiresHuman</c>): every text change to such a check (a do-not-flag
    /// line, an example, a context note) and every lower severity is refused; only a higher severity is not. A new check weakens nothing.
    /// Prompt anchor locks and the rest of #179 are applied when the patch is checked against the layers as if merged.
    /// </summary>
    public static (string Guard, string Why)? Refusal(ReviewGuardSet? guards, ReviewCheck? check, string kind, ReviewSeverity? severity)
    {
        if (check is null || kind == ReviewLearnKinds.NewCheck)
            return null;
        var weakens = !(kind == ReviewLearnKinds.Severity && severity is { } raised && raised > check.Severity);
        if (!weakens)
            return null;
        if (guards?.LockedCheck(check.Id, ReviewGuardSet.RunIndex) is { } locked)
            return ($"{locked.Describe()} (set by {locked.Layer})",
                $"check {check.Id} is locked by {locked.Layer} ({locked.Describe()}); a learn proposal may not weaken it ({kind}).");
        if (check.RequiresHuman)
        {
            var rule = guards?.HumanRaiseOnly(check.Id, ReviewGuardSet.RunIndex);
            return (rule is null ? $"requiresHuman {check.Id}" : $"{rule.Describe()} (set by {rule.Layer})",
                $"check {check.Id} gates on a person (requiresHuman); a learn proposal may not weaken that gate ({kind}).");
        }

        return null;
    }

    /// <summary>
    /// Promotion by repetition (design 13, D-32): proposals of <paramref name="fromLayer"/> whose normalised change was seen in at least
    /// <paramref name="threshold"/> repos of one team (repo to team) or teams (team to org), with no live proposal for it one layer up yet.
    /// </summary>
    public static IReadOnlyList<ReviewLearnPromotion> Promotions(IEnumerable<ReviewLearnProposal> proposals, string fromLayer, int threshold)
    {
        var all = proposals.ToList();
        var toLayer = fromLayer == ReviewLayerKinds.Repo ? ReviewLayerKinds.Team : ReviewLayerKinds.Org;
        var live = all.Where(p => p.LayerKind == fromLayer && ReviewLearnStatuses.Open.Contains(p.Status)).ToList();
        var higher = all.Where(p => p.LayerKind == toLayer && ReviewLearnStatuses.Live(p.Status)).ToList();
        var result = new List<ReviewLearnPromotion>();
        if (fromLayer == ReviewLayerKinds.Repo)
        {
            foreach (var group in live.Where(p => p.Team is not null).GroupBy(p => (p.NormalizedKey, Team: p.Team!.ToLowerInvariant())))
            {
                if (group.Select(p => p.Repo.ToLowerInvariant()).Distinct().Count() >= Math.Max(2, threshold)
                    && !higher.Any(h => h.NormalizedKey == group.Key.NormalizedKey && string.Equals(h.Team, group.Key.Team, StringComparison.OrdinalIgnoreCase)))
                    result.Add(new ReviewLearnPromotion(group.Key.NormalizedKey, group.First().Team, toLayer, group.OrderBy(p => p.CreatedAt).ToList()));
            }
        }
        else
        {
            foreach (var group in live.Where(p => p.Team is not null).GroupBy(p => p.NormalizedKey))
            {
                if (group.Select(p => p.Team!.ToLowerInvariant()).Distinct().Count() >= Math.Max(2, threshold)
                    && !higher.Any(h => h.NormalizedKey == group.Key))
                    result.Add(new ReviewLearnPromotion(group.Key, null, toLayer, group.OrderBy(p => p.CreatedAt).ToList()));
            }
        }

        return result;
    }

    /// <summary>
    /// The files of one layer's pull request: each proposal's file, and one <c>checks.patch.yaml</c> carrying every severity change of the
    /// layer (each proposal's file is the layer's file with its own change, so the later ones are applied on the first).
    /// </summary>
    public static Dictionary<string, string> PullRequestFiles(IReadOnlyList<ReviewLearnProposal> proposals)
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var p in proposals.Where(p => p.FilePath is not null && p.PatchText is not null))
        {
            if (p.Kind == ReviewLearnKinds.Severity && files.TryGetValue(p.FilePath!, out var merged) && p.CheckId is { } id
                && Enum.TryParse<ReviewSeverity>(p.Change, true, out var severity))
            {
                var provenance = JsonSerializer.Deserialize<Dictionary<string, object?>>(p.ProvenanceJson ?? "{}") ?? [];
                provenance["learnProposal"] = p.Id.ToString();
                files[p.FilePath!] = ChecksPatchText(merged, id, severity, provenance, out _);
            }
            else
                files[p.FilePath!] = p.PatchText!;
        }

        return files;
    }

    /// <summary>The pull request's body: per proposal the change and why, the evidence threads, the classifier's answers, the model and prompt version, the file; then the A/B result.</summary>
    public static string PullRequestBody(string layerKind, string? layer, IReadOnlyList<ReviewLearnProposal> proposals)
    {
        var body = new StringBuilder()
            .AppendLine($"Review learn proposals for the {layerKind} layer (`{layer}`), made by Antiphon's learn workflow (GitHub #191) from what people "
                + "said on its findings (learn signals, GitHub #190).").AppendLine();
        var n = 0;
        foreach (var p in proposals)
        {
            n++;
            body.AppendLine($"### {n}. {p.Summary ?? p.Kind}").AppendLine()
                .AppendLine($"- **Change:** {p.Kind} on `{p.Target}`{(p.Anchor is { } anchor ? $" (section `{anchor}`)" : "")}, file `{p.FilePath}`")
                .AppendLine($"- **Why:** {p.Why}");
            if (p.Repos.Count > 1)
                body.AppendLine($"- **Promoted:** the same change was proposed in {string.Join(", ", p.Repos.Select(r => $"`{r}`"))}");
            body.AppendLine("- **Evidence threads:**");
            foreach (var thread in p.SourceThreads)
                body.AppendLine($"  - {thread}");
            if (p.SourceThreads.Count == 0)
                body.AppendLine("  - (no thread link was recorded)");
            if (p.ProvenanceJson is { } json && JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json) is { } provenance
                && provenance.TryGetValue("classifier", out var answers) && answers.ValueKind == JsonValueKind.Array)
            {
                body.AppendLine("- **Classifier answers:**");
                foreach (var answer in answers.EnumerateArray())
                    body.AppendLine($"  - {answer.GetString()}");
            }

            body.AppendLine($"- **Proposed by:** {p.Model ?? "(no model)"} via `{p.Chain}`, prompt `{p.PromptVersion}`; learn proposal `{p.Id}`")
                .AppendLine().AppendLine("```" + (p.FilePath?.EndsWith(".yaml", StringComparison.Ordinal) == true ? "yaml" : "markdown"))
                .AppendLine((p.PatchText ?? "").TrimEnd()).AppendLine("```").AppendLine();
        }

        body.AppendLine("### A/B result").AppendLine();
        var results = proposals.Where(p => p.EvalResult is not null).Select(p => $"- `{p.Id.ToString("N")[..8]}`: {p.EvalResult}").ToList();
        body.AppendLine(results.Count == 0 ? AwaitingEvalText : string.Join("\n", results));
        return body.ToString().ReplaceLineEndings("\n");
    }
}
