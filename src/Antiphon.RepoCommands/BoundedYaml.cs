using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;

namespace Antiphon.Yaml;

/// <summary>
/// Shared by Server.Core, RepoCommands and the checkpoint tool. YamlDotNet's
/// <see cref="YamlStream.Load(TextReader)"/> builds nodes recursively and hashes mapping keys recursively, so a key that is
/// an alias containing itself (<c>? &amp;x [*x]</c>) or a deeply nested file overflows the stack and kills the process,
/// and an alias multiplier (a "billion laughs" file) makes any later walk unbounded. <see cref="Check"/> reads the parser's
/// event stream first, iteratively, and refuses such text with a <see cref="YamlException"/>, the same exception a
/// malformed file already throws, so every caller treats it as a malformed file. Ordinary anchors and aliases still load.
/// </summary>
internal static class BoundedYaml
{
    /// <summary>Nodes deeper than this, counting what aliases expand to, are refused.</summary>
    public const int DefaultMaxDepth = 128;

    /// <summary>Nodes in a file, counting each alias as the whole node it expands to, are refused above this.</summary>
    public const int DefaultMaxNodes = 1_000_000;

    /// <summary>Checks <paramref name="text"/> with <see cref="Check"/>, then loads it.</summary>
    public static YamlStream Load(string text, int maxDepth = DefaultMaxDepth, int maxNodes = DefaultMaxNodes)
    {
        Check(text, maxDepth, maxNodes);
        // YamlDotNet 18 defaults to 100. Keep the representation reader aligned with the
        // alias-aware guard, including callers that request a smaller budget.
        var stream = new YamlStream { MaxDepth = maxDepth };
        try
        {
            stream.Load(new StringReader(text));
        }
        catch (InvalidOperationException ex)
        {
            // The representation model reports a depth failure outside its YAML exception hierarchy.
            throw new YamlException(ex.Message, ex);
        }

        return stream;
    }

    /// <summary>
    /// Throws <see cref="YamlException"/> when an alias has no preceding anchor or names a node that is still open,
    /// when the file expanded through its aliases has more than <paramref name="maxNodes"/> nodes, or when a node,
    /// expanded through aliases, is deeper than <paramref name="maxDepth"/>. Text that is not YAML throws the parser's own
    /// <see cref="YamlException"/>. Never recurses.
    /// </summary>
    public static void Check(string text, int maxDepth = DefaultMaxDepth, int maxNodes = DefaultMaxNodes)
    {
        ArgumentNullException.ThrowIfNull(text);
        var parser = new Parser(new StringReader(text));
        var open = new List<Frame>();
        var anchors = new Dictionary<string, Anchor>(StringComparer.Ordinal);
        long total = 0;
        while (parser.MoveNext())
        {
            switch (parser.Current)
            {
                case DocumentStart:
                    // Anchors belong to one document.
                    anchors.Clear();
                    break;
                case AnchorAlias alias:
                    // YamlStream resolves forward aliases later, too late to count their size and height here.
                    if (!anchors.TryGetValue(alias.Value.Value, out var target))
                        throw new YamlException(alias.Start, alias.End,
                            $"the alias *{alias.Value.Value} has no preceding anchor in this document");
                    if (target.Open)
                        throw new YamlException(alias.Start, alias.End,
                            $"the alias *{alias.Value.Value} is inside the node it names (an alias that contains itself)");
                    Count(alias, target.Size, target.Height);
                    break;
                case Scalar scalar:
                    if (!scalar.Anchor.IsEmpty)
                        anchors[scalar.Anchor.Value] = new Anchor { Size = 1, Height = 1 };
                    Count(scalar, 1, 1);
                    break;
                case NodeEvent start when start is SequenceStart or MappingStart:
                    total++;
                    if (total > maxNodes)
                        throw TooMany(start);
                    var frame = new Frame();
                    if (!start.Anchor.IsEmpty)
                        anchors[start.Anchor.Value] = frame.Anchor = new Anchor { Open = true };
                    open.Add(frame);
                    if (open.Count > maxDepth)
                        throw TooDeep(start);
                    break;
                case SequenceEnd or MappingEnd when open.Count > 0:
                    var done = open[^1];
                    open.RemoveAt(open.Count - 1);
                    if (done.Anchor is { } named)
                    {
                        named.Open = false;
                        named.Size = done.Size;
                        named.Height = done.Height;
                    }

                    if (open.Count > 0)
                    {
                        open[^1].Size += done.Size;
                        open[^1].Height = Math.Max(open[^1].Height, done.Height + 1);
                    }

                    break;
            }
        }

        // A node of `size` expanded nodes and `height` levels, at the current position.
        void Count(ParsingEvent at, long size, int height)
        {
            total += size;
            if (total > maxNodes)
                throw TooMany(at);
            if ((long)open.Count + height > maxDepth)
                throw TooDeep(at);
            if (open.Count > 0)
            {
                open[^1].Size += size;
                open[^1].Height = Math.Max(open[^1].Height, height + 1);
            }
        }

        YamlException TooMany(ParsingEvent at) =>
            new(at.Start, at.End, $"the YAML has more than {maxNodes} nodes when its aliases are expanded");

        YamlException TooDeep(ParsingEvent at) =>
            new(at.Start, at.End, $"the YAML nests deeper than {maxDepth} levels when its aliases are expanded");
    }

    private sealed class Anchor
    {
        public bool Open { get; set; }

        public long Size { get; set; }

        public int Height { get; set; }
    }

    private sealed class Frame
    {
        public Anchor? Anchor { get; set; }

        public long Size { get; set; } = 1;

        public int Height { get; set; } = 1;
    }
}
