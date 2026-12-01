using System.Globalization;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Services;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Antiphon.Server.Application.Review.Workflows;

/// <summary>
/// Loads <c>.antiphon/review/workflow.yaml</c> (design 3.3). Edges are strings in a small arrow
/// language, <c>a -> b -> c</c> and <c>a[out1|out2] -> b</c>, or mappings that add edge settings:
/// <c>{ edge: "a[out] -> b", maxIterations: 10, overflow: gate-id, description: ... }</c>.
/// Structural problems throw <see cref="WorkflowYamlException"/>; graph rules belong to
/// <see cref="ReviewWorkflowValidator"/>.
/// </summary>
public static class ReviewWorkflowYaml
{
    public const string DefaultResourceName = "Antiphon.Server.Review.pr-review.yaml";

    private static readonly Regex Endpoint = new(
        "^(?<node>[A-Za-z][A-Za-z0-9_-]*)(?:\\[(?<label>[^\\]]+)\\])?$", RegexOptions.CultureInvariant);

    private static readonly HashSet<string> NodeKeys = new(StringComparer.Ordinal) { "kind", "run", "description" };

    /// <summary>The default <c>pr-review</c> workflow, embedded in the server assembly.</summary>
    public static WorkflowDefinition LoadDefault()
    {
        var assembly = typeof(ReviewWorkflowYaml).Assembly;
        using var stream = assembly.GetManifestResourceStream(DefaultResourceName)
            ?? throw new InvalidOperationException($"Embedded workflow {DefaultResourceName} is missing.");
        using var reader = new StreamReader(stream);
        return Parse(reader.ReadToEnd());
    }

    public static WorkflowDefinition Parse(string yaml)
    {
        YamlStream stream;
        try
        {
            stream = SafeYaml.Load(yaml);
        }
        catch (YamlException ex)
        {
            throw new WorkflowYamlException($"workflow.yaml is not valid YAML: {ex.Message}");
        }

        if (stream.Documents.Count == 0 || stream.Documents[0].RootNode is not YamlMappingNode root)
            throw new WorkflowYamlException("workflow.yaml must be a mapping.");

        var name = Scalar(root, "workflow") ?? throw new WorkflowYamlException("workflow.yaml needs a 'workflow' name.");
        var version = int.TryParse(Scalar(root, "version"), NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : 1;

        var nodes = new List<WorkflowNode>();
        if (Child(root, "nodes") is YamlMappingNode nodeMap)
        {
            foreach (var (key, value) in nodeMap.Children)
                nodes.Add(ParseNode(((YamlScalarNode)key).Value ?? "", value));
        }

        var sections = new List<WorkflowSection>();
        if (Child(root, "sections") is YamlMappingNode sectionMap)
        {
            foreach (var (key, value) in sectionMap.Children)
            {
                var id = ((YamlScalarNode)key).Value ?? "";
                if (value is not YamlMappingNode body)
                    throw new WorkflowYamlException($"Section '{id}' must be a mapping.");
                var members = Child(body, "nodes") is YamlSequenceNode seq
                    ? seq.Children.OfType<YamlScalarNode>().Select(s => s.Value ?? "").ToList()
                    : [];
                sections.Add(new WorkflowSection(id, Scalar(body, "title") ?? id, members,
                    string.Equals(Scalar(body, "collapsed"), "true", StringComparison.OrdinalIgnoreCase)));
            }
        }

        var edges = new List<WorkflowEdge>();
        if (Child(root, "edges") is YamlSequenceNode edgeList)
        {
            foreach (var item in edgeList.Children)
                edges.AddRange(ParseEdgeItem(item));
        }

        return new WorkflowDefinition(name, version, sections, nodes, edges);
    }

    /// <summary>One node mapping (<c>{ kind: code, run: X, ... }</c>): its kind, step, description and the rest as params.</summary>
    internal static WorkflowNode ParseNode(string id, YamlNode value)
    {
        if (value is not YamlMappingNode body)
            throw new WorkflowYamlException($"Node '{id}' must be a mapping.");
        var kindText = Scalar(body, "kind");
        if (!WorkflowDefinition.TryParseKind(kindText, out var kind))
            throw new WorkflowYamlException($"Node '{id}' has unknown kind '{kindText}'.");
        return new WorkflowNode(id, kind, Scalar(body, "run"), Scalar(body, "description"), ParseParams(body));
    }

    /// <summary>
    /// A node mapping's keys other than kind, run and description. A key that is not a plain name, or a value nested
    /// past <see cref="MaxValueDepth"/> or larger than <see cref="MaxValueNodes"/> (an alias that contains itself, or
    /// aliases that multiply), throws <see cref="WorkflowYamlException"/> (CARD-2218).
    /// </summary>
    internal static Dictionary<string, object?> ParseParams(YamlMappingNode body)
    {
        var parameters = new Dictionary<string, object?>(StringComparer.Ordinal);
        var budget = new ValueBudget();
        foreach (var (paramKey, paramValue) in body.Children)
        {
            var keyText = KeyText(paramKey);
            if (!NodeKeys.Contains(keyText))
                parameters[keyText] = ToValue(paramValue, 0, budget);
        }

        return parameters;
    }

    /// <summary>Deeper param values (or an alias that contains itself) are refused, never walked.</summary>
    internal const int MaxValueDepth = 64;

    /// <summary>A bound on the nodes read from one node's params, so aliases cannot multiply a small file into an unbounded walk.</summary>
    internal const int MaxValueNodes = 20_000;

    private sealed class ValueBudget
    {
        public int Nodes;
    }

    private static string KeyText(YamlNode key) =>
        key is YamlScalarNode scalar
            ? scalar.Value ?? ""
            : throw new WorkflowYamlException($"A param name must be a plain name, not {key.NodeType.ToString().ToLowerInvariant()} {key}.");

    /// <summary>One <c>edges</c> item: an arrow chain, or a mapping with <c>edge</c> and its options.</summary>
    internal static IEnumerable<WorkflowEdge> ParseEdgeItem(YamlNode item)
    {
        switch (item)
        {
            case YamlScalarNode scalar:
                return ParseArrows(scalar.Value ?? "", null, null, null);
            case YamlMappingNode mapping:
                var text = Scalar(mapping, "edge") ?? throw new WorkflowYamlException("An edge mapping needs 'edge'.");
                int? max = null;
                if (Scalar(mapping, "maxIterations") is { } maxText)
                {
                    if (!int.TryParse(maxText, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
                        throw new WorkflowYamlException($"Edge '{text}' has a non-integer maxIterations '{maxText}'.");
                    max = parsed;
                }

                return ParseArrows(text, max, Scalar(mapping, "overflow"), Scalar(mapping, "description"));
            default:
                throw new WorkflowYamlException("An edge must be a string or a mapping.");
        }
    }

    /// <summary><c>a -> b[x] -> c</c>: a label belongs to the node it follows and names that node's outputs.</summary>
    private static IEnumerable<WorkflowEdge> ParseArrows(string text, int? maxIterations, string? overflow, string? description)
    {
        var parts = text.Split("->", StringSplitOptions.TrimEntries);
        if (parts.Length < 2 || parts.Any(p => p.Length == 0))
            throw new WorkflowYamlException($"Edge '{text}' must be 'from -> to'.");
        var endpoints = parts.Select(p =>
        {
            var match = Endpoint.Match(p);
            if (!match.Success)
                throw new WorkflowYamlException($"Edge endpoint '{p}' in '{text}' must be 'node' or 'node[output]'.");
            return (Node: match.Groups["node"].Value, Label: match.Groups["label"].Success ? match.Groups["label"].Value.Trim() : null);
        }).ToList();
        if (parts.Length > 2 && maxIterations is not null)
            throw new WorkflowYamlException($"Edge '{text}': maxIterations needs a single 'from -> to' edge.");
        for (var i = 0; i < endpoints.Count - 1; i++)
        {
            if (endpoints[i + 1].Label is not null && i + 1 == endpoints.Count - 1)
                throw new WorkflowYamlException($"Edge '{text}' ends with an output label; labels go on the source node.");
            yield return new WorkflowEdge(endpoints[i].Node, endpoints[i + 1].Node, endpoints[i].Label, maxIterations, overflow, description);
        }
    }

    private static YamlNode? Child(YamlMappingNode mapping, string key) =>
        mapping.Children.TryGetValue(new YamlScalarNode(key), out var node) ? node : null;

    private static string? Scalar(YamlMappingNode mapping, string key) => (Child(mapping, key) as YamlScalarNode)?.Value;

    /// <summary>Scalars become int, bool or string; sequences lists; mappings dictionaries (a repeated key keeps the last).</summary>
    private static object? ToValue(YamlNode node, int depth, ValueBudget budget)
    {
        if (depth > MaxValueDepth)
            throw new WorkflowYamlException($"A param value nests deeper than {MaxValueDepth} levels, or an alias contains itself.");
        if (++budget.Nodes > MaxValueNodes)
            throw new WorkflowYamlException($"A node's params have more than {MaxValueNodes} values.");
        switch (node)
        {
            case YamlScalarNode { Value: null }:
                return null;
            case YamlScalarNode scalar when scalar.Style is ScalarStyle.Plain
                && long.TryParse(scalar.Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number):
                return number;
            case YamlScalarNode scalar when scalar.Style is ScalarStyle.Plain && scalar.Value is "true" or "false":
                return scalar.Value == "true";
            case YamlScalarNode scalar:
                return scalar.Value;
            case YamlSequenceNode sequence:
                var items = new List<object?>(sequence.Children.Count);
                foreach (var child in sequence.Children)
                    items.Add(ToValue(child, depth + 1, budget));
                return items;
            case YamlMappingNode mapping:
                var values = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var (key, value) in mapping.Children)
                    values[KeyText(key)] = ToValue(value, depth + 1, budget);
                return values;
            default:
                return null;
        }
    }
}

public sealed class WorkflowYamlException(string message) : Exception(message);
