using System.Security.Cryptography;
using System.Text;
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
/// Every operation names its anchors; one that is missing in the default (a node removed or renamed
/// upstream, an edge gone) is a conflict, and a conflicted overlay yields no graph. Nodes the overlay
/// adds, inserts or overrides carry an <c>overlay</c> param so the Workflow tab can tell them apart.
/// </summary>
public static class ReviewWorkflowOverlay
{
    public const string OriginParam = "overlay";

    public static string HashOf(string overlayYaml) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(overlayYaml.ReplaceLineEndings("\n")))).ToLowerInvariant();

    public static WorkflowOverlayResult Apply(WorkflowDefinition baseline, string overlayYaml)
    {
        var baseHash = baseline.Hash();
        var overlayHash = HashOf(overlayYaml);
        var conflicts = new List<string>();
        YamlMappingNode root;
        try
        {
            var stream = new YamlStream();
            stream.Load(new StringReader(overlayYaml));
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

        try
        {
            ApplyRemove(root, nodes, edges, sections, conflicts);
            ApplyRemoveEdges(root, edges, conflicts);
            ApplyAdd(root, nodes, edges, conflicts);
            ApplyInsert(root, nodes, edges, sections, conflicts);
            ApplyOverride(root, nodes, conflicts);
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
        return new(effective, conflicts, baseHash, overlayHash, extendsHash);
    }

    private static void ApplyRemove(YamlMappingNode root, List<WorkflowNode> nodes, List<WorkflowEdge> edges, List<WorkflowSection> sections, List<string> conflicts)
    {
        foreach (var id in Strings(root, "remove"))
        {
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

    private static void ApplyRemoveEdges(YamlMappingNode root, List<WorkflowEdge> edges, List<string> conflicts)
    {
        if (Child(root, "removeEdges") is not YamlSequenceNode list)
            return;
        foreach (var item in list.Children)
        {
            foreach (var edge in ReviewWorkflowYaml.ParseEdgeItem(item))
            {
                if (edges.RemoveAll(e => SameEdge(e, edge)) == 0)
                    conflicts.Add($"removeEdges: {Describe(edge)} is not in the default.");
            }
        }
    }

    private static void ApplyAdd(YamlMappingNode root, List<WorkflowNode> nodes, List<WorkflowEdge> edges, List<string> conflicts)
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

                nodes.Add(Mark(ReviewWorkflowYaml.ParseNode(id, value), "added"));
            }
        }

        if (Child(add, "edges") is YamlSequenceNode list)
        {
            foreach (var item in list.Children)
                edges.AddRange(ReviewWorkflowYaml.ParseEdgeItem(item));
        }
    }

    private static void ApplyInsert(YamlMappingNode root, List<WorkflowNode> nodes, List<WorkflowEdge> edges, List<WorkflowSection> sections, List<string> conflicts)
    {
        if (Child(root, "insert") is not YamlSequenceNode list)
            return;
        foreach (var item in list.Children.OfType<YamlMappingNode>())
        {
            var id = Scalar(item, "node") ?? throw new WorkflowYamlException("insert: each item needs 'node'.");
            var between = Scalar(item, "between") ?? throw new WorkflowYamlException($"insert: '{id}' needs 'between: a -> b'.");
            var anchors = ReviewWorkflowYaml.ParseEdgeItem(new YamlScalarNode(between)).ToList();
            if (anchors.Count != 1)
                throw new WorkflowYamlException($"insert: '{id}' goes between one edge, 'a -> b', not '{between}'.");
            var anchor = anchors[0];
            var index = edges.FindIndex(e => SameEdge(e, anchor));
            if (index < 0)
            {
                conflicts.Add($"insert: '{id}' goes between {between}, which is not in the default.");
                continue;
            }

            if (Child(item, "definition") is { } definition)
            {
                if (nodes.Any(n => n.Id == id))
                {
                    conflicts.Add($"insert: node '{id}' is already in the default.");
                    continue;
                }

                nodes.Add(Mark(ReviewWorkflowYaml.ParseNode(id, definition), "inserted"));
            }
            else if (nodes.FindIndex(n => n.Id == id) is var at and >= 0)
            {
                nodes[at] = Mark(nodes[at], "inserted");
            }
            else
            {
                conflicts.Add($"insert: node '{id}' has no definition and is not added.");
                continue;
            }

            // a[x] -> b becomes a[x] -> node -> b; the original edge's limits stay on the first hop.
            var original = edges[index];
            edges[index] = original with { To = id };
            edges.Insert(index + 1, new WorkflowEdge(id, original.To, null, null, null, null));
            if (Scalar(item, "section") is { } sectionId)
            {
                var section = sections.FindIndex(s => s.Id == sectionId);
                if (section < 0)
                {
                    conflicts.Add($"insert: section '{sectionId}' for '{id}' is not in the default.");
                    continue;
                }

                var members = sections[section].NodeIds.ToList();
                var after = members.IndexOf(original.From);
                members.Insert(after >= 0 ? after + 1 : members.Count, id);
                sections[section] = sections[section] with { NodeIds = members };
            }
        }
    }

    private static void ApplyOverride(YamlMappingNode root, List<WorkflowNode> nodes, List<string> conflicts)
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
            nodes[index] = node.Params.ContainsKey(OriginParam) ? node : Mark(node, "overridden");
        }
    }

    /// <summary>A node id key; anything but a plain scalar is a conflict (thrown to <see cref="Apply"/>), not a cast failure.</summary>
    private static string NodeId(YamlNode key, string operation) =>
        key is YamlScalarNode scalar
            ? scalar.Value ?? ""
            : throw new WorkflowYamlException($"{operation}: a node id must be a plain name, not {key.NodeType.ToString().ToLowerInvariant()} {key}.");

    private static WorkflowNode Mark(WorkflowNode node, string origin) =>
        node with { Params = new Dictionary<string, object?>(node.Params, StringComparer.Ordinal) { [OriginParam] = origin } };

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
