using System.Security.Cryptography;
using System.Text;
using Antiphon.Server.Application.Services;
using YamlDotNet.RepresentationModel;

namespace Antiphon.Server.Application.Review.Workflows;

/// <summary>The effective graph from an overlay, or the conflicts that stopped it, with both hashes.</summary>
public sealed record WorkflowOverlayResult(
    WorkflowDefinition? Effective,
    IReadOnlyList<string> Conflicts,
    string BaseHash,
    string OverlayHash,
    string? ExtendsHash)
{
    public bool Applied => Effective is not null && Conflicts.Count == 0;

    /// <summary>The overlay was written against another revision of the default (an upstream change since).</summary>
    public bool Rebased => ExtendsHash is { Length: > 0 } extends && !BaseHash.StartsWith(extends, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// GitHub #179: the operations a <c>lockNodes</c> guard refused (a remove, skip, replace, override or set of a locked node, or a
    /// removed edge into or out of one); the overlay's other operations applied.
    /// </summary>
    public IReadOnlyList<WorkflowGuardRefusal> Refused { get; init; } = [];

    /// <summary>GitHub #81 follow-up: the nodes this overlay's <c>skip</c> bypassed, each with the node its incoming edges now go to.</summary>
    public IReadOnlyList<WorkflowSkippedNode> Skipped { get; init; } = [];
}

/// <summary>GitHub #179: one overlay operation a guard refused: the node, the operation and the guard.</summary>
public sealed record WorkflowGuardRefusal(string Node, string Op, Layers.ReviewGuardRule Rule);

/// <summary>
/// GitHub #81 follow-up: a node an overlay's <c>skip</c> bypassed (a soft remove): its incoming edges go to <see cref="Next"/>, and the
/// run records it as skipped by <see cref="Layer"/> (<c>instance</c>, a bundle label, or <c>run</c>).
/// </summary>
public sealed record WorkflowSkippedNode(string Node, string Next, string? Layer = null)
{
    public string Describe() => Layer is null ? $"{Node} (edges go to {Next})" : $"{Node} (by {Layer}; edges go to {Next})";
}

/// <summary>GitHub #174: one layer's overlay in a stack and what it gave.</summary>
public sealed record WorkflowOverlayLayerResult(string Layer, WorkflowOverlayResult Result);

/// <summary>
/// GitHub #174: a layer overlay stack's result: the effective graph (the last good one when a layer conflicted), each layer's result
/// in order, and the layer the stack stopped at (null when every layer applied).
/// </summary>
public sealed record WorkflowOverlayStackResult(WorkflowDefinition Effective, IReadOnlyList<WorkflowOverlayLayerResult> Layers, string? StoppedAt)
{
    /// <summary>
    /// GitHub #177: each layer's overlay as a locked item: its drift state against the graph of the layers below it and what the stack
    /// did (applied, applied to the last merged nodes, left out); empty when the stack was applied without the layers' locks.
    /// </summary>
    public IReadOnlyList<Layers.ReviewLayerItemState> Items { get; init; } = [];

    /// <summary>GitHub #179: each overlay operation a guard refused, with the guard, the layer that set it and the layer that tried.</summary>
    public IReadOnlyList<Layers.ReviewGuardDecision> Guards => Layers.SelectMany(l => l.Result.Refused.Select(r =>
        Antiphon.Server.Application.Review.Layers.ReviewGuardDecision.Of(r.Rule, l.Layer, r.Node, r.Op,
            Antiphon.Server.Application.Review.Layers.ReviewGuardDecision.Refused,
            $"{l.Layer}: workflow.yaml {r.Op} {r.Node}: node '{r.Node}' is locked by {r.Rule.Layer} ({r.Rule.Describe()}); the guard refused "
            + "this operation and the node runs as the layers above set it."))).ToList();

    /// <summary>GitHub #81 follow-up: the nodes the applied layers skipped, each with its layer, in layer order.</summary>
    public IReadOnlyList<WorkflowSkippedNode> Skipped => Layers.Where(l => l.Result.Conflicts.Count == 0)
        .SelectMany(l => l.Result.Skipped.Select(s => s with { Layer = l.Layer })).ToList();

    /// <summary>GitHub #81 follow-up: the conflicts of the layer the stack stopped at; empty when every layer applied.</summary>
    public IReadOnlyList<string> StopConflicts => StoppedAt is null ? [] : Layers[^1].Result.Conflicts;

    /// <summary>One line per layer: applied, or why it was left out.</summary>
    public IReadOnlyList<string> Notes => Layers.Select(l => l.Result.Conflicts.Count == 0
        ? $"{l.Layer} workflow.yaml applied"
        : $"{l.Layer} workflow.yaml was left out (the run uses the graph without it and the layers after it): {string.Join("; ", l.Result.Conflicts)}").ToList();
}

/// <summary>
/// An instance workflow overlay (GitHub #81): changes to the default graph rather than a fork of it, so
/// an upstream change to the default is picked up by applying the overlay again. The format:
/// <code>
/// extends: pr-review@&lt;hash prefix&gt;    # the default it was written against; the hash is optional
/// add:
///   nodes: { my-node: { kind: code, run: X } }
///   edges: [ "a -> my-node" ]
/// insert:                                # a node on an existing edge: a -> node -> b
///   - { node: my-node, between: "a -> b", section: intake }
/// remove: [ node-id ]                    # the node, its edges and its section entries
/// removeEdges: [ "a[x] -> b" ]
/// override:                              # replaces the named keys of an existing node
///   node-id: { description: "...", onFailure: continue }
/// </code>
/// GitHub #174 adds, for the per-layer overlay stack:
/// <code>
/// set:                                   # one field of a node: a param, or description / run / kind
///   "verify.onFailure": stop
///   "review.params.maxReviewers": 4      # GitHub #81 follow-up: a dotted param path (params. is optional; dots go into mappings)
///   "reviewer.params.runner.labels": [review, gpu]
/// skip: [ conventions ]                  # the node is bypassed: its incoming edges go to its one successor; the run records it as skipped
/// replace:                               # the node's whole definition, keeping its id and edges
///   verify: { kind: completion, run: VerifyFindings, chain: completions-deep }
/// insert:                                # a sub-path on an existing edge: a -> n1 -> n2 -> b
///   - { nodes: [n1, n2], between: "a -> b", section: intake, definitions: { n1: {...}, n2: {...} } }
/// </code>
/// Every operation names its anchors; one that is missing in the default (a node removed or renamed
/// upstream, an edge gone) is a conflict, and a conflicted overlay yields no graph. Nodes the overlay
/// adds, inserts or overrides carry an <c>overlay</c> param so the Workflow tab can tell them apart; in a
/// layer stack (<see cref="ApplyStack"/>) they also carry <c>overlayLayer</c>, the layer that changed them last.
/// </summary>
public static class ReviewWorkflowOverlay
{
    public const string OriginParam = "overlay";

    /// <summary>GitHub #174: the layer (bundle label) whose overlay last changed a node, in a layer stack.</summary>
    public const string LayerParam = "overlayLayer";

    public static string HashOf(string overlayYaml) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(overlayYaml.ReplaceLineEndings("\n")))).ToLowerInvariant();

    /// <summary>
    /// GitHub #178: the nodes an overlay takes out of the graph (<c>skip</c>, then <c>remove</c>), which the effective graph no longer
    /// holds, so the effective configuration view can say which layer took each out; empty for an overlay that does not read.
    /// </summary>
    public static IReadOnlyList<(string Node, string Change)> Dropped(string overlayYaml)
    {
        try
        {
            if (SafeYaml.Load(overlayYaml).Documents is not [{ RootNode: YamlMappingNode root }, ..])
                return [];
            return Strings(root, "skip").Select(n => (n, "skipped")).Concat(Strings(root, "remove").Select(n => (n, "removed")))
                .Where(d => d.Item1.Length > 0).ToList();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return [];
        }
    }

    /// <summary>
    /// GitHub #174: applies each layer's overlay, in layer order, on top of <paramref name="baseline"/> (the upstream default with the
    /// instance overlay). A layer whose overlay conflicts, or whose graph <paramref name="validate"/> refuses, is left out and the stack
    /// stops there: the result is the graph of the layers before it (the last good graph), with every layer's result.
    /// </summary>
    /// <param name="locks">
    /// GitHub #177: each layer's <c>sources.lock</c> by layer label. With it, each overlay's nodes are compared with the lock first: a
    /// <c>drifted-touched</c> overlay (the upstream changed a node it names) applies to those nodes as last merged (the lock's texts),
    /// the rest of the graph following the new upstream; a <c>conflict</c> (a node it names is gone) leaves the overlay out as before.
    /// Every layer's item state is on the result.
    /// </param>
    /// <param name="guards">GitHub #179: the run's guards: an operation of a layer's overlay on a node a layer above it locks
    /// (<c>lockNodes</c>) is refused and the overlay's other operations apply.</param>
    public static WorkflowOverlayStackResult ApplyStack(WorkflowDefinition baseline, IReadOnlyList<(string Layer, string Yaml)> overlays,
        Func<WorkflowDefinition, IReadOnlyList<string>>? validate = null, IReadOnlyDictionary<string, Layers.ReviewLayerLock>? locks = null,
        Layers.ReviewGuardSet? guards = null)
    {
        var current = baseline;
        var results = new List<WorkflowOverlayLayerResult>();
        var items = new List<Layers.ReviewLayerItemState>();
        for (var i = 0; i < overlays.Count; i++)
        {
            var (layer, yaml) = overlays[i];
            var onto = current;
            Layers.ReviewLayerItemState? item = null;
            // GitHub #81 follow-up: a run's own overlay (the run layer) is not a bundle file, so no lock records it.
            if (locks is not null && layer != Layers.ReviewGuardSet.RunLayer)
            {
                var lockFile = locks.GetValueOrDefault(layer) ?? Layers.ReviewLayerLock.Empty;
                item = Layers.ReviewLayerDrift.Workflow(layer, yaml, current, lockFile);
                var kept = false;
                if (item.State == Layers.ReviewDriftStates.DriftedTouched)
                {
                    onto = Layers.ReviewLayerDrift.LastMerged(current, item, lockFile, out var restored);
                    kept = restored.Count > 0;
                    if (kept)
                        item = item with { Action = $"{Layers.ReviewDriftStates.KeptLastMerged} (nodes {string.Join(", ", restored)})" };
                }

                item = item.Action is null ? item with { Action = Layers.ReviewLayerDrift.ActionOf(item.State, kept) } : item;
            }

            var index = guards?.IndexOf(layer) ?? 0;
            var result = Apply(onto, yaml, layer, guards is { } g && g.Any(Layers.ReviewGuardKinds.Workflow) ? node => g.LockedNode(node, index) : null);
            var conflicts = result.Conflicts.ToList();
            if (result.Effective is { } effective && validate is not null)
                conflicts.AddRange(validate(effective));
            results.Add(new WorkflowOverlayLayerResult(layer, conflicts.Count == 0 ? result : result with { Effective = null, Conflicts = conflicts }));
            if (conflicts.Count > 0)
            {
                if (item is not null)
                {
                    items.Add(item with { Action = $"{Layers.ReviewDriftStates.LastGood} (the graph without this layer's workflow.yaml)" });
                    foreach (var (later, laterYaml) in overlays.Skip(i + 1).Where(o => o.Layer != Layers.ReviewGuardSet.RunLayer))
                        items.Add(Layers.ReviewLayerDrift.Workflow(later, laterYaml, current, locks!.GetValueOrDefault(later) ?? Layers.ReviewLayerLock.Empty)
                            with { Action = "left out: an earlier layer's workflow.yaml did not apply" });
                }

                return new WorkflowOverlayStackResult(current, results, layer) { Items = items };
            }

            if (item is not null)
                items.Add(item);
            current = result.Effective!;
        }

        return new WorkflowOverlayStackResult(current, results, null) { Items = items };
    }

    /// <param name="layer">GitHub #174: the layer applying this overlay in a stack; null for the instance overlay alone (#81).</param>
    /// <param name="locked">GitHub #179: the guard that locks a node for this layer, or null; an operation on a locked node is refused
    /// (<see cref="WorkflowOverlayResult.Refused"/>) and the rest of the overlay applies.</param>
    public static WorkflowOverlayResult Apply(WorkflowDefinition baseline, string overlayYaml, string? layer = null,
        Func<string, Layers.ReviewGuardRule?>? locked = null)
    {
        var guard = new NodeGuard(locked);
        var baseHash = baseline.Hash();
        var overlayHash = HashOf(overlayYaml);
        var conflicts = new List<string>();
        YamlMappingNode root;
        try
        {
            var stream = SafeYaml.Load(overlayYaml);
            root = stream.Documents.Count > 0 && stream.Documents[0].RootNode is YamlMappingNode mapping
                ? mapping
                : throw new WorkflowYamlException("The overlay must be a mapping.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new(null, [$"The overlay is not valid: {ex.Message}"], baseHash, overlayHash, null);
        }

        var (extendsName, extendsHash) = SplitExtends(Scalar(root, "extends"));
        if (extendsName is null)
            conflicts.Add("The overlay needs 'extends: <workflow>[@<hash>]'.");
        else if (!string.Equals(extendsName, baseline.Name, StringComparison.Ordinal))
            conflicts.Add($"The overlay extends '{extendsName}', not '{baseline.Name}'.");

        var nodes = baseline.Nodes.ToList();
        var edges = baseline.Edges.ToList();
        var sections = baseline.Sections.Select(s => s with { NodeIds = s.NodeIds.ToList() }).ToList();

        var unknown = root.Children.Keys.OfType<YamlScalarNode>().Select(k => k.Value ?? "")
            .Where(k => k is not ("extends" or "add" or "insert" or "remove" or "removeEdges" or "override" or "set" or "skip" or "replace"))
            .ToList();
        if (unknown.Count > 0 && layer is not null)
            conflicts.Add($"The overlay has unknown operation(s) {string.Join(", ", unknown)}; use add, insert, remove, removeEdges, override, set, skip or replace.");

        WorkflowNode Mark(WorkflowNode node, string origin) => MarkNode(node, origin, layer);
        var skipped = new List<WorkflowSkippedNode>();
        try
        {
            ApplyRemove(root, nodes, edges, sections, conflicts, guard);
            ApplyRemoveEdges(root, edges, conflicts, guard);
            ApplySkip(root, nodes, edges, sections, conflicts, guard, skipped);
            ApplyAdd(root, nodes, edges, conflicts, Mark);
            ApplyInsert(root, nodes, edges, sections, conflicts, Mark);
            ApplyReplace(root, nodes, conflicts, Mark, guard);
            ApplyOverride(root, nodes, conflicts, Mark, guard);
            ApplySet(root, nodes, conflicts, Mark, guard);
        }
        catch (WorkflowYamlException ex)
        {
            conflicts.Add(ex.Message);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // CARD-2218: any other failure is a conflict too, so the caller keeps the last good graph instead of
            // every new run failing at creation.
            conflicts.Add($"The overlay could not be applied ({ex.GetType().Name}): {ex.Message}");
        }

        var effective = conflicts.Count == 0 ? new WorkflowDefinition(baseline.Name, baseline.Version, sections, nodes, edges) : null;
        return new(effective, conflicts, baseHash, overlayHash, extendsHash) { Refused = guard.Refused, Skipped = effective is null ? [] : skipped };
    }

    /// <summary>GitHub #179: refuses an operation on a node a guard locks, recording it.</summary>
    private sealed class NodeGuard(Func<string, Layers.ReviewGuardRule?>? locked)
    {
        public List<WorkflowGuardRefusal> Refused { get; } = [];

        public bool Refuses(string node, string op)
        {
            if (locked?.Invoke(node) is not { } rule)
                return false;
            Refused.Add(new WorkflowGuardRefusal(node, op, rule));
            return true;
        }
    }

    private static void ApplyRemove(YamlMappingNode root, List<WorkflowNode> nodes, List<WorkflowEdge> edges, List<WorkflowSection> sections, List<string> conflicts,
        NodeGuard guard)
    {
        foreach (var id in Strings(root, "remove"))
        {
            if (nodes.Any(n => n.Id == id) && guard.Refuses(id, "remove"))
                continue;
            if (nodes.RemoveAll(n => n.Id == id) == 0)
            {
                conflicts.Add($"remove: node '{id}' is not in the default.");
                continue;
            }

            edges.RemoveAll(e => e.From == id || e.To == id);
            for (var i = 0; i < sections.Count; i++)
                sections[i] = sections[i] with { NodeIds = sections[i].NodeIds.Where(n => n != id).ToList() };
        }
    }

    private static void ApplyRemoveEdges(YamlMappingNode root, List<WorkflowEdge> edges, List<string> conflicts, NodeGuard guard)
    {
        if (Child(root, "removeEdges") is not YamlSequenceNode list)
            return;
        foreach (var item in list.Children)
        {
            foreach (var edge in ReviewWorkflowYaml.ParseEdgeItem(item))
            {
                // GitHub #179: an edge into or out of a locked node stays, so the node cannot be cut out of the graph.
                if (edges.Any(e => SameEdge(e, edge)) && (guard.Refuses(edge.To, $"removeEdges {Describe(edge)}") || guard.Refuses(edge.From, $"removeEdges {Describe(edge)}")))
                    continue;
                if (edges.RemoveAll(e => SameEdge(e, edge)) == 0)
                    conflicts.Add($"removeEdges: {Describe(edge)} is not in the default.");
            }
        }
    }

    /// <summary>
    /// GitHub #174: <c>skip: [id]</c> bypasses a node: it must have exactly one outgoing edge; every incoming edge then goes to that
    /// edge's target (keeping its label and limits), and the node leaves the graph and its section. GitHub #81 follow-up: each skipped
    /// node is added to <paramref name="skipped"/>, which the run records.
    /// </summary>
    private static void ApplySkip(YamlMappingNode root, List<WorkflowNode> nodes, List<WorkflowEdge> edges, List<WorkflowSection> sections, List<string> conflicts,
        NodeGuard guard, List<WorkflowSkippedNode> skipped)
    {
        foreach (var id in Strings(root, "skip"))
        {
            if (nodes.All(n => n.Id != id))
            {
                conflicts.Add($"skip: node '{id}' is not in the default.");
                continue;
            }

            if (guard.Refuses(id, "skip"))
                continue;

            var outgoing = edges.Where(e => e.From == id).ToList();
            var incoming = edges.Where(e => e.To == id).ToList();
            if (outgoing.Count != 1)
            {
                conflicts.Add($"skip: node '{id}' has {outgoing.Count} outgoing edges; only a node with one successor can be skipped (use remove or replace).");
                continue;
            }

            if (incoming.Count == 0)
            {
                conflicts.Add($"skip: node '{id}' has no incoming edge; an entry node cannot be skipped.");
                continue;
            }

            var next = outgoing[0].To;
            for (var i = 0; i < edges.Count; i++)
            {
                if (edges[i].To == id && edges[i].From != id)
                    edges[i] = edges[i] with { To = next };
            }

            edges.RemoveAll(e => e.From == id || e.To == id);
            // Two rewired edges that became the same edge keep one.
            var seen = new HashSet<(string, string, string)>();
            edges.RemoveAll(e => !seen.Add((e.From, e.To, e.Label ?? "")));
            nodes.RemoveAll(n => n.Id == id);
            for (var i = 0; i < sections.Count; i++)
                sections[i] = sections[i] with { NodeIds = sections[i].NodeIds.Where(n => n != id).ToList() };
            skipped.Add(new WorkflowSkippedNode(id, next));
        }
    }

    /// <summary>GitHub #174: <c>replace: { id: {...} }</c>: the node's whole definition (kind, run, description, params), keeping its id and edges.</summary>
    private static void ApplyReplace(YamlMappingNode root, List<WorkflowNode> nodes, List<string> conflicts, Func<WorkflowNode, string, WorkflowNode> mark,
        NodeGuard guard)
    {
        if (Child(root, "replace") is not YamlMappingNode replacements)
            return;
        foreach (var (key, value) in replacements.Children)
        {
            var id = NodeId(key, "replace");
            var index = nodes.FindIndex(n => n.Id == id);
            if (index < 0)
            {
                conflicts.Add($"replace: node '{id}' is not in the default.");
                continue;
            }

            if (guard.Refuses(id, "replace"))
                continue;
            nodes[index] = mark(ReviewWorkflowYaml.ParseNode(id, value), "replaced");
        }
    }

    /// <summary>
    /// GitHub #174: <c>set: { "node.field": value }</c>: one field of an existing node: <c>description</c>, <c>run</c>, <c>kind</c>, or
    /// any param (<c>onFailure</c>, <c>chain</c>, a gate's <c>decisions</c>). GitHub #81 follow-up: a param is also named by a dotted
    /// path, <c>node.params.name</c> (<c>review.params.maxReviewers: 4</c>, <c>verify.params.model: deep</c>), and each further dot goes
    /// into a mapping param (<c>reviewer.params.runner.labels</c>), so a layer changes one value without restating the node; the
    /// <c>params.</c> part is optional. A path through a param that is not a mapping is a conflict.
    /// </summary>
    private static void ApplySet(YamlMappingNode root, List<WorkflowNode> nodes, List<string> conflicts, Func<WorkflowNode, string, WorkflowNode> mark,
        NodeGuard guard)
    {
        if (Child(root, "set") is not YamlMappingNode fields)
            return;
        foreach (var (key, value) in fields.Children)
        {
            var path = NodeId(key, "set");
            var dot = path.IndexOf('.');
            if (dot <= 0 || dot == path.Length - 1)
                throw new WorkflowYamlException($"set: '{path}' must be 'node.field' or 'node.params.name'.");
            var (id, field) = (path[..dot], path[(dot + 1)..]);
            var index = nodes.FindIndex(n => n.Id == id);
            if (index < 0)
            {
                conflicts.Add($"set: node '{id}' is not in the default.");
                continue;
            }

            if (guard.Refuses(id, $"set {path}"))
                continue;

            var node = nodes[index];
            switch (field)
            {
                case "description":
                    node = node with { Description = (value as YamlScalarNode)?.Value };
                    break;
                case "run":
                    node = node with { Run = (value as YamlScalarNode)?.Value };
                    break;
                case "kind":
                    if (!WorkflowDefinition.TryParseKind((value as YamlScalarNode)?.Value, out var kind))
                        throw new WorkflowYamlException($"set: '{path}' names an unknown kind.");
                    node = node with { Kind = kind };
                    break;
                default:
                    var parameter = ReviewWorkflowYaml.ParseParams(new YamlMappingNode(new YamlScalarNode("value"), value))["value"];
                    node = node with { Params = SetParam(node.Params, ParamPath(path, field), parameter, path, 0) };
                    break;
            }

            nodes[index] = node.Params.ContainsKey(OriginParam) ? mark(node, node.StringParam(OriginParam)!) : mark(node, "set");
        }
    }

    /// <summary>GitHub #81 follow-up: the param path of a <c>set</c> key's field: <c>params.</c> dropped, then one name per dot.</summary>
    private static IReadOnlyList<string> ParamPath(string path, string field)
    {
        const string Prefix = "params.";
        var segments = (field.StartsWith(Prefix, StringComparison.Ordinal) ? field[Prefix.Length..] : field).Split('.');
        if (field == "params" || segments.Any(s => s.Trim().Length == 0))
            throw new WorkflowYamlException($"set: '{path}' needs a param name after the node: 'node.params.name' or 'node.params.name.key'.");
        if (segments[0] is "kind" or "run" or "description" or OriginParam or LayerParam)
            throw new WorkflowYamlException($"set: '{path}' names '{segments[0]}', which is not a param; use 'node.{segments[0]}' for kind, run or description.");
        return segments;
    }

    /// <summary><paramref name="parameters"/> with the value at <paramref name="segments"/> set; a missing mapping on the way is created.</summary>
    private static Dictionary<string, object?> SetParam(IReadOnlyDictionary<string, object?> parameters, IReadOnlyList<string> segments, object? value,
        string path, int depth)
    {
        var result = new Dictionary<string, object?>(parameters, StringComparer.Ordinal);
        var name = segments[depth];
        if (depth == segments.Count - 1)
        {
            result[name] = value;
            return result;
        }

        var inner = result.GetValueOrDefault(name) switch
        {
            null => new Dictionary<string, object?>(StringComparer.Ordinal),
            IReadOnlyDictionary<string, object?> mapping => mapping,
            _ => throw new WorkflowYamlException($"set: '{path}' goes into '{string.Join('.', segments.Take(depth + 1))}', which is not a mapping."),
        };
        result[name] = SetParam(inner, segments, value, path, depth + 1);
        return result;
    }

    private static void ApplyAdd(YamlMappingNode root, List<WorkflowNode> nodes, List<WorkflowEdge> edges, List<string> conflicts,
        Func<WorkflowNode, string, WorkflowNode> mark)
    {
        if (Child(root, "add") is not YamlMappingNode add)
            return;
        if (Child(add, "nodes") is YamlMappingNode added)
        {
            foreach (var (key, value) in added.Children)
            {
                var id = NodeId(key, "add");
                if (nodes.Any(n => n.Id == id))
                {
                    conflicts.Add($"add: node '{id}' is already in the default.");
                    continue;
                }

                nodes.Add(mark(ReviewWorkflowYaml.ParseNode(id, value), "added"));
            }
        }

        if (Child(add, "edges") is YamlSequenceNode list)
        {
            foreach (var item in list.Children)
                edges.AddRange(ReviewWorkflowYaml.ParseEdgeItem(item));
        }
    }

    /// <summary>
    /// <c>insert</c>: one node (<c>node</c> with an optional <c>definition</c>), or GitHub #174 a sub-path (<c>nodes: [n1, n2]</c> with
    /// optional <c>definitions</c>), on one existing edge: <c>a[x] -&gt; b</c> becomes <c>a[x] -&gt; n1 -&gt; n2 -&gt; b</c>.
    /// </summary>
    private static void ApplyInsert(YamlMappingNode root, List<WorkflowNode> nodes, List<WorkflowEdge> edges, List<WorkflowSection> sections,
        List<string> conflicts, Func<WorkflowNode, string, WorkflowNode> mark)
    {
        if (Child(root, "insert") is not YamlSequenceNode list)
            return;
        foreach (var item in list.Children.OfType<YamlMappingNode>())
        {
            var ids = Scalar(item, "node") is { } single ? new List<string> { single }
                : Child(item, "nodes") is YamlSequenceNode path ? path.Children.OfType<YamlScalarNode>().Select(s => s.Value ?? "").ToList()
                : throw new WorkflowYamlException("insert: each item needs 'node' (one node) or 'nodes' (a sub-path).");
            var name = string.Join(" -> ", ids);
            if (ids.Count == 0 || ids.Any(string.IsNullOrWhiteSpace) || ids.Distinct(StringComparer.Ordinal).Count() != ids.Count)
                throw new WorkflowYamlException($"insert: '{name}' needs distinct, non-empty node ids.");
            var between = Scalar(item, "between") ?? throw new WorkflowYamlException($"insert: '{name}' needs 'between: a -> b'.");
            var anchors = ReviewWorkflowYaml.ParseEdgeItem(new YamlScalarNode(between)).ToList();
            if (anchors.Count != 1)
                throw new WorkflowYamlException($"insert: '{name}' goes between one edge, 'a -> b', not '{between}'.");
            var anchor = anchors[0];
            var index = edges.FindIndex(e => SameEdge(e, anchor));
            if (index < 0)
            {
                conflicts.Add($"insert: '{name}' goes between {between}, which is not in the default.");
                continue;
            }

            var definitions = Child(item, "definitions") as YamlMappingNode;
            var placed = true;
            foreach (var id in ids)
            {
                var definition = ids.Count == 1 ? Child(item, "definition") : null;
                if (definition is null && definitions is not null && Child(definitions, id) is { } own)
                    definition = own;
                if (definition is not null)
                {
                    if (nodes.Any(n => n.Id == id))
                    {
                        conflicts.Add($"insert: node '{id}' is already in the default.");
                        placed = false;
                        continue;
                    }

                    nodes.Add(mark(ReviewWorkflowYaml.ParseNode(id, definition), "inserted"));
                }
                else if (nodes.FindIndex(n => n.Id == id) is var at and >= 0)
                {
                    nodes[at] = mark(nodes[at], "inserted");
                }
                else
                {
                    conflicts.Add($"insert: node '{id}' has no definition and is not added.");
                    placed = false;
                }
            }

            if (!placed)
                continue;

            // a[x] -> b becomes a[x] -> n1 -> ... -> nk -> b; the original edge's limits stay on the first hop.
            var original = edges[index];
            edges[index] = original with { To = ids[0] };
            for (var i = 0; i < ids.Count; i++)
                edges.Insert(index + 1 + i, new WorkflowEdge(ids[i], i + 1 < ids.Count ? ids[i + 1] : original.To, null, null, null, null));
            if (Scalar(item, "section") is { } sectionId)
            {
                var section = sections.FindIndex(s => s.Id == sectionId);
                if (section < 0)
                {
                    conflicts.Add($"insert: section '{sectionId}' for '{name}' is not in the default.");
                    continue;
                }

                var members = sections[section].NodeIds.ToList();
                var after = members.IndexOf(original.From);
                members.InsertRange(after >= 0 ? after + 1 : members.Count, ids);
                sections[section] = sections[section] with { NodeIds = members };
            }
        }
    }

    private static void ApplyOverride(YamlMappingNode root, List<WorkflowNode> nodes, List<string> conflicts, Func<WorkflowNode, string, WorkflowNode> mark,
        NodeGuard guard)
    {
        if (Child(root, "override") is not YamlMappingNode overrides)
            return;
        foreach (var (key, value) in overrides.Children)
        {
            var id = NodeId(key, "override");
            var index = nodes.FindIndex(n => n.Id == id);
            if (index < 0)
            {
                conflicts.Add($"override: node '{id}' is not in the default.");
                continue;
            }

            if (guard.Refuses(id, "override"))
                continue;

            if (value is not YamlMappingNode body)
                throw new WorkflowYamlException($"override: '{id}' must be a mapping.");
            var node = nodes[index];
            if (Scalar(body, "kind") is { } kindText)
            {
                if (!WorkflowDefinition.TryParseKind(kindText, out var kind))
                    throw new WorkflowYamlException($"override: '{id}' has unknown kind '{kindText}'.");
                node = node with { Kind = kind };
            }

            var parameters = new Dictionary<string, object?>(node.Params, StringComparer.Ordinal);
            foreach (var (name, parameter) in ReviewWorkflowYaml.ParseParams(body))
                parameters[name] = parameter;
            node = node with
            {
                Run = Scalar(body, "run") ?? node.Run,
                Description = Scalar(body, "description") ?? node.Description,
                Params = parameters,
            };
            nodes[index] = node.Params.ContainsKey(OriginParam) ? mark(node, node.StringParam(OriginParam)!) : mark(node, "overridden");
        }
    }

    /// <summary>A node id key; anything but a plain scalar is a conflict (thrown to <see cref="Apply"/>), not a cast failure.</summary>
    private static string NodeId(YamlNode key, string operation) =>
        key is YamlScalarNode scalar
            ? scalar.Value ?? ""
            : throw new WorkflowYamlException($"{operation}: a node id must be a plain name, not {key.NodeType.ToString().ToLowerInvariant()} {key}.");

    /// <summary>The node marked with its overlay origin and, in a layer stack (GitHub #174), the layer that changed it.</summary>
    private static WorkflowNode MarkNode(WorkflowNode node, string origin, string? layer)
    {
        var parameters = new Dictionary<string, object?>(node.Params, StringComparer.Ordinal) { [OriginParam] = origin };
        if (layer is not null)
            parameters[LayerParam] = layer;
        return node with { Params = parameters };
    }

    private static bool SameEdge(WorkflowEdge a, WorkflowEdge b) =>
        a.From == b.From && a.To == b.To && string.Equals(a.Label ?? "", b.Label ?? "", StringComparison.Ordinal);

    private static string Describe(WorkflowEdge edge) => edge.Label is null ? $"{edge.From} -> {edge.To}" : $"{edge.From}[{edge.Label}] -> {edge.To}";

    private static (string? Name, string? Hash) SplitExtends(string? extends)
    {
        if (string.IsNullOrWhiteSpace(extends))
            return (null, null);
        var at = extends.IndexOf('@');
        return at < 0 ? (extends.Trim(), null) : (extends[..at].Trim(), extends[(at + 1)..].Trim());
    }

    private static IEnumerable<string> Strings(YamlMappingNode root, string key) =>
        Child(root, key) is YamlSequenceNode list ? list.Children.OfType<YamlScalarNode>().Select(s => s.Value ?? "") : [];

    private static YamlNode? Child(YamlMappingNode node, string key) =>
        node.Children.TryGetValue(new YamlScalarNode(key), out var value) ? value : null;

    private static string? Scalar(YamlMappingNode node, string key) => Child(node, key) is YamlScalarNode s ? s.Value : null;
}
