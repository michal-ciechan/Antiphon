using System.Text.RegularExpressions;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.FileSystemGlobbing;
using Antiphon.Server.Application.Services;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Antiphon.Server.Application.Review;

/// <summary>One changed file a simple-change rule explains, with the YAML keys that changed in it.</summary>
public sealed record SimpleChangeFile(string Path, string RuleId, IReadOnlyList<string> Keys)
{
    /// <summary>GitHub #117: each changed value, old and new, for a rationale's <c>{{old}}</c> and <c>{{new}}</c> slots.</summary>
    public IReadOnlyList<SimpleChangeValue> Values { get; init; } = [];
}

/// <summary>One YAML value a simple change changed (GitHub #117): its dotted key and its text at base and head (null when absent).</summary>
public sealed record SimpleChangeValue(string Key, string? Old, string? New);

/// <summary>
/// The simple-change verdict for a PR: <see cref="Simple"/> when every changed file is explained by one
/// rule; otherwise <see cref="Broken"/> names the first file, key or value no rule allows.
/// </summary>
public sealed record SimpleChangeVerdict(bool Simple, IReadOnlyList<string> RuleIds, IReadOnlyList<SimpleChangeFile> Files, string? Broken)
{
    /// <summary>
    /// GitHub #99: files whose changed keys a rule allows but whose new value fails its <c>ValuePattern</c>. With the rule's
    /// <c>OnPatternMismatch: human</c>, each one is a fixed reason a person must approve.
    /// </summary>
    public IReadOnlyList<SimpleChangeMismatch> Mismatches { get; init; } = [];
}

/// <summary>
/// A value a simple-change rule's pattern did not accept (GitHub #99), and whether that rule then requires a human. Besides a
/// refused value (<see cref="SimpleChangeMismatchKinds.Refused"/>), CARD-2214 records a removed value, a pattern that timed
/// out on the PR's value, and a pattern that is not a valid regular expression, so <c>OnPatternMismatch: human</c> never fails
/// open on them.
/// </summary>
public sealed record SimpleChangeMismatch(string RuleId, string Path, string Key, string Value, string Pattern, bool RequiresHuman)
{
    public string Kind { get; init; } = SimpleChangeMismatchKinds.Refused;

    public string Reason => Kind switch
    {
        SimpleChangeMismatchKinds.Removed => $"simple-change {RuleId}: the value of {Key} in {Path} was removed",
        SimpleChangeMismatchKinds.TimedOut => $"simple-change {RuleId}: pattern {Pattern} timed out on the value of {Key} in {Path}",
        SimpleChangeMismatchKinds.Invalid => $"simple-change {RuleId}: pattern {Pattern} is invalid, so the value of {Key} in {Path} was not checked",
        _ => $"simple-change {RuleId}: value '{Value}' of {Key} in {Path} does not match {Pattern}",
    };
}

/// <summary>Why a <see cref="SimpleChangeMismatch"/> was recorded.</summary>
public static class SimpleChangeMismatchKinds
{
    public const string Refused = "refused";
    public const string Removed = "removed";
    public const string TimedOut = "timed-out";
    public const string Invalid = "invalid";
}

/// <summary>
/// Deterministic simple-change rules (GitHub #86): a PR whose every changed line is a YAML value under
/// keys a rule allows (an image tag bump, a resources change) skips the model review. Reads only the
/// file contents at base and head; no model call.
/// </summary>
public static class ReviewSimpleChange
{
    /// <summary>A changed file as the evaluator sees it: its contents at base and head (null when absent).</summary>
    public sealed record FileChange(string Path, bool Modified, string? Before, string? After);

    public static SimpleChangeVerdict Evaluate(IReadOnlyList<FileChange> files, IReadOnlyList<ReviewSimpleChangeRule> rules)
    {
        if (rules.Count == 0)
            return new(false, [], [], "no simple-change rules apply to this repo");
        if (files.Count == 0)
            return new(false, [], [], "the PR changes no files");

        var matched = new List<SimpleChangeFile>();
        var mismatches = new List<SimpleChangeMismatch>();
        string? firstBroken = null;
        foreach (var file in files)
        {
            var reasons = new List<string>();
            var fileMismatches = new List<SimpleChangeMismatch>();
            SimpleChangeFile? hit = null;
            foreach (var rule in rules)
            {
                var broken = Explain(file, rule, out var keys, out var values, out var mismatch);
                if (broken is null)
                {
                    hit = new(file.Path, rule.Id, keys) { Values = values };
                    break;
                }

                reasons.Add($"{rule.Id}: {broken}");
                if (mismatch is not null)
                    fileMismatches.Add(mismatch);
            }

            if (hit is not null)
            {
                matched.Add(hit);
                continue;
            }

            // Every file is read, so each pattern mismatch is recorded, not only the first file's.
            firstBroken ??= $"{file.Path}: " + string.Join("; ", reasons);
            mismatches.AddRange(fileMismatches);
        }

        return firstBroken is null
            ? new(true, matched.Select(f => f.RuleId).Distinct(StringComparer.Ordinal).ToList(), matched, null)
            : new(false, [], matched, firstBroken) { Mismatches = mismatches };
    }

    /// <summary>Whether any rule's files take <paramref name="path"/>: a file outside them is never read.</summary>
    public static bool InAnyRule(string path, IReadOnlyList<ReviewSimpleChangeRule> rules) => rules.Any(r => FileMatches(r, path));

    private static bool FileMatches(ReviewSimpleChangeRule rule, string path)
    {
        if (rule.Files.Count == 0)
            return false;
        var matcher = new Matcher(StringComparison.OrdinalIgnoreCase);
        matcher.AddIncludePatterns(rule.Files);
        return matcher.Match(path).HasMatches;
    }

    /// <summary>Null when <paramref name="rule"/> explains the whole change to <paramref name="file"/>; else why not.</summary>
    private static string? Explain(FileChange file, ReviewSimpleChangeRule rule, out IReadOnlyList<string> keys,
        out IReadOnlyList<SimpleChangeValue> values, out SimpleChangeMismatch? mismatch)
    {
        keys = [];
        values = [];
        mismatch = null;
        if (!FileMatches(rule, file.Path))
            return "the file is outside the rule's files";
        if (!file.Modified || file.Before is null || file.After is null)
            return "the file was added, deleted or renamed";

        Flat before, after;
        try
        {
            before = Flatten(file.Before);
            after = Flatten(file.After);
        }
        catch (YamlException ex)
        {
            return $"not valid YAML ({ex.Start.Line}:{ex.Start.Column}: {ex.Message})";
        }

        // CARD-2200: a value is only read by its dotted path when that path names one node on each side.
        if ((before.Collision ?? after.Collision) is { } collision)
            return $"key {collision} appears more than once (a dotted key beside a nested one, or keys that differ only by tag)";
        foreach (var (shapeKey, shape) in before.Shapes)
        {
            if (after.Shapes.TryGetValue(shapeKey, out var now) && now != shape && (shape.IsContainer || now.IsContainer))
                return $"key {shape.Path} changed from {shape.Describe()} to {now.Describe()}";
        }

        var changed = Changed(before, after);
        var paths = new List<string>();
        foreach (var composite in changed)
        {
            var path = (before.Leaves.GetValueOrDefault(composite) ?? after.Leaves[composite]).Path;
            if (!rule.AllowedKeys.Any(k => KeyMatches(k, path)))
                return $"key {path} is not an allowed key";
            paths.Add(path);
        }

        // Every changed key is allowed: only now is a refused value the rule's own decision (GitHub #99). A value the pattern could
        // not accept for any reason (removed, timed out, or an invalid pattern) is a mismatch too, so a human rule fails closed.
        if (!string.IsNullOrWhiteSpace(rule.ValuePattern))
        {
            string patternText = rule.ValuePattern;
            var requiresHuman = string.Equals(rule.OnPatternMismatch?.Trim(), "human", StringComparison.OrdinalIgnoreCase);
            SimpleChangeMismatch Mismatch(string key, string value, string kind) =>
                new(rule.Id, file.Path, key, value, patternText, requiresHuman) { Kind = kind };

            Regex pattern;
            try
            {
                pattern = new Regex(rule.ValuePattern, RegexOptions.CultureInvariant, PatternTimeout);
            }
            catch (ArgumentException ex)
            {
                mismatch = Mismatch(paths.FirstOrDefault() ?? "(no changed value)", "", SimpleChangeMismatchKinds.Invalid);
                return $"its ValuePattern {rule.ValuePattern} is not a valid regular expression ({ex.Message})";
            }

            foreach (var composite in changed)
            {
                var path = (before.Leaves.GetValueOrDefault(composite) ?? after.Leaves[composite]).Path;
                if (!after.Leaves.TryGetValue(composite, out var value) || value.Value is null)
                {
                    mismatch = Mismatch(path, "", SimpleChangeMismatchKinds.Removed);
                    return $"key {path} was removed";
                }

                bool matches;
                try
                {
                    matches = pattern.IsMatch(value.Value);
                }
                catch (RegexMatchTimeoutException)
                {
                    mismatch = Mismatch(path, value.Value, SimpleChangeMismatchKinds.TimedOut);
                    return $"its ValuePattern {rule.ValuePattern} timed out on the value of {path}";
                }

                if (!matches)
                {
                    mismatch = Mismatch(path, value.Value, SimpleChangeMismatchKinds.Refused);
                    return $"key {path} value '{value.Value}' does not match {rule.ValuePattern}";
                }
            }
        }

        keys = paths.Distinct(StringComparer.Ordinal).ToList();
        values = changed
            .Select(c => new SimpleChangeValue((before.Leaves.GetValueOrDefault(c) ?? after.Leaves[c]).Path,
                before.Leaves.GetValueOrDefault(c)?.Value, after.Leaves.GetValueOrDefault(c)?.Value))
            .ToList();
        return null;
    }

    private static readonly TimeSpan PatternTimeout = TimeSpan.FromSeconds(1);

    /// <summary>Deeper YAML (or an alias that contains itself) is not a values file: the file is refused, never walked.</summary>
    private const int MaxDepth = 64;

    /// <summary>A bound on the nodes walked per file, so aliases cannot multiply a small file into an unbounded walk.</summary>
    private const int MaxNodes = 20_000;

    /// <summary>
    /// What a node is at its dotted path: a mapping, a sequence or a value, with its tag. A plain scalar's implicit tag is
    /// <c>?</c> and a quoted or block scalar's is <c>!</c> (YAML's non-specific tags: <c>3</c> is a number, <c>"3"</c> a string).
    /// </summary>
    private sealed record Shape(string Path, string Kind, string Tag)
    {
        public bool IsContainer => Kind != "value";

        public string Describe() => (Kind switch { "mapping" => "a mapping", "sequence" => "a sequence", _ => "a value" })
            + (Tag is "" or "?" or "!" ? "" : $" tagged {Tag}");
    }

    private sealed record Leaf(string Path, string? Value, Shape Shape);

    /// <summary>
    /// One file's leaves keyed by document and structure (each step's container kind and tag, and the key with its tag), so
    /// no value ever replaces another; the shape of every node by document and dotted path; and the first dotted path two
    /// nodes share (CARD-2200).
    /// </summary>
    private sealed class Flat
    {
        public Dictionary<string, Leaf> Leaves { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, Shape> Shapes { get; } = new(StringComparer.Ordinal);

        public string? Collision { get; set; }
    }

    /// <summary>
    /// The YAML values that differ between two versions of a file, by dotted path (GitHub #95 reads image bumps with it).
    /// A value absent on one side is null there. A value whose tag or container changed is listed even when its text did not,
    /// and two values that print as the same dotted path are both listed. Throws <see cref="YamlException"/> for text that is
    /// not YAML.
    /// </summary>
    public static IReadOnlyList<(string Path, string? Before, string? After)> ChangedValues(string before, string after)
    {
        var a = Flatten(before);
        var b = Flatten(after);
        return Changed(a, b)
            .Select(k => ((a.Leaves.GetValueOrDefault(k) ?? b.Leaves[k]).Path, a.Leaves.GetValueOrDefault(k)?.Value, b.Leaves.GetValueOrDefault(k)?.Value))
            .ToList();
    }

    /// <summary>The structural keys whose leaf was added, removed, or changed in value, tag or kind, by dotted path.</summary>
    private static List<string> Changed(Flat before, Flat after) =>
        before.Leaves.Keys.Union(after.Leaves.Keys, StringComparer.Ordinal)
            .Where(k => !before.Leaves.TryGetValue(k, out var b) || !after.Leaves.TryGetValue(k, out var a) || b.Value != a.Value || b.Shape != a.Shape)
            .OrderBy(k => (before.Leaves.GetValueOrDefault(k) ?? after.Leaves[k]).Path, StringComparer.Ordinal)
            .ThenBy(k => k, StringComparer.Ordinal)
            .ToList();

    /// <summary>Every leaf and node of every document (sequence items by index).</summary>
    private static Flat Flatten(string yaml)
    {
        var stream = SafeYaml.Load(yaml);
        var flat = new Flat();
        for (var doc = 0; doc < stream.Documents.Count; doc++)
            Walk(stream.Documents[doc].RootNode, doc, "", $"{doc}\u0000", flat, 0);
        return flat;
    }

    private static void Walk(YamlNode node, int doc, string path, string structure, Flat flat, int depth)
    {
        if (depth > MaxDepth)
            throw new YamlException(node.Start, node.End, $"the YAML nests deeper than {MaxDepth} levels, or an alias contains itself");
        var shape = node switch
        {
            YamlMappingNode => new Shape(path, "mapping", ExplicitTag(node)),
            YamlSequenceNode => new Shape(path, "sequence", ExplicitTag(node)),
            YamlScalarNode scalar => new Shape(path, "value", ScalarTag(scalar)),
            _ => new Shape(path, node.NodeType.ToString(), ExplicitTag(node)),
        };
        if (!flat.Shapes.TryAdd($"{doc}\u0000{path}", shape))
            flat.Collision ??= path.Length == 0 ? "(the document root)" : path;
        if (flat.Shapes.Count > MaxNodes)
            throw new YamlException(node.Start, node.End, $"the YAML has more than {MaxNodes} nodes");

        switch (node)
        {
            case YamlMappingNode { Children.Count: > 0 } map:
                foreach (var (key, value) in map.Children)
                {
                    var text = key is YamlScalarNode s ? s.Value ?? "" : key.ToString();
                    Walk(value, doc, Join(path, text), $"{structure}\u0001m{shape.Tag}\u0002{ExplicitTag(key)}\u0002{text}", flat, depth + 1);
                }

                break;
            case YamlSequenceNode { Children.Count: > 0 } sequence:
                for (var i = 0; i < sequence.Children.Count; i++)
                {
                    var index = i.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    Walk(sequence.Children[i], doc, Join(path, index), $"{structure}\u0001s{shape.Tag}\u0002{index}", flat, depth + 1);
                }

                break;
            case YamlMappingNode:
                Add(flat, structure, new(path, "{}", shape));
                break;
            case YamlSequenceNode:
                Add(flat, structure, new(path, "[]", shape));
                break;
            case YamlScalarNode scalar:
                Add(flat, structure, new(path, scalar.Value, shape));
                break;
        }
    }

    /// <summary>Two keys that differ only in a way the structure does not show still never overwrite each other.</summary>
    private static void Add(Flat flat, string structure, Leaf leaf)
    {
        var key = structure;
        for (var n = 1; !flat.Leaves.TryAdd(key, leaf); n++)
            key = $"{structure}\u0003{n}";
    }

    private static string ExplicitTag(YamlNode node) => node.Tag.IsEmpty ? "" : node.Tag.Value;

    private static string ScalarTag(YamlScalarNode scalar) =>
        !scalar.Tag.IsEmpty ? scalar.Tag.Value : scalar.Style is ScalarStyle.Plain or ScalarStyle.Any ? "?" : "!";

    private static string Join(string path, string segment) => path.Length == 0 ? segment : path + "." + segment;

    /// <summary>
    /// A dotted key pattern: <c>**</c> is any number of segments (none included), <c>*</c> alone is one
    /// segment, and <c>*</c> inside a segment matches any characters in it. <c>**.image.tag</c> matches
    /// <c>image.tag</c> and <c>web.image.tag</c>.
    /// </summary>
    public static bool KeyMatches(string pattern, string key) =>
        Matches(pattern.Trim().Split('.'), 0, key.Split('.'), 0);

    private static bool Matches(string[] pattern, int p, string[] key, int k)
    {
        if (p == pattern.Length)
            return k == key.Length;
        if (pattern[p] == "**")
        {
            for (var skip = k; skip <= key.Length; skip++)
                if (Matches(pattern, p + 1, key, skip))
                    return true;
            return false;
        }

        return k < key.Length && SegmentMatches(pattern[p], key[k]) && Matches(pattern, p + 1, key, k + 1);
    }

    private static bool SegmentMatches(string pattern, string segment) => pattern == "*"
        || Regex.IsMatch(segment, "^" + Regex.Escape(pattern).Replace(@"\*", ".*") + "$", RegexOptions.CultureInvariant);
}
