using System.Text.Json;
using System.Text.Json.Serialization;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>The default workflow and graph validation over the contract's <c>WorkflowGraphDto</c>.</summary>
public sealed class ReviewWorkflowService
{
    private readonly Lazy<WorkflowDefinition> _default = new(ReviewWorkflowYaml.LoadDefault);
    private readonly Lazy<string> _defaultHash;

    private readonly IOptions<ReviewDecisionSettings> _decisions;
    private readonly IOptions<ReviewCompletionSettings> _completions;
    private readonly IOptions<ReviewPolicySettings> _policy;
    private readonly IOptions<ReviewSettings> _settings;
    private readonly IReviewExtensionRegistry? _extensions;
    private readonly Microsoft.Extensions.Logging.ILogger<ReviewWorkflowService> _logger;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _reported = new(StringComparer.Ordinal);

    public ReviewWorkflowService(
        IOptions<ReviewDecisionSettings> decisions,
        IOptions<ReviewCompletionSettings> completions,
        IOptions<ReviewPolicySettings> policy,
        IOptions<ReviewSettings> settings,
        Microsoft.Extensions.Logging.ILogger<ReviewWorkflowService> logger,
        IReviewExtensionRegistry? extensions = null)
    {
        _settings = settings;
        _logger = logger;
        _extensions = extensions;
        _decisions = decisions;
        _completions = completions;
        _policy = policy;
        _defaultHash = new Lazy<string>(() => _default.Value.Hash());
    }

    public WorkflowDefinition Default => _default.Value;
    public string DefaultHash => _defaultHash.Value;
    private Func<string, string?>? ResolveExtensionKind => _extensions is null ? null : _extensions.ResolveKind;

    public WorkflowGraphDto GetDefault() => ToDto(Default, revisionId: null);

    /// <summary>The step catalogue (GH-62 S3, D-6): every registered step in registry order, the gate decisions and the wait events.</summary>
    public WorkflowStepCatalogueDto GetSteps() => new(
        [.. ReviewWorkflowSteps.Names.Select(name => StepDto(name, ReviewWorkflowSteps.Find(name)!.Contract))],
        [.. ReviewGateRule.All.Select(rule => rule.Outcome)],
        Execution.ReviewDecideSteps.WaitEvents);

    private static WorkflowStepDto StepDto(string run, ReviewStepContract contract) => new(
        run, contract.Kind, contract.Outputs,
        contract.Chain is { } chain ? new WorkflowStepChainDto(chain.Family.ToString(), chain.Default) : null,
        contract.AcceptsInputs, contract.RequiredSteps ?? []);

    /// <summary>The revision name of an effective graph built from an instance overlay (GitHub #81).</summary>
    public string OverlayRevisionPrefix => Default.Name + "+overlay";

    /// <summary>
    /// The graph new runs use: the default, or the default with <c>Review:WorkflowOverlayPath</c> applied
    /// (GitHub #81). The overlay is applied to the current default every time, so an upstream change is
    /// merged in on the next run. A conflicted or invalid result is null with its reasons, logged once per
    /// overlay and default: the caller then keeps the last good effective graph.
    /// </summary>
    public (WorkflowDefinition? Workflow, string Name, WorkflowOverlayResult? Overlay) ResolveEffective()
    {
        var path = _settings.Value.WorkflowOverlayPath;
        if (string.IsNullOrWhiteSpace(path))
            return (Default, Default.Name, null);

        string text;
        try
        {
            text = File.ReadAllText(path.Trim());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Report($"read:{path}", "Review:WorkflowOverlayPath {Path} cannot be read ({Error}); runs keep the last good workflow", path, ex.Message);
            return (null, OverlayRevisionPrefix, null);
        }

        var result = ReviewWorkflowOverlay.Apply(Default, text);
        var conflicts = result.Conflicts.ToList();
        if (result.Effective is { } effective)
            conflicts.AddRange(ReviewWorkflowValidator.Validate(effective, name => ReviewWorkflowSteps.Find(name)?.Contract,
                    resolveExtensionKind: ResolveExtensionKind).Diagnostics
                .Where(d => d.Severity == WorkflowDiagnosticSeverity.Error).Select(d => d.Message));
        var name = $"{OverlayRevisionPrefix} {result.OverlayHash[..12]} on {result.BaseHash[..12]}";
        if (conflicts.Count > 0)
        {
            Report($"{result.OverlayHash}:{result.BaseHash}",
                "The workflow overlay {Path} does not apply to {Workflow} {BaseHash}: {Conflicts}. Runs keep the last good workflow until it is fixed",
                path, Default.Name, result.BaseHash[..12], string.Join("; ", conflicts));
            return (null, name, result with { Conflicts = conflicts });
        }

        if (result.Rebased)
            Report($"rebased:{result.OverlayHash}:{result.BaseHash}",
                "The workflow overlay {Path} extends {Workflow}@{Extends} and was applied to the new default {BaseHash} without conflicts",
                path, Default.Name, result.ExtendsHash!, result.BaseHash[..12]);
        return (result.Effective, name, result);
    }

    /// <summary>GitHub #174: the revision name of a graph built from the layers' overlay stack.</summary>
    public string LayersRevisionPrefix => Default.Name + "+layers";

    /// <summary>
    /// GitHub #174: the layers' workflow overlays (org, team, facets, repo), applied in layer order over <paramref name="baseline"/>
    /// (the effective default: the upstream graph with the instance overlay). A layer that conflicts or makes the graph invalid is
    /// left out with the layers after it (logged once), and the graph of the layers before it is used. The notes say, per layer,
    /// what happened.
    /// </summary>
    /// <param name="locks">GitHub #177: each layer's <c>sources.lock</c> by label: each overlay's drift state is in the items, and a
    /// <c>drifted-touched</c> overlay applies to the nodes it names as last merged.</param>
    /// <param name="guards">GitHub #179: the run's guards; an overlay operation on a node a layer above locks is refused (the rest applies),
    /// and each refusal is in <c>Guards</c>.</param>
    public (WorkflowDefinition Workflow, string Name, IReadOnlyList<string> Notes, IReadOnlyList<Layers.ReviewLayerItemState> Items,
        IReadOnlyList<Layers.ReviewGuardDecision> Guards) ResolveLayered(
        WorkflowDefinition baseline, IReadOnlyList<(string Layer, string Yaml)> overlays, IReadOnlyDictionary<string, Layers.ReviewLayerLock>? locks = null,
        Layers.ReviewGuardSet? guards = null)
    {
        var stack = ReviewWorkflowOverlay.ApplyStack(baseline, overlays, graph => ReviewWorkflowValidator.Validate(graph,
                name => ReviewWorkflowSteps.Find(name)?.Contract, resolveExtensionKind: ResolveExtensionKind).Diagnostics
            .Where(d => d.Severity == WorkflowDiagnosticSeverity.Error).Select(d => d.Message).ToList(), locks, guards);
        if (stack.StoppedAt is { } stopped)
            Report($"layers:{stopped}:{stack.Layers[^1].Result.OverlayHash}:{stack.Layers[^1].Result.BaseHash}",
                "The workflow overlay of layer {Layer} does not apply: {Conflicts}. Runs use the graph without it until it is fixed",
                stopped, string.Join("; ", stack.Layers[^1].Result.Conflicts));
        var hash = stack.Effective.Hash();
        return (stack.Effective, $"{LayersRevisionPrefix} {hash[..12]}", stack.Notes, stack.Items, stack.Guards);
    }

    /// <summary>
    /// GitHub #179: the locked nodes <paramref name="graph"/> lacks that the effective default holds (a guard's <c>lockNodes</c>): a graph
    /// a lower layer saved or a run chose may not drop them. Empty when it keeps every one (or no guard locks a node).
    /// </summary>
    public IReadOnlyList<Layers.ReviewGuardRule> MissingLockedNodes(WorkflowDefinition graph, Layers.ReviewGuardSet? guards, int layerIndex) =>
        [.. LockedBaselineNodes(guards, layerIndex).Where(locked => graph.Node(locked.Rule.Target) is null).Select(locked => locked.Rule)];

    /// <summary>The locked definitions a candidate save drops or changes relative to the effective default.</summary>
    internal (IReadOnlyList<Layers.ReviewGuardRule> Missing, IReadOnlyList<Layers.ReviewGuardRule> Changed) LockedNodeEdits(
        WorkflowDefinition graph, Layers.ReviewGuardSet guards, int layerIndex)
    {
        var missing = new List<Layers.ReviewGuardRule>();
        var changed = new List<Layers.ReviewGuardRule>();
        foreach (var (rule, baseline) in LockedBaselineNodes(guards, layerIndex))
        {
            var candidate = graph.Node(rule.Target);
            if (candidate is null)
                missing.Add(rule);
            else if (!SameNodeDefinition(baseline, candidate))
                changed.Add(rule);
        }
        return (missing, changed);
    }

    private IEnumerable<(Layers.ReviewGuardRule Rule, WorkflowNode Node)> LockedBaselineNodes(Layers.ReviewGuardSet? guards, int layerIndex)
    {
        if (guards?.LockedNodes is not { Count: > 0 } rules)
            yield break;

        var baseline = ResolveEffective().Workflow ?? Default;
        foreach (var group in rules.Where(rule => rule.LayerIndex < layerIndex).GroupBy(rule => rule.Target, StringComparer.Ordinal))
        {
            if (baseline.Node(group.Key) is { } node)
                yield return (group.First(), node);
        }
    }

    private static bool SameNodeDefinition(WorkflowNode baseline, WorkflowNode candidate)
    {
        using var baselineJson = JsonDocument.Parse(Layers.ReviewLayerDrift.NodeText(baseline));
        using var candidateJson = JsonDocument.Parse(Layers.ReviewLayerDrift.NodeText(candidate));
        return JsonElement.DeepEquals(baselineJson.RootElement, candidateJson.RootElement);
    }

    private void Report(string key, string template, params object[] args)
    {
        if (_reported.TryAdd(key, 0))
            Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(_logger, template, args);
    }

    /// <summary>How a revision's graph is stored (<c>ReviewWorkflowRevisions.GraphJson</c>).</summary>
    public static readonly JsonSerializerOptions GraphJsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>A stored revision's graph as a definition, for the executor's walk.</summary>
    public static WorkflowDefinition FromStoredGraph(string graphJson) =>
        FromDto(JsonSerializer.Deserialize<WorkflowGraphDto>(graphJson, GraphJsonOptions)
            ?? throw new InvalidOperationException("The stored workflow revision holds no graph."));

    internal async Task<WorkflowDefinition> LoadPinnedAsync(AppDbContext db, Guid? revisionId, CancellationToken ct)
    {
        if (revisionId is { } id && await db.ReviewWorkflowRevisions.AsNoTracking()
            .Where(revision => revision.Id == id).Select(revision => revision.GraphJson).SingleOrDefaultAsync(ct) is { } json)
            return FromStoredGraph(json);
        return Default;
    }

    private static readonly JsonSerializerOptions CandidateJsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new CandidateNodeKindConverter() },
    };

    private const int MaxNodes = 256;
    private const int MaxEdges = 1024;
    private const int MaxSections = 256;
    private const int MaxJsonValues = 16_384;
    private const int MaxTextLength = 4096;
    // The params object is three levels below the graph root.
    private const int MaxCandidateDepth = 3 + 16;

    public static WorkflowDefinition ReadCandidate(JsonElement body)
    {
        try
        {
            if (body.ValueKind != JsonValueKind.Object)
                throw InvalidGraph();

            var remaining = MaxJsonValues;
            ValidateJson(body, 0, ref remaining);
            var graph = body.Deserialize<WorkflowGraphDto>(CandidateJsonOptions);
            if (graph is not null && graph.Nodes?.Any(node => node is null) != true
                && graph.Edges?.Any(edge => edge is null) != true
                && graph.Sections?.Any(section => section is null || section.NodeIds?.Any(id => id is null) == true) != true)
                return FromDto(graph);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            // Binding and parameter conversion both belong to the candidate's input boundary.
        }
        throw InvalidGraph();
    }

    private static BadRequestException InvalidGraph() =>
        new("Expected a workflow graph with node, edge and section objects and unique JSON keys.");

    private static void LimitCollection(JsonElement collection, string name, int limit)
    {
        if (collection.ValueKind == JsonValueKind.Array && collection.GetArrayLength() > limit)
            throw GraphLimit($"A workflow may contain at most {limit} {name}.");
    }

    private static BadRequestException GraphLimit(string detail) => new(detail, "workflow_graph_limit");

    private static void ValidateJson(JsonElement value, int depth, ref int remaining)
    {
        if (--remaining < 0)
            throw GraphLimit($"A workflow may contain at most {MaxJsonValues} JSON values.");
        if (depth > MaxCandidateDepth)
            throw new BadRequestException("Workflow parameters may nest up to 16 levels.", "workflow_parameter_limit");

        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                // The graph and graph-item DTOs bind case-insensitively. Parameter maps preserve case.
                var keys = new HashSet<string>(depth is 0 or 2 ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
                foreach (var property in value.EnumerateObject())
                {
                    var name = property.Name;
                    LimitText(name);
                    if (!keys.Add(name))
                        throw InvalidGraph();
                    if (depth == 0)
                    {
                        switch (name.ToLowerInvariant())
                        {
                            case "nodes": LimitCollection(property.Value, "nodes", MaxNodes); break;
                            case "edges": LimitCollection(property.Value, "edges", MaxEdges); break;
                            case "sections": LimitCollection(property.Value, "sections", MaxSections); break;
                        }
                    }
                    ValidateJson(property.Value, depth + 1, ref remaining);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in value.EnumerateArray())
                    ValidateJson(item, depth + 1, ref remaining);
                break;
            case JsonValueKind.String:
                LimitText(value.GetString()!);
                break;
        }
    }

    private static void LimitText(string value)
    {
        if (value.Length > MaxTextLength)
            throw GraphLimit($"Workflow text may contain at most {MaxTextLength} characters per value.");
    }

    public WorkflowValidationDto Validate(WorkflowDefinition definition)
    {
        var decisions = _decisions.Value.Chains;
        var completions = _completions.Value.Chains;
        var completionNames = completions.Keys.ToHashSet(completions.Comparer);
        // VerifyFindings can skip when its built-in completion chain has no provider.
        completionNames.Add(ReviewCompletionSettings.DefaultChain);
        var chains = new ReviewWorkflowChainNames(decisions.Keys.ToHashSet(decisions.Comparer), completionNames);
        var validation = ReviewWorkflowValidator.Validate(definition,
            name => ReviewWorkflowSteps.Find(name)?.Contract, chains,
            node => ReviewWorkflowPolicy.OnFailure(_policy.Value, node).Value == "continue", ResolveExtensionKind);

        var edgeIndices = new Dictionary<WorkflowEdge, int>(ReferenceEqualityComparer.Instance);
        for (var index = 0; index < definition.Edges.Count; index++)
            edgeIndices.Add(definition.Edges[index], index);

        return new WorkflowValidationDto(validation.Valid, validation.Diagnostics
            .Select(d => new WorkflowDiagnosticDto(d.Code, d.Severity.ToString(), d.Message, d.NodeIds,
                d.Edge is { } e ? new WorkflowEdgeRefDto(e.From, e.To, edgeIndices[e]) : null) { Field = d.Field })
            .ToList());
    }

    private sealed class CandidateNodeKindConverter : JsonConverter<ReviewNodeKind>
    {
        private const ReviewNodeKind Unrecognized = (ReviewNodeKind)(-1);

        public override ReviewNodeKind Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.String && reader.GetString() is { } text
                && Enum.GetNames<ReviewNodeKind>().Contains(text, StringComparer.OrdinalIgnoreCase)
                && Enum.TryParse<ReviewNodeKind>(text, true, out var kind))
                return kind;
            if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var number))
                return (ReviewNodeKind)number;
            reader.Skip();
            return Unrecognized;
        }

        public override void Write(Utf8JsonWriter writer, ReviewNodeKind value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.ToString());
    }

    public static WorkflowGraphDto ToDto(WorkflowDefinition workflow, Guid? revisionId)
    {
        var back = workflow.BackEdges();
        return new WorkflowGraphDto(
            workflow.Name,
            revisionId,
            workflow.Hash(),
            workflow.Sections.Select(s => new WorkflowSectionDto(s.Id, s.Title, s.NodeIds, s.Collapsed)).ToList(),
            workflow.Nodes.Select(n => new WorkflowNodeDto(n.Id, n.Kind, n.Run, n.Description, n.Params)).ToList(),
            workflow.Edges.Select(e => new WorkflowEdgeDto(e.From, e.To, e.Label, e.MaxIterations, back.Contains(e), e.Overflow, e.Description)).ToList());
    }

    public static WorkflowDefinition FromDto(WorkflowGraphDto graph) => new(
        string.IsNullOrWhiteSpace(graph.Name) ? "workflow" : graph.Name,
        1,
        (graph.Sections ?? []).Select(s => new WorkflowSection(s.Id, s.Title, s.NodeIds ?? [], s.Collapsed)).ToList(),
        (graph.Nodes ?? []).Select(n => new WorkflowNode(n.Id ?? "", n.Kind, n.Run, n.Description,
            (n.Params ?? new Dictionary<string, object?>()).ToDictionary(p => p.Key, p => ReviewJsonValues.ToClr(p.Value), StringComparer.Ordinal))).ToList(),
        (graph.Edges ?? []).Select(e => new WorkflowEdge(e.From ?? "", e.To ?? "", string.IsNullOrWhiteSpace(e.Label) ? null : e.Label, e.MaxIterations,
            string.IsNullOrWhiteSpace(e.Overflow) ? null : e.Overflow, e.Description)).ToList());
}
