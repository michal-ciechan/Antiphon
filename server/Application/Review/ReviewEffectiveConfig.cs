using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Layers;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #178: one piece of a resolved prompt and the layer that wrote it: <see cref="Layer"/> wrote the text (or the anchored section
/// it sits in), <see cref="PatchedBy"/> are the anchored patches applied to it since (<c>append by team acme/payments@sha12</c>), and
/// <see cref="SetBy"/> is the layer whose text the run reads there (the last patcher, else the writer).
/// </summary>
public sealed record ReviewPromptSegment(string Text, string Layer, string? Anchor = null)
{
    public IReadOnlyList<string> PatchedBy { get; init; } = [];

    public string SetBy => PatchedBy.Count > 0 ? ReviewEffectiveConfig.PatcherLayer(PatchedBy[^1]) : Layer;

    /// <summary>The sections of <paramref name="document"/> as rendered (comment markers dropped), each with its layer.</summary>
    public static IReadOnlyList<ReviewPromptSegment> Of(ReviewPromptDocument document) => document.Sections
        .Where(s => s.Rendered.Length > 0)
        .Select(s => new ReviewPromptSegment(s.Rendered, s.Layer, s.Anchor) { PatchedBy = s.PatchedBy })
        .ToList();

    /// <summary><paramref name="content"/> cut at each mark (in order); a mark carries the layer of the text from it to the next.</summary>
    public static IReadOnlyList<ReviewPromptSegment> Slice(string content, IReadOnlyList<(int At, ReviewPromptSegment Segment)> marks)
    {
        var ordered = marks.Select((m, i) => (m.At, m.Segment, i)).OrderBy(m => m.At).ThenBy(m => m.i).ToList();
        var segments = new List<ReviewPromptSegment>();
        for (var i = 0; i < ordered.Count; i++)
        {
            var start = Math.Clamp(ordered[i].At, 0, content.Length);
            var end = i + 1 < ordered.Count ? Math.Clamp(ordered[i + 1].At, start, content.Length) : content.Length;
            if (end > start)
                segments.Add(ordered[i].Segment with { Text = content[start..end] });
        }

        return segments;
    }
}

/// <summary>GitHub #178: one layer of the stack a run or preview read, with where it lives and a link to its commit.</summary>
public sealed record ReviewEffectiveLayer(string Label, string Kind)
{
    public string? Name { get; init; }
    public string? Repo { get; init; }
    public string? Path { get; init; }
    public string? Sha { get; init; }
    public string? Ref { get; init; }
    public bool? Pinned { get; init; }
    public string? Hash { get; init; }
    public int? Files { get; init; }
    public string? Selected { get; init; }
    public bool? Candidate { get; init; }

    /// <summary>The commit on the code host (GitHub), or null.</summary>
    public string? Link { get; init; }
}

/// <summary>GitHub #178: one field of a resolved check and the layer that set it.</summary>
public sealed record ReviewEffectiveField(string Field, string Value, string SetBy);

/// <summary>
/// GitHub #178: one resolved check: what the layers did to it (<see cref="Action"/>: <c>default</c>, <c>added</c>, <c>replaced</c>,
/// <c>patched</c> or <c>disabled</c>), the layer whose definition the run reads (<see cref="Layer"/>) and the one it replaced, the file
/// and its link, who patched it, each field with the layer that set it, and the lock state of the override that touches it.
/// </summary>
public sealed record ReviewEffectiveCheck(string Id, string Title, string Category, string Severity, string Status, bool RequiresHuman,
    string? Model, string Layer, string Action, string Source)
{
    public string? Replaced { get; init; }
    public string? File { get; init; }
    public string? Link { get; init; }
    public string PromptHash { get; init; } = "";
    public string? DerivedFrom { get; init; }
    public IReadOnlyList<string> PatchedBy { get; init; } = [];
    public IReadOnlyList<ReviewEffectiveField> Fields { get; init; } = [];
    public string? Lock { get; init; }

    /// <summary>GitHub #179: the guard that locks this check for the layers below it (<c>lockChecks SEC-* by org acme@sha12</c>); null for none.</summary>
    public string? Guard { get; init; }
}

/// <summary>
/// GitHub #178: one resolved prompt (the reviewer brief, the reviewer instructions, a check's prompt, a state template): its text as the
/// run reads it (anchor markers dropped), cut into segments by the layer that set each, the layers it reads, what each anchored patch
/// did, and the lock state of its patches. The reviewer brief is rendered with a neutral request (the run identity is blank); the final
/// prompt a model received is #181's view.
/// </summary>
public sealed record ReviewEffectivePrompt(string Target, string Title, string Text, IReadOnlyList<ReviewPromptSegment> Segments)
{
    public IReadOnlyList<string> Layers { get; init; } = [];
    public IReadOnlyList<ReviewPromptPatchRecord> Patches { get; init; } = [];
    public bool Conflict { get; init; }
    public string? Lock { get; init; }
    public string Hash { get; init; } = "";
}

/// <summary>
/// GitHub #178: one node of the effective workflow graph and the layer that added, changed or took it out (<see cref="Change"/>:
/// <c>default</c>, <c>added</c>, <c>inserted</c>, <c>replaced</c>, <c>overridden</c>, <c>set</c>, <c>skipped</c>, <c>removed</c>).
/// </summary>
public sealed record ReviewEffectiveNode(string Id, string Kind, string? Run, string? Description, string Change, string Layer)
{
    public string? Section { get; init; }
    public string? Lock { get; init; }
    public IReadOnlyDictionary<string, object?>? Params { get; init; }

    /// <summary>GitHub #179: the guard that locks this node (<c>lockNodes verify by org acme@sha12</c>); null for none.</summary>
    public string? Guard { get; init; }
}

/// <summary>
/// GitHub #179: the guards in force for a run or preview (each with the layer that set it) and every change they refused or model route
/// they raised, with the layer that tried: the run used the guarded value for each and the layers' other changes.
/// </summary>
public sealed record ReviewEffectiveGuards(IReadOnlyList<ReviewGuardRule> Rules, IReadOnlyList<ReviewGuardDecision> Decisions)
{
    public static readonly ReviewEffectiveGuards None = new([], []);
}

/// <summary>GitHub #178: the graph a run started on (or a preview would), node by node, its edges and what happened to the layers' overlays.</summary>
public sealed record ReviewEffectiveWorkflow(string Name, string Hash, Guid? RevisionId, IReadOnlyList<ReviewEffectiveNode> Nodes,
    IReadOnlyList<string> Edges, IReadOnlyList<string> Notes);

/// <summary>GitHub #178: one reviewer routing rule (<c>categories</c>, <c>paths</c> or <c>chainFallback</c>) and the layer that set it.</summary>
public sealed record ReviewEffectiveModelRule(string Section, string Key, string Route, string SetBy);

/// <summary>
/// GitHub #178: the model a check resolves to (<see cref="Kind"/> tier, chain or profile) and the rule that chose it (<see cref="Rule"/>:
/// <c>check</c> front matter, <c>folder</c> glob, <c>category</c> row, or the <c>severity</c> rule) with its key and the layer that set it.
/// </summary>
public sealed record ReviewEffectiveModelRow(string CheckId, string Category, string Kind, string Name, string Rule, string? RuleKey, string SetBy)
{
    public string? Fallback { get; init; }
    public string? Group { get; init; }

    /// <summary>GitHub #179: why a guard's minimum tier raised this route (the guard, the layers, the route it replaced); null when none did.</summary>
    public string? Guard { get; init; }
}

/// <summary>GitHub #178: a reviewer group of a run (its latest grouping) and the tier and route it ran on.</summary>
public sealed record ReviewEffectiveModelGroup(string Key, string Tier, string Route, IReadOnlyList<string> CheckIds);

/// <summary>GitHub #178: the model routing table: per check, the rules with their layers, and (for a run) its groups.</summary>
public sealed record ReviewEffectiveModels(IReadOnlyList<ReviewEffectiveModelRow> Checks, IReadOnlyList<ReviewEffectiveModelRule> Rules,
    IReadOnlyList<ReviewEffectiveModelGroup> Groups, IReadOnlyList<string> Problems);

/// <summary>GitHub #178: the effective policy (GitHub #160): each value with its source layer.</summary>
public sealed record ReviewEffectiveConfigPolicy(string Hash, string Source, bool Stamped, JsonObject Policy, IReadOnlyList<ReviewPolicyValue> Values,
    IReadOnlyList<ReviewPolicyAppliedLayer> Layers, IReadOnlyList<string> Warnings)
{
    /// <summary>GitHub #196: the risk tier the change is in (its reason, the files that put it there, what its policy did); null when none is declared.</summary>
    public ReviewRiskTierOutcome? RiskTier { get; init; }

    public static ReviewEffectiveConfigPolicy Of(ReviewResolvedPolicy resolved, bool stamped) =>
        new(resolved.Hash, resolved.Source, stamped, resolved.Policy, resolved.Values, resolved.Layers, resolved.Warnings) { RiskTier = resolved.RiskTier };
}

/// <summary>GitHub #178: one hash per kind over the resolved values (checks, prompts, workflow, models, policy) and one over them all.</summary>
public sealed record ReviewEffectiveHashes(string ConfigHash, IReadOnlyDictionary<string, string> Kinds);

/// <summary>
/// GitHub #178: the effective review configuration of a run (<see cref="Mode"/> <c>run</c>: from its stamp, the bundles at the stamped
/// commits and its graph revision, reproducible) or of a preview (<c>preview</c>: what a run would get now, without running): every kind
/// with the layer that set each value, the lock state of every override, and the hashes. <see cref="RecordedConfigHash"/> and
/// <see cref="RecordedKinds"/> are the layer-input hashes the run's stamp records (GitHub #177), or that a run would record.
/// </summary>
public sealed class ReviewEffectiveConfigDto
{
    public required string Mode { get; init; }
    public Guid? RunId { get; init; }
    public required ReviewHost Host { get; init; }
    public required string Repo { get; init; }
    public string? BaseSha { get; init; }
    public IReadOnlyList<string> ChangedPaths { get; init; } = [];
    public string? Team { get; init; }
    public string? TeamReason { get; init; }
    public IReadOnlyList<ReviewFacetChoice> Facets { get; init; } = [];
    public IReadOnlyList<ReviewFacetChoice> SkippedFacets { get; init; } = [];
    public required IReadOnlyList<ReviewEffectiveLayer> Layers { get; init; }
    public required ReviewEffectiveHashes Hashes { get; init; }
    public string? RecordedConfigHash { get; init; }
    public IReadOnlyDictionary<string, string>? RecordedKinds { get; init; }
    public string? WorkflowHash { get; init; }
    public string? PolicyHash { get; init; }
    public required IReadOnlyList<ReviewEffectiveCheck> Checks { get; init; }
    public string CheckSources { get; init; } = "";
    public required IReadOnlyList<ReviewEffectivePrompt> Prompts { get; init; }
    public required ReviewEffectiveWorkflow Workflow { get; init; }
    public required ReviewEffectiveModels Models { get; init; }
    public required ReviewEffectiveConfigPolicy Policy { get; init; }
    public IReadOnlyList<ReviewLayerItemState> Items { get; init; } = [];
    public IReadOnlyList<string> Drift { get; init; } = [];
    public IReadOnlyList<string> Problems { get; init; } = [];

    /// <summary>GitHub #179: the guards in force and what each refused or raised.</summary>
    public ReviewEffectiveGuards Guards { get; init; } = ReviewEffectiveGuards.None;

    /// <summary>GitHub #181: what the final prompt view renders the reviewer prompts from; not part of the response.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    internal ReviewFinalPromptInputs? PromptInputs { get; init; }
}

/// <summary>
/// GitHub #181: the resolved pieces a reviewer's final prompt is assembled from, as the run (or a preview) resolved them: the checks, the
/// reviewer instructions with their segments, the layers' prompt patches, the bundles, the guards, and where the repo layer was read.
/// </summary>
internal sealed record ReviewFinalPromptInputs(IReadOnlyList<ReviewCheck> Checks, ReviewerInstructions Instructions, ReviewPromptPatchSet? PatchSet,
    IReadOnlyList<ReviewBundle> Bundles, ReviewGuardSet Guards, CodeHostBinding Binding, string BaseSha, string RepoLabel);

/// <summary>
/// GitHub #178: <c>POST /api/review-config/preview</c>: the configuration a run of <see cref="Repo"/> would get now, with the repo layer
/// read at <see cref="BaseSha"/> (none without it), <see cref="ChangedPaths"/> for facet selection and policy paths, an optional
/// <see cref="Team"/> and forced or excluded facets, candidate layer bundles (an eval variant's <c>bundles</c>), a named workflow
/// revision and policy overrides, as on a run request. With <see cref="PrNumber"/>, the pull request's base SHA and changed files are
/// read from the code host where the request gives none, as intake reads them.
/// </summary>
public sealed record ReviewConfigPreviewRequest(string Repo, ReviewHost Host = ReviewHost.GitHub, string? BaseSha = null,
    IReadOnlyList<string>? ChangedPaths = null, string? Team = null, IReadOnlyList<string>? Facets = null, IReadOnlyList<string>? ExcludeFacets = null,
    IReadOnlyList<ReviewBundleOverride>? Bundles = null, Guid? WorkflowRevisionId = null, JsonObject? PolicyOverrides = null,
    string? RepoPolicyYaml = null, string? RepositoryKey = null, int? PrNumber = null);

/// <summary>GitHub #178: one side of a configuration diff: a run (its stamp) or a preview.</summary>
public sealed record ReviewConfigDiffSide(Guid? RunId = null, ReviewConfigPreviewRequest? Preview = null);

/// <summary>GitHub #178: <c>POST /api/review-config/diff</c>: two runs, two previews, or one of each.</summary>
public sealed record ReviewConfigDiffRequest(ReviewConfigDiffSide? Left, ReviewConfigDiffSide? Right);

/// <summary>GitHub #178: one kind's hash on each side.</summary>
public sealed record ReviewConfigKindDiff(string Kind, string? Left, string? Right, bool Changed);

/// <summary>GitHub #178: one value that differs (<see cref="Change"/> <c>added</c>, <c>removed</c> or <c>changed</c>), with the layer that set it on each side.</summary>
public sealed record ReviewConfigChange(string Kind, string Key, string Change, string? Left, string? Right, string? LeftSetBy, string? RightSetBy);

/// <summary>GitHub #178: what differs between two effective configurations, kind by kind and value by value.</summary>
public sealed record ReviewConfigDiffDto(string Left, string Right, bool Same, IReadOnlyList<ReviewConfigKindDiff> Kinds, IReadOnlyList<ReviewConfigChange> Changes);

/// <summary>GitHub #178: the pure parts of the effective configuration view: layer kinds, links, checks, workflow nodes, models, hashes and the diff.</summary>
public static class ReviewEffectiveConfig
{
    public const string RunMode = "run";
    public const string PreviewMode = "preview";

    /// <summary>The layer kinds of the view, lowest first.</summary>
    public const string SystemLayer = "system";
    public const string InstanceLayer = "instance";
    public const string RunLayer = "run";

    public static readonly IReadOnlyList<string> KindNames = ["checks", "prompts", "workflow", "models", "policy"];

    /// <summary>The layer a patch record names: <c>append by team acme/payments@sha12</c> and <c>prompt patched by x (append prompt)</c> give the label after <c>by</c>.</summary>
    public static string PatcherLayer(string patchedBy)
    {
        var at = patchedBy.IndexOf(" by ", StringComparison.Ordinal);
        var rest = at < 0 ? patchedBy : patchedBy[(at + 4)..];
        var paren = rest.IndexOf(" (", StringComparison.Ordinal);
        return (paren < 0 ? rest : rest[..paren]).Trim();
    }

    /// <summary>
    /// The kind of layer a label names: <c>system</c> (built-in brief, seed checks, the default graph and policy), <c>instance</c> (instance
    /// settings and files, pinned sources, stored graph policy), <c>org</c>, <c>team</c>, <c>facet</c>, <c>repo</c> or <c>run</c>.
    /// </summary>
    public static string KindOf(string? label)
    {
        var text = (label ?? "").Trim();
        if (text.Length == 0 || text is ReviewPromptAnchors.BuiltIn or "seed" or "default" or SystemLayer)
            return SystemLayer;
        foreach (var kind in ReviewLayerKinds.All)
        {
            if (text == kind || text.StartsWith(kind + " ", StringComparison.Ordinal) || text.StartsWith(kind + "@", StringComparison.Ordinal))
                return kind;
        }

        return text is RunLayer or "overrides" || text.StartsWith("run ", StringComparison.Ordinal) ? RunLayer : InstanceLayer;
    }

    public static string? CommitLink(ReviewHost host, string? repo, string? sha) =>
        host == ReviewHost.GitHub && repo is { } r && r.Contains('/') && sha is { Length: > 0 } ? $"https://github.com/{r}/commit/{sha}" : null;

    public static string? FileLink(ReviewHost host, string? repo, string? sha, string? path) =>
        host == ReviewHost.GitHub && repo is { } r && r.Contains('/') && sha is { Length: > 0 } && path is { Length: > 0 }
            ? $"https://github.com/{r}/blob/{sha}/{path.TrimStart('/')}"
            : null;

    public static string Sha(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ReplaceLineEndings("\n"))));

    /// <summary>
    /// The resolved checks, each with what the layers did to it and the layer of every field. <paramref name="definers"/> gives, per check
    /// id, the layers that define it in layer order (the last is the one the run reads); <paramref name="patches"/> each layer's
    /// <c>checks.patch.yaml</c> with its position (a patch only counts at or after the definition the run reads).
    /// </summary>
    public static IReadOnlyList<ReviewEffectiveCheck> Checks(IReadOnlyList<ReviewCheck> checks, Func<string, IReadOnlyList<(string Layer, int Order)>> definers,
        IReadOnlyList<(string Layer, int Order, ReviewChecksPatch Patch)> patches, Func<ReviewCheck, string> layerOf,
        Func<ReviewCheck, (string? File, string? Link)> fileOf, IReadOnlyList<ReviewLayerItemState> items)
    {
        var rows = new List<ReviewEffectiveCheck>();
        foreach (var check in checks.OrderBy(c => c.Id, StringComparer.Ordinal))
        {
            var layer = layerOf(check);
            var defined = definers(check.Id);
            var order = defined.Count > 0 ? defined[^1].Order : int.MinValue;
            var fields = new Dictionary<string, (string Value, string SetBy)>(StringComparer.Ordinal)
            {
                ["severity"] = (check.Severity.ToString().ToLowerInvariant(), layer),
                ["status"] = (check.Status, layer),
                ["requiresHuman"] = (check.RequiresHuman ? "true" : "false", layer),
                ["model"] = (check.Model?.ToString() ?? "(routing)", layer),
                ["triggers"] = (Triggers(check.Triggers), layer),
                ["prompt"] = (check.PromptHash.Length > 12 ? check.PromptHash[..12] : check.PromptHash, layer),
            };
            foreach (var (patchLayer, patchOrder, patch) in patches.Where(p => p.Order >= order))
            {
                if (patch.Disable.Contains(check.Id, StringComparer.OrdinalIgnoreCase))
                    fields["status"] = (fields["status"].Value, patchLayer);
                if (patch.Change.TryGetValue(check.Id, out var change))
                {
                    if (change.Severity is not null)
                        fields["severity"] = (fields["severity"].Value, patchLayer);
                    if (change.RequiresHuman is not null)
                        fields["requiresHuman"] = (fields["requiresHuman"].Value, patchLayer);
                    if (change.Status is not null)
                        fields["status"] = (fields["status"].Value, patchLayer);
                    if (change.Model is not null)
                        fields["model"] = (fields["model"].Value, patchLayer);
                    if (change.Triggers is not null)
                        fields["triggers"] = (fields["triggers"].Value, patchLayer);
                }
            }

            var patchedBy = check.PatchedBy ?? [];
            if (patchedBy.LastOrDefault(p => p.StartsWith("prompt patched by ", StringComparison.Ordinal)) is { } promptPatch)
                fields["prompt"] = (fields["prompt"].Value, PatcherLayer(promptPatch));
            var action = check.Status == ReviewChecksPatch.DisabledStatus && patchedBy.Any(p => p.StartsWith("disabled by ", StringComparison.Ordinal)) ? "disabled"
                : patchedBy.Count > 0 ? "patched"
                : defined.Count > 1 ? "replaced"
                : KindOf(layer) == SystemLayer ? "default"
                : "added";
            var (file, link) = fileOf(check);
            var state = items.Where(i => (i.Kind == ReviewLockItem.ChecksKind && i.Parts.Any(p => string.Equals(p.Name, check.Id, StringComparison.OrdinalIgnoreCase)))
                    || string.Equals(i.Target, ReviewPromptTargets.Check(check.Id), StringComparison.OrdinalIgnoreCase))
                .Select(i => i.State).ToList();
            rows.Add(new ReviewEffectiveCheck(check.Id, check.Title, check.Category, fields["severity"].Value, check.Status, check.RequiresHuman,
                check.Model?.ToString(), layer, action, check.Source)
            {
                Replaced = defined.Count > 1 ? defined[^2].Layer : null,
                File = file,
                Link = link,
                PromptHash = check.PromptHash,
                DerivedFrom = check.DerivedFrom,
                PatchedBy = patchedBy,
                Fields = fields.Select(f => new ReviewEffectiveField(f.Key, f.Value.Value, f.Value.SetBy)).ToList(),
                Lock = state.Count == 0 ? null : ReviewDriftStates.Worst(state),
            });
        }

        return rows;
    }

    private static string Triggers(ReviewCheckTriggers triggers) => triggers.IsEmpty ? "(always)" : string.Join("; ", new[]
    {
        triggers.Globs.Count > 0 ? "globs " + string.Join(", ", triggers.Globs) : null,
        triggers.Languages.Count > 0 ? "languages " + string.Join(", ", triggers.Languages) : null,
        triggers.Tags.Count > 0 ? "tags " + string.Join(", ", triggers.Tags) : null,
        triggers.Symbols.Count > 0 ? "symbols " + string.Join(", ", triggers.Symbols) : null,
    }.Where(t => t is not null));

    /// <summary>
    /// A check's prompt as segments: the text with its anchors (each <c># @audience: name</c> heading a section), each section with the
    /// layer the stamp's provenance names for its anchor (who wrote it and who patched it), else the check's own layer.
    /// </summary>
    public static ReviewEffectivePrompt CheckPrompt(ReviewCheck check, string layer, ReviewPromptStampEntry? entry, IReadOnlyList<ReviewLayerItemState> items)
    {
        var text = check.Text ?? string.Join("\n", check.Sections.Select(s => $"# @{s.Audience}: {s.Name}\n{s.Body}"));
        var document = ReviewPromptAnchors.Parse(text, layer, ReviewPromptAnchors.CheckHeading);
        var segments = ReviewPromptSegment.Of(document).Select(s =>
        {
            var provenance = s.Anchor is null ? null : entry?.Sections.LastOrDefault(p => p.Anchor == s.Anchor);
            return provenance is null ? s : s with { Layer = provenance.Layer == "" ? layer : provenance.Layer, PatchedBy = provenance.PatchedBy };
        }).ToList();
        return Prompt(ReviewPromptTargets.Check(check.Id), $"Check {check.Id}: {check.Title}", document.Render(), segments, entry, items);
    }

    public static ReviewEffectivePrompt Prompt(string target, string title, string text, IReadOnlyList<ReviewPromptSegment> segments,
        ReviewPromptStampEntry? entry, IReadOnlyList<ReviewLayerItemState> items)
    {
        var states = items.Where(i => ReviewPromptTargets.Same(i.Target ?? "", target)).Select(i => i.State).ToList();
        return new ReviewEffectivePrompt(target, title, text, segments)
        {
            Layers = segments.Select(s => s.SetBy).Concat(segments.Select(s => s.Layer)).Distinct(StringComparer.Ordinal).ToList(),
            Patches = entry?.Patches ?? [],
            Conflict = entry?.Conflict ?? false,
            Lock = states.Count == 0 ? null : ReviewDriftStates.Worst(states),
            Hash = Sha(text),
        };
    }

    /// <summary>
    /// The effective graph node by node: a node an overlay changed carries its origin (<c>overlay</c>) and, in a layer stack, its layer
    /// (<c>overlayLayer</c>); one without either is the default's (<paramref name="baseLayer"/>: <c>system</c>, or a saved revision). Nodes
    /// an applied overlay skipped or removed (<paramref name="dropped"/>) are listed with the layer that took them out.
    /// </summary>
    public static ReviewEffectiveWorkflow Workflow(WorkflowDefinition graph, string hash, Guid? revisionId, string baseLayer,
        IReadOnlyList<(string Layer, string Node, string Change)> dropped, WorkflowDefinition? defaults, IReadOnlyList<string> notes,
        IReadOnlyList<ReviewLayerItemState> items)
    {
        var sectionOf = graph.Sections.SelectMany(s => s.NodeIds.Select(n => (Node: n, s.Id))).GroupBy(x => x.Node)
            .ToDictionary(g => g.Key, g => g.First().Id, StringComparer.Ordinal);
        var nodes = new List<ReviewEffectiveNode>();
        foreach (var node in graph.Nodes)
        {
            var origin = node.StringParam(ReviewWorkflowOverlay.OriginParam);
            var layer = node.StringParam(ReviewWorkflowOverlay.LayerParam) ?? (origin is null ? baseLayer : InstanceLayer);
            nodes.Add(new ReviewEffectiveNode(node.Id, node.Kind.ToString(), node.Run, node.Description, origin ?? "default", layer)
            {
                Section = sectionOf.GetValueOrDefault(node.Id),
                Lock = NodeLock(node.Id, items),
                Params = node.Params.Count == 0 ? null : node.Params,
            });
        }

        foreach (var (layer, id, change) in dropped)
        {
            if (nodes.Any(n => n.Id == id))
                continue;
            var known = defaults?.Nodes.FirstOrDefault(n => n.Id == id);
            nodes.Add(new ReviewEffectiveNode(id, known?.Kind.ToString() ?? "", known?.Run, known?.Description, change, layer) { Lock = NodeLock(id, items) });
        }

        var edges = graph.Edges.Select(e => e.Label is null ? $"{e.From} -> {e.To}" : $"{e.From}[{e.Label}] -> {e.To}").ToList();
        return new ReviewEffectiveWorkflow(graph.Name, hash, revisionId, nodes, edges, notes);
    }

    private static string? NodeLock(string node, IReadOnlyList<ReviewLayerItemState> items)
    {
        var states = items.Where(i => i.Kind == ReviewLockItem.WorkflowKind && i.Parts.Any(p => p.Name == node)).Select(i => i.State).ToList();
        return states.Count == 0 ? null : ReviewDriftStates.Worst(states);
    }

    /// <summary>
    /// The model routing table: the instance's <c>Review:Reviewers</c>, each bundle's <c>models.yaml</c> in layer order and the run's own
    /// routes, each rule with the layer that set it last, and per check the route it resolves to (or the severity rule) and why.
    /// </summary>
    /// <summary>
    /// GitHub #178: the layer that set each routing rule last (<c>categories</c>/<c>paths</c> by key, <c>chainFallback</c>): the instance's
    /// <c>Review:Reviewers</c>, each bundle's valid <c>models.yaml</c> in layer order, then the run's own routes.
    /// </summary>
    public static Dictionary<(string Section, string Key), string> ModelOrigins(ReviewReviewerSettings? instance, IReadOnlyList<ReviewBundle> bundles,
        ReviewAgentSettings agents, ReviewRunReviewerOverrides? run)
    {
        var origins = new Dictionary<(string Section, string Key), string>();
        foreach (var key in instance?.Categories.Keys ?? Enumerable.Empty<string>())
            origins[("categories", key.ToLowerInvariant())] = InstanceLayer;
        foreach (var key in instance?.Paths.Keys ?? Enumerable.Empty<string>())
            origins[("paths", key)] = InstanceLayer;
        if (!string.IsNullOrWhiteSpace(instance?.ChainFallback))
            origins[("chainFallback", "")] = InstanceLayer;
        foreach (var bundle in bundles)
        {
            var probe = new List<string>();
            if (ReviewBundleModels.Parse(bundle.File(ReviewBundleLayout.ModelsFile), bundle.Label, probe) is not { } routes)
                continue;
            if (ReviewReviewerSettingsValidator.Problems(new ReviewReviewerSettings
                {
                    Categories = new(routes.Categories, StringComparer.OrdinalIgnoreCase), Paths = new(routes.Paths, StringComparer.Ordinal),
                    ChainFallback = routes.ChainFallback,
                }, agents).Count > 0)
                continue;
            Mark(routes, bundle.Label);
        }

        if (run is { IsEmpty: false })
            Mark(run, RunLayer);
        return origins;

        void Mark(ReviewRunReviewerOverrides routes, string label)
        {
            foreach (var key in routes.Categories.Keys)
                origins[("categories", key.ToLowerInvariant())] = label;
            foreach (var key in routes.Paths.Keys)
                origins[("paths", key)] = label;
            if (!string.IsNullOrWhiteSpace(routes.ChainFallback))
                origins[("chainFallback", "")] = label;
        }
    }

    /// <summary>GitHub #179: the layer that chose <paramref name="route"/> for <paramref name="check"/> (<c>system</c> for the severity rule).</summary>
    public static string RouteLayer(ReviewCheck check, ReviewModelRoute? route, ReviewReviewerSettings? settings,
        IReadOnlyDictionary<(string Section, string Key), string> origins) => route?.Source switch
    {
        null => SystemLayer,
        ReviewModelRoute.CheckSource => check.PatchedBy?.LastOrDefault(p => p.StartsWith("changed by ", StringComparison.Ordinal)) is { } patched
            ? PatcherLayer(patched) : check.Layer,
        ReviewModelRoute.FolderSource => settings is not null && FolderRule(check, settings) is { } glob ? origins.GetValueOrDefault(("paths", glob), InstanceLayer) : InstanceLayer,
        ReviewModelRoute.CategorySource => origins.GetValueOrDefault(("categories", check.Category.ToLowerInvariant()), InstanceLayer),
        _ => InstanceLayer,
    };

    public static ReviewEffectiveModels Models(ReviewReviewerSettings? instance, IReadOnlyList<ReviewBundle> bundles, ReviewAgentSettings agents,
        ReviewRunReviewerOverrides? run, IReadOnlyList<ReviewCheck> checks, IReadOnlyDictionary<string, ReviewEffectiveCheck> rows,
        IReadOnlyList<ReviewEffectiveModelGroup> groups, ReviewGuardSet? guards = null, List<ReviewGuardDecision>? decisions = null)
    {
        var origins = ModelOrigins(instance, bundles, agents, run);
        var problems = new List<string>();
        var settings = ReviewBundleModels.Over(instance, bundles, agents, problems);
        if (run is { IsEmpty: false })
            settings = new ReviewRunOverrides { Reviewers = run }.ReviewersOver(settings);

        var rules = new List<ReviewEffectiveModelRule>();
        foreach (var (key, route) in (settings?.Categories ?? new Dictionary<string, ReviewModelRouteSettings>()).OrderBy(c => c.Key, StringComparer.Ordinal))
            rules.Add(new("categories", key, Describe(route), origins.GetValueOrDefault(("categories", key.ToLowerInvariant()), InstanceLayer)));
        foreach (var (key, route) in (settings?.Paths ?? new Dictionary<string, ReviewModelRouteSettings>()).OrderBy(c => c.Key, StringComparer.Ordinal))
            rules.Add(new("paths", key, Describe(route), origins.GetValueOrDefault(("paths", key), InstanceLayer)));
        if (!string.IsNullOrWhiteSpace(settings?.ChainFallback))
            rules.Add(new("chainFallback", "", settings.ChainFallback.Trim(), origins.GetValueOrDefault(("chainFallback", ""), InstanceLayer)));

        var groupOf = groups.SelectMany(g => g.CheckIds.Select(id => (id, g.Key))).GroupBy(x => x.id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Key, StringComparer.OrdinalIgnoreCase);
        // GitHub #179: a route below a guard's minimum tier is raised to it, and the row says by which guard and from what.
        var raised = new List<ReviewGuardDecision>();
        var guarded = ReviewGuardEnforcement.ApplyMinTiers(checks, ReviewModelRouting.ResolveAll(checks, settings), guards, agents.EffectiveTiers, raised,
            (check, route) => RouteLayer(check, route, settings, origins));
        decisions?.AddRange(raised);
        var table = new List<ReviewEffectiveModelRow>();
        foreach (var check in checks.OrderBy(c => c.Id, StringComparer.Ordinal))
        {
            var group = groupOf.GetValueOrDefault(check.Id);
            if (guarded.GetValueOrDefault(check.Id) is { Source: ReviewModelRoute.GuardSource } floor
                && raised.FirstOrDefault(d => string.Equals(d.Target, check.Id, StringComparison.OrdinalIgnoreCase)) is { } decision)
            {
                table.Add(new ReviewEffectiveModelRow(check.Id, check.Category, floor.Kind, floor.Name, ReviewModelRoute.GuardSource, decision.Guard,
                    decision.GuardLayer) { Group = group, Guard = decision.Message });
                continue;
            }

            if (ReviewModelRouting.Resolve(check, settings) is not { } route)
            {
                table.Add(new ReviewEffectiveModelRow(check.Id, check.Category, ReviewModelChoice.TierKind, ReviewModelRouting.SeverityTier([check]),
                    ReviewModelRoute.SeveritySource, check.Severity.ToString().ToLowerInvariant(), SystemLayer) { Group = group });
                continue;
            }

            var (key, setBy) = route.Source switch
            {
                ReviewModelRoute.CheckSource => ("model", rows.TryGetValue(check.Id, out var row)
                    ? row.Fields.FirstOrDefault(f => f.Field == "model")?.SetBy ?? row.Layer : InstanceLayer),
                ReviewModelRoute.FolderSource => FolderRule(check, settings!) is { } glob ? (glob, origins.GetValueOrDefault(("paths", glob), InstanceLayer)) : (null, InstanceLayer),
                ReviewModelRoute.CategorySource => (check.Category, origins.GetValueOrDefault(("categories", check.Category.ToLowerInvariant()), InstanceLayer)),
                _ => ((string?)null, InstanceLayer),
            };
            table.Add(new ReviewEffectiveModelRow(check.Id, check.Category, route.Kind, route.Name, route.Source, key, setBy)
                { Fallback = route.Fallback, Group = group });
        }

        return new ReviewEffectiveModels(table, rules, groups, problems);
    }

    private static string Describe(ReviewModelRouteSettings route) =>
        !string.IsNullOrWhiteSpace(route.Tier) ? $"tier {route.Tier.Trim()}"
        : !string.IsNullOrWhiteSpace(route.Chain) ? $"chain {route.Chain.Trim()}" + (string.IsNullOrWhiteSpace(route.Fallback) ? "" : $", fallback {route.Fallback.Trim()}")
        : !string.IsNullOrWhiteSpace(route.Profile) ? $"profile {route.Profile.Trim()}"
        : "(none)";

    /// <summary>The <c>Review:Reviewers:Paths</c> glob that routes <paramref name="check"/> (the most specific match with a model), as <see cref="ReviewModelRouting"/> picks it.</summary>
    private static string? FolderRule(ReviewCheck check, ReviewReviewerSettings settings)
    {
        var folder = ReviewModelRouting.FolderOf(check);
        return settings.Paths
            .Where(p => !string.IsNullOrWhiteSpace(p.Key) && ReviewModelRouting.GlobMatches(p.Key.Trim(), folder) && Describe(p.Value) != "(none)")
            .OrderByDescending(p => p.Key.Count(c => c is not '*' and not '?'))
            .ThenBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => p.Key).FirstOrDefault();
    }

    /// <summary>One hash per kind over the resolved values, and one over them all, so two views (a run and a preview) compare kind by kind.</summary>
    public static ReviewEffectiveHashes Hashes(IReadOnlyList<ReviewEffectiveCheck> checks, IReadOnlyList<ReviewEffectivePrompt> prompts,
        ReviewEffectiveWorkflow workflow, ReviewEffectiveModels models, ReviewEffectiveConfigPolicy policy)
    {
        var kinds = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["checks"] = Sha(string.Join("\n", checks.Select(c =>
                $"{c.Id}|{c.Category}|{c.Status}|{string.Join(",", c.Fields.Select(f => $"{f.Field}={f.Value}@{f.SetBy}"))}|{c.Layer}|{c.Action}|{c.PromptHash}"))),
            ["prompts"] = Sha(string.Join("\n", prompts.OrderBy(p => p.Target, StringComparer.Ordinal).Select(p =>
                $"{p.Target}|{p.Hash}|{string.Join(",", p.Segments.Select(s => $"{s.Anchor}@{s.SetBy}"))}"))),
            ["workflow"] = workflow.Hash,
            ["models"] = Sha(string.Join("\n", models.Checks.Select(r => $"{r.CheckId}|{r.Kind}|{r.Name}|{r.Fallback}|{r.Rule}|{r.RuleKey}|{r.SetBy}")
                .Concat(models.Rules.Select(r => $"{r.Section}|{r.Key}|{r.Route}|{r.SetBy}")))),
            ["policy"] = policy.Hash,
        };
        return new ReviewEffectiveHashes(Sha(string.Join("\n", kinds.Select(k => $"{k.Key}={k.Value}"))), kinds);
    }

    /// <summary>What differs between <paramref name="left"/> and <paramref name="right"/>: each kind's hash, then value by value.</summary>
    public static ReviewConfigDiffDto Diff(ReviewEffectiveConfigDto left, ReviewEffectiveConfigDto right)
    {
        var kinds = KindNames.Append("layers")
            .Select(k => (Kind: k, Left: k == "layers" ? LayersHash(left) : left.Hashes.Kinds.GetValueOrDefault(k),
                Right: k == "layers" ? LayersHash(right) : right.Hashes.Kinds.GetValueOrDefault(k)))
            .Select(k => new ReviewConfigKindDiff(k.Kind, k.Left, k.Right, !string.Equals(k.Left, k.Right, StringComparison.Ordinal)))
            .ToList();
        var changes = new List<ReviewConfigChange>();
        Compare("layers", Stack(left), Stack(right));
        Compare("checks", left.Checks.ToDictionary(c => c.Id, Check, StringComparer.OrdinalIgnoreCase),
            right.Checks.ToDictionary(c => c.Id, Check, StringComparer.OrdinalIgnoreCase));
        Compare("prompts", Sections(left), Sections(right));
        Compare("workflow", left.Workflow.Nodes.GroupBy(n => n.Id).ToDictionary(g => g.Key, g => Node(g.First())),
            right.Workflow.Nodes.GroupBy(n => n.Id).ToDictionary(g => g.Key, g => Node(g.First())));
        Compare("workflow", new Dictionary<string, (string, string)> { ["edges"] = (string.Join(", ", left.Workflow.Edges), "") },
            new Dictionary<string, (string, string)> { ["edges"] = (string.Join(", ", right.Workflow.Edges), "") });
        Compare("models", left.Models.Checks.ToDictionary(r => r.CheckId, Model, StringComparer.OrdinalIgnoreCase),
            right.Models.Checks.ToDictionary(r => r.CheckId, Model, StringComparer.OrdinalIgnoreCase));
        Compare("policy", left.Policy.Values.GroupBy(v => v.Path).ToDictionary(g => g.Key, g => (Json(g.First().Value), g.First().Detail ?? g.First().Source)),
            right.Policy.Values.GroupBy(v => v.Path).ToDictionary(g => g.Key, g => (Json(g.First().Value), g.First().Detail ?? g.First().Source)));
        Compare("lock", left.Items.GroupBy(i => $"{Unversioned(i.Layer)}|{i.File}|{i.Target}").ToDictionary(g => g.Key, g => (g.First().State, g.First().Layer)),
            right.Items.GroupBy(i => $"{Unversioned(i.Layer)}|{i.File}|{i.Target}").ToDictionary(g => g.Key, g => (g.First().State, g.First().Layer)));
        return new ReviewConfigDiffDto(Describe(left), Describe(right), changes.Count == 0 && kinds.All(k => !k.Changed), kinds, changes);

        void Compare(string kind, IReadOnlyDictionary<string, (string Value, string SetBy)> a, IReadOnlyDictionary<string, (string Value, string SetBy)> b)
        {
            foreach (var key in a.Keys.Union(b.Keys).Order(StringComparer.Ordinal))
            {
                var hasA = a.TryGetValue(key, out var x);
                var hasB = b.TryGetValue(key, out var y);
                if (hasA && hasB && x.Value == y.Value && x.SetBy == y.SetBy)
                    continue;
                changes.Add(new ReviewConfigChange(kind, key, !hasA ? "added" : !hasB ? "removed" : "changed",
                    hasA ? x.Value : null, hasB ? y.Value : null, hasA ? x.SetBy : null, hasB ? y.SetBy : null));
            }
        }

        static (string, string) Check(ReviewEffectiveCheck c) =>
            ($"{c.Action}; {string.Join(", ", c.Fields.Select(f => $"{f.Field} {f.Value}"))}", c.Layer);

        static (string, string) Node(ReviewEffectiveNode n) =>
            ($"{n.Change} {n.Kind} {n.Run}" + (n.Params is null ? "" : " " + Short(Sha(JsonSerializer.Serialize(n.Params.OrderBy(p => p.Key, StringComparer.Ordinal).ToDictionary(p => p.Key, p => p.Value),
                ReviewWorkflowService.GraphJsonOptions)))), n.Layer);

        static (string, string) Model(ReviewEffectiveModelRow r) =>
            ($"{r.Kind} {r.Name}{(r.Fallback is null ? "" : $" > {r.Fallback}")} from {r.Rule}{(r.RuleKey is null ? "" : $" {r.RuleKey}")}", r.SetBy);

        static Dictionary<string, (string, string)> Sections(ReviewEffectiveConfigDto view)
        {
            var sections = new Dictionary<string, (string, string)>(StringComparer.Ordinal);
            foreach (var prompt in view.Prompts)
            {
                sections[prompt.Target] = (Short(prompt.Hash), string.Join(", ", prompt.Layers));
                foreach (var segment in prompt.Segments.Where(s => s.Anchor is not null))
                    sections[$"{prompt.Target}#{segment.Anchor}"] = (Short(Sha(segment.Text)), segment.SetBy);
            }

            return sections;
        }
    }

    private static string LayersHash(ReviewEffectiveConfigDto view) =>
        Sha(string.Join("\n", view.Layers.Where(l => l.Kind is not (SystemLayer or InstanceLayer)).Select(l => $"{l.Label}|{l.Hash}")));

    private static string LayerKey(ReviewEffectiveLayer layer) => layer.Kind == ReviewLayerKinds.Repo ? "repo" : $"{layer.Kind} {layer.Name}";

    /// <summary>The bundles of a view by layer and name (a second bundle of the same facet gets <c>#2</c>), each with its label and hash.</summary>
    private static Dictionary<string, (string Value, string SetBy)> Stack(ReviewEffectiveConfigDto view) => view.Layers
        .Where(l => l.Kind is not (SystemLayer or InstanceLayer))
        .GroupBy(LayerKey, StringComparer.Ordinal)
        .SelectMany(g => g.Select((l, i) => (Key: i == 0 ? g.Key : $"{g.Key} #{i + 1}", Layer: l)))
        .ToDictionary(x => x.Key, x => ($"{x.Layer.Label} {Short(x.Layer.Hash)}", x.Layer.Label), StringComparer.Ordinal);

    /// <summary>A layer label without its commit (<c>team acme/payments@0123456789ab</c> is <c>team acme/payments</c>).</summary>
    private static string Unversioned(string label) => label.LastIndexOf('@') is > 0 and var at ? label[..at] : label;

    private static string Short(string? hash) => hash is { Length: > 12 } ? hash[..12] : hash ?? "";

    private static string Json(JsonNode? value) => value is null ? "null" : value.ToJsonString();

    private static string Describe(ReviewEffectiveConfigDto view) => view.Mode == RunMode
        ? $"run {view.RunId}"
        : $"preview {view.Repo}{(view.BaseSha is { Length: > 0 } sha ? "@" + Short(sha) : "")}{(view.Team is { } team ? " team " + team : "")}";
}
