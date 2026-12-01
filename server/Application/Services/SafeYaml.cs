using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-2222: the one way the server loads YAML that a repository or a PR author can write. YamlDotNet's
/// <see cref="YamlStream.Load(TextReader)"/> builds nodes recursively and hashes mapping keys recursively, so a key that is
/// an alias containing itself (<c>? &amp;x [*x]</c>) or a deeply nested file overflows the stack and kills the process,
/// and an alias multiplier (a "billion laughs" file) makes any later walk unbounded. <see cref="Check"/> reads the parser's
/// event stream first, iteratively, and refuses such text with a <see cref="YamlException"/>, the same exception a
/// malformed file already throws, so every caller treats it as a malformed file. Ordinary anchors and aliases still load.
/// </summary>
public static class SafeYaml
{
    /// <summary>Nodes deeper than this, counting what aliases expand to, are refused.</summary>
    public const int DefaultMaxDepth = 128;

    /// <summary>Nodes in a file, counting each alias as the whole node it expands to, are refused above this.</summary>
    public const int DefaultMaxNodes = 1_000_000;

    /// <summary>Checks <paramref name="text"/> with <see cref="Check"/>, then loads it.</summary>
    public static YamlStream Load(string text, int maxDepth = DefaultMaxDepth, int maxNodes = DefaultMaxNodes)
    {
        Check(text, maxDepth, maxNodes);
        var stream = new YamlStream();
        stream.Load(new StringReader(text));
        return stream;
    }

    /// <summary>
    /// Throws <see cref="YamlException"/> when an alias names an anchor that is still open (the alias is inside the node it
    /// names), when the file expanded through its aliases has more than <paramref name="maxNodes"/> nodes, or when a node,
    /// expanded through aliases, is deeper than <paramref name="maxDepth"/>. Text that is not YAML throws the parser's own
    /// <see cref="YamlException"/>. Never recurses.
    /// </summary>
    public static void Check(string text, int maxDepth = DefaultMaxDepth, int maxNodes = DefaultMaxNodes)
    {
        ArgumentNullException.ThrowIfNull(text);
        // RED STUB (CARD-2222 witness commit): the scan lands in the next commit.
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
