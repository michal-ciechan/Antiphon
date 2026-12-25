using System.Text.Json;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Flows;

/// <summary>
/// What a rule or the classifier reads of a change: a PR's title, description, labels, head branch, changed paths and size, or a
/// card's title, description, labels and the paths its plan names.
/// </summary>
public sealed record FlowFacts(string Title, string? Description, IReadOnlyList<string> Labels, string? Branch, IReadOnlyList<string> Paths, int? Lines)
{
    public static readonly FlowFacts Empty = new("", null, [], null, [], null);
}

/// <summary>GitHub #237: how a change got its flow. Overrides (label, command, card) win over the agent, the hints and the default.</summary>
public static class FlowSources
{
    /// <summary>A <c>flow:&lt;name&gt;</c> label on the PR or the card.</summary>
    public const string Label = "label";

    /// <summary>The PR comment <c>/antiphon flow &lt;name&gt;</c>.</summary>
    public const string Command = "command";

    /// <summary>The card's Flow field.</summary>
    public const string Card = "card";

    /// <summary>The PR took the flow of the card that built it.</summary>
    public const string Inherited = "inherited";

    /// <summary>The intake agent picked it (D16).</summary>
    public const string Agent = "agent";

    /// <summary>The flows' <c>match</c> hints picked it (no classifier chain, or it failed).</summary>
    public const string Rules = "rules";

    /// <summary>Nothing fit, or the agent was unsure: the <c>default: true</c> flow.</summary>
    public const string Default = "default";

    public static bool IsOverride(string? source) => source is Label or Command or Card;
}

/// <summary>The flow picked for a change, how, why, and whether the pick was unsure.</summary>
public sealed record FlowPick(string Flow, string Source, string Reason, bool Unsure);

/// <summary>GitHub #237: a stage's <c>when</c> and <c>require-person</c> rules against a change.</summary>
public static partial class FlowRules
{
    /// <summary>Whether <paramref name="rule"/> matches, and what matched (or, when it does not, what it looked for).</summary>
    public static (bool Matched, string Why) Evaluate(FlowRule rule, FlowFacts facts)
    {
        var hits = new List<string>();
        foreach (var glob in rule.Paths)
        {
            var path = facts.Paths.FirstOrDefault(p => FlowParser.Glob(glob, p));
            if (path is not null)
                hits.Add($"{path} matches {glob}");
        }

        foreach (var label in rule.Labels.Where(l => facts.Labels.Contains(l, StringComparer.OrdinalIgnoreCase)))
            hits.Add($"label {label}");
        if (facts.Branch is { Length: > 0 } branch)
            hits.AddRange(rule.Branches.Where(g => FlowParser.Glob(g, branch)).Select(g => $"branch {branch} matches {g}"));
        if (rule.Size is { } size && facts.Lines is int lines && size.Matches(lines))
            hits.Add($"{lines} changed lines ({size})");
        if (hits.Count > 0)
            return (true, string.Join("; ", hits));
        var wanted = new List<string>();
        if (rule.Paths.Count > 0)
            wanted.Add($"paths {string.Join(", ", rule.Paths)}");
        if (rule.Labels.Count > 0)
            wanted.Add($"labels {string.Join(", ", rule.Labels)}");
        if (rule.Branches.Count > 0)
            wanted.Add($"branches {string.Join(", ", rule.Branches)}");
        if (rule.Size is { } s)
            wanted.Add(facts.Lines is int n ? $"size {s} ({n} lines)" : $"size {s} (size unknown)");
        return (false, wanted.Count == 0 ? "an empty rule" : $"none of {string.Join("; ", wanted)}");
    }

    /// <summary>
    /// The repo paths a plan names: backticked or bare tokens with a folder and an extension (<c>server/Domain/Card.cs</c>), or a glob
    /// (<c>**/Migrations/**</c>). D6's "a plan touching a path" reads these; a plan that names none touches none.
    /// </summary>
    public static IReadOnlyList<string> PlannedPaths(string? plan)
    {
        if (string.IsNullOrWhiteSpace(plan))
            return [];
        // A token right after '/' or ':' is part of a URL (https://host/a/b), not a repo path.
        return PathToken().Matches(plan).Where(m => m.Index == 0 || plan[m.Index - 1] is not ('/' or ':'))
            .Select(m => m.Value.Trim('`', '.', ',', ';', ':', ')', '(', '"', '\'').TrimStart('/'))
            .Where(p => p.Contains('/') && !p.StartsWith("http", StringComparison.OrdinalIgnoreCase) && !p.Contains("//"))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(500).ToList();
    }

    [GeneratedRegex(@"`?[A-Za-z0-9_.*\-]+(?:/[A-Za-z0-9_.*\-]+)+`?")]
    private static partial Regex PathToken();
}

/// <summary>
/// GitHub #237 (D16): picks a change's flow. A <c>flow:&lt;name&gt;</c> label wins; then the intake agent (the
/// <c>TeamHome:Flows:ClassifierChain</c> completion chain) reads the title, paths, labels and each flow's <c>match</c> hints; without
/// it (or when it fails) the hints are scored. An unsure pick takes the <c>default: true</c> flow and says so. Stored overrides (the
/// PR command, the card field) are applied by the caller before this runs.
/// </summary>
public sealed partial class FlowClassifier(CompletionChain chains, IOptionsMonitor<TeamHomeSettings> settings, ILogger<FlowClassifier> logger)
{
    public const string LabelPrefix = "flow:";
    private const int MaxPathsSent = 200;
    private const int MaxDescriptionSent = 2_000;

    public async Task<FlowPick> ClassifyAsync(FlowSet set, FlowFacts facts, CancellationToken ct)
    {
        var notes = new List<string>();
        if (LabelOverride(set, facts.Labels, notes) is { } labelled)
            return labelled;
        if (set.Flows.Count == 1)
            return new FlowPick(set.Flows[0].Name, FlowSources.Default, Join(notes, $"'{set.Flows[0].Name}' is the only flow."), false);

        var chain = settings.CurrentValue.Flows.ClassifierChain;
        if (!string.IsNullOrWhiteSpace(chain) && chains.IsConfigured(chain))
        {
            var agent = await AgentAsync(chain, set, facts, notes, ct);
            if (agent is not null)
                return agent with { Reason = Join(notes, agent.Reason) };
        }

        return Score(set, facts, notes);
    }

    /// <summary>A <c>flow:&lt;name&gt;</c> label naming one of the flows, or null (an unknown name is noted and ignored).</summary>
    public static FlowPick? LabelOverride(FlowSet set, IReadOnlyList<string> labels, List<string> notes)
    {
        foreach (var label in labels.Where(l => l.StartsWith(LabelPrefix, StringComparison.OrdinalIgnoreCase)))
        {
            var name = label[LabelPrefix.Length..].Trim();
            if (set.Find(name) is { } flow)
                return new FlowPick(flow.Name, FlowSources.Label, $"label {label} overrides the classifier", false);
            notes.Add($"label {label} names no flow (flows: {string.Join(", ", set.Flows.Select(f => f.Name))})");
        }

        return null;
    }

    /// <summary>The flows' <c>match</c> hints, scored: label 3, branch 3, all paths 2 (some 1), title word 1.</summary>
    public static FlowPick Score(FlowSet set, FlowFacts facts, List<string>? notes = null)
    {
        notes ??= [];
        var scored = set.Flows.Select(f => (Flow: f, Hits: Hits(f.Match, facts))).Select(x => (x.Flow, x.Hits, Score: x.Hits.Sum(h => h.Weight)))
            .OrderByDescending(x => x.Score).ThenBy(x => x.Flow.Name, StringComparer.Ordinal).ToList();
        var best = scored[0];
        if (best.Score > 0 && (scored.Count == 1 || scored[1].Score < best.Score))
            return new FlowPick(best.Flow.Name, FlowSources.Rules,
                Join(notes, $"match hints of '{best.Flow.Name}': {string.Join("; ", best.Hits.Select(h => h.Why))}"), false);
        var fallback = set.Default.Name;
        var why = best.Score > 0
            ? $"flows {string.Join(" and ", scored.TakeWhile(s => s.Score == best.Score).Select(s => $"'{s.Flow.Name}'"))} fit equally"
            : "no flow's match hints fit the title, labels, branch or paths";
        return new FlowPick(fallback, FlowSources.Default, Join(notes, $"{why}; using the default flow '{fallback}'"), true);
    }

    private static List<(int Weight, string Why)> Hits(FlowMatch match, FlowFacts facts)
    {
        var hits = new List<(int, string)>();
        foreach (var label in match.Labels.Where(l => facts.Labels.Contains(l, StringComparer.OrdinalIgnoreCase)))
            hits.Add((3, $"label {label}"));
        if (facts.Branch is { Length: > 0 } branch)
            hits.AddRange(match.Branches.Where(g => FlowParser.Glob(g, branch)).Select(g => (3, $"branch {branch} matches {g}")));
        if (match.Paths.Count > 0 && facts.Paths.Count > 0)
        {
            var matching = facts.Paths.Count(p => match.Paths.Any(g => FlowParser.Glob(g, p)));
            if (matching == facts.Paths.Count)
                hits.Add((2, $"all {matching} paths match {string.Join(", ", match.Paths)}"));
            else if (matching > 0)
                hits.Add((1, $"{matching} of {facts.Paths.Count} paths match {string.Join(", ", match.Paths)}"));
        }

        foreach (var word in match.Title.Where(w => TitleHas(facts.Title, w)))
            hits.Add((1, $"title has '{word}'"));
        return hits;
    }

    private static bool TitleHas(string title, string word) =>
        !string.IsNullOrWhiteSpace(word) && Regex.IsMatch(title, $@"(^|[^A-Za-z0-9]){Regex.Escape(word.Trim())}($|[^A-Za-z0-9])", RegexOptions.IgnoreCase);

    private async Task<FlowPick?> AgentAsync(string chain, FlowSet set, FlowFacts facts, List<string> notes, CancellationToken ct)
    {
        var flows = string.Join("\n", set.Flows.Select(f =>
            $"- {f.Name}{(f.Name == set.DefaultFlow ? " (default)" : "")}: {f.Description ?? "(no description)"}; stages {string.Join(", ", f.Stages.Select(s => s.Id))}"
            + (f.Match.IsEmpty ? "" : $"; hints: labels [{string.Join(", ", f.Match.Labels)}] branches [{string.Join(", ", f.Match.Branches)}] paths [{string.Join(", ", f.Match.Paths)}] title [{string.Join(", ", f.Match.Title)}]")));
        var description = facts.Description is { Length: > MaxDescriptionSent } d ? d[..MaxDescriptionSent] + " [truncated]" : facts.Description;
        var change = $"Title: {facts.Title}\nLabels: {string.Join(", ", facts.Labels)}\nBranch: {facts.Branch ?? "(none)"}\n"
            + $"Size: {(facts.Lines is int n ? $"{n} changed lines" : "unknown")}\nPaths ({facts.Paths.Count}):\n{string.Join("\n", facts.Paths.Take(MaxPathsSent))}"
            + $"\nDescription:\n{description ?? "(none)"}";
        var request = new CompletionRequest(
            "Pick the flow (work type) this change follows. Answer with one JSON object only, no prose: "
            + "{\"flow\": \"<one of the flow names>\", \"reason\": \"<one sentence naming what decided it>\", \"confident\": true|false}. "
            + "Say confident false when the change could fit more than one flow or none.",
            [new CompletionInput("flows", flows, "The repo's flows"), new CompletionInput("change", change, "The change")], "text")
        { CorrelationId = "flow-classify", TimeoutSeconds = 60 };
        try
        {
            var result = await chains.CompleteAsync(chain, request, ct);
            var json = JsonObjectText().Match(result.Text);
            if (!json.Success)
            {
                notes.Add("the intake agent's answer held no JSON");
                return null;
            }

            using var doc = JsonDocument.Parse(json.Value);
            var root = doc.RootElement;
            var name = root.TryGetProperty("flow", out var f) && f.ValueKind == JsonValueKind.String ? f.GetString() : null;
            var reason = root.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString()?.Trim() : null;
            var confident = !root.TryGetProperty("confident", out var c) || c.ValueKind != JsonValueKind.False;
            if (set.Find(name) is not { } flow)
            {
                notes.Add($"the intake agent named '{name}', which is not a flow");
                return null;
            }

            reason = string.IsNullOrWhiteSpace(reason) ? "no reason given" : reason.Length > 400 ? reason[..400] : reason;
            return confident
                ? new FlowPick(flow.Name, FlowSources.Agent, $"intake agent: {reason}", false)
                : new FlowPick(set.Default.Name, FlowSources.Default,
                    $"the intake agent was unsure (it leaned to '{flow.Name}': {reason}); using the default flow '{set.Default.Name}'", true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "The flow classifier chain {Chain} failed; the match hints pick instead", chain);
            notes.Add($"the intake agent failed ({ex.GetType().Name})");
            return null;
        }
    }

    private static string Join(List<string> notes, string reason) => notes.Count == 0 ? reason : $"{reason} ({string.Join("; ", notes)})";

    [GeneratedRegex(@"\{[\s\S]*\}")]
    private static partial Regex JsonObjectText();
}
