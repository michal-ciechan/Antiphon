using System.Globalization;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Antiphon.Server.Application.Review;

internal static class ReviewStructuredUnitSpans
{
    public static IReadOnlyList<ReviewUnitSpan> Split(string text, int maxChars, CancellationToken ct)
    {
        // JSON objects and arrays use the same flow collection syntax.
        YamlStream stream;
        try
        {
            stream = SafeYaml.Load(text);
        }
        catch (YamlException)
        {
            return [];
        }

        var spans = new List<ReviewUnitSpan>();
        var roots = stream.Documents.Select(document => document.RootNode).ToArray();
        for (var i = 0; i < roots.Length; i++)
        {
            var root = roots[i];
            var start = SourceStart(root.Start.Index, 0);
            var end = i + 1 < roots.Length ? SourceStart(roots[i + 1].Start.Index, 0) : text.Length;
            var name = ResourceName(root);
            if (name.Length > 0 && end - start <= maxChars)
                Add("document", name, start, end);
            else
                SplitCollection(root, name, start, end);
        }
        return spans;

        bool SplitCollection(YamlNode node, string name, int start, int end)
        {
            ct.ThrowIfCancellationRequested();
            (int Start, string Kind, string Name, YamlNode Value)[] children = node switch
            {
                YamlMappingNode map => map.Children.Select(pair =>
                    (SourceStart(pair.Key.Start.Index, start), "key", (pair.Key as YamlScalarNode)?.Value ?? "?", pair.Value)).ToArray(),
                YamlSequenceNode sequence => sequence.Children.Select((item, index) =>
                    (SourceStart(item.Start.Index, start, listItem: true), "item",
                        "[" + index.ToString(CultureInfo.InvariantCulture) + "]", item)).ToArray(),
                _ => [],
            };

            // Resolved aliases can point outside this collection. Keep the original source range in that case.
            var previous = start - 1;
            foreach (var child in children)
            {
                if (child.Start <= previous || child.Start >= end)
                    return false;
                previous = child.Start;
            }
            if (children.Length == 0)
                return false;

            if (start < children[0].Start)
                Add("header", name, start, children[0].Start);
            for (var i = 0; i < children.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                var child = children[i];
                var childEnd = i + 1 < children.Length ? children[i + 1].Start : end;
                var childName = name.Length == 0 ? child.Name : name + "." + child.Name;
                if (childEnd - child.Start <= maxChars || child.Value.Start.Index < child.Start ||
                    !SplitCollection(child.Value, childName, child.Start, childEnd))
                    Add(child.Kind, childName, child.Start, childEnd);
            }
            return true;
        }

        int SourceStart(long mark, int minimum, bool listItem = false)
        {
            var offset = (int)mark;
            if (offset <= minimum)
                return offset;
            var lineStart = text.LastIndexOf('\n', offset - 1) + 1;
            var prefix = text.AsSpan(lineStart, offset - lineStart).Trim();
            return lineStart >= minimum && (prefix.IsEmpty || (listItem && prefix.SequenceEqual("-")))
                ? lineStart : offset;
        }

        void Add(string kind, string name, int start, int end) => spans.Add(new(kind, name, start, end));
    }

    private static string ResourceName(YamlNode root) =>
        root is YamlMappingNode map
        && map.Children.ContainsKey(new YamlScalarNode("apiVersion"))
        && map.Children.TryGetValue(new YamlScalarNode("kind"), out var kind)
        && kind is YamlScalarNode { Value: { Length: > 0 } kindName }
        && map.Children.TryGetValue(new YamlScalarNode("metadata"), out var metadata)
        && metadata is YamlMappingNode fields
        && fields.Children.TryGetValue(new YamlScalarNode("name"), out var name)
        && name is YamlScalarNode { Value: { Length: > 0 } resourceName }
        ? $"{kindName}/{resourceName}" : "";
}
