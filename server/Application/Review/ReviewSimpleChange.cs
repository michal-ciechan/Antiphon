using System.Text.RegularExpressions;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.FileSystemGlobbing;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Antiphon.Server.Application.Review;

/// <summary>One changed file a simple-change rule explains, with the YAML keys that changed in it.</summary>
public sealed record SimpleChangeFile(string Path, string RuleId, IReadOnlyList<string> Keys);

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

/// <summary>A value a simple-change rule's pattern refused (GitHub #99), and whether that rule then requires a human.</summary>
public sealed record SimpleChangeMismatch(string RuleId, string Path, string Key, string Value, string Pattern, bool RequiresHuman)
{
    public string Reason => $"simple-change {RuleId}: value '{Value}' of {Key} in {Path} does not match {Pattern}";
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
                var broken = Explain(file, rule, out var keys, out var mismatch);
                if (broken is null)
                {
                    hit = new(file.Path, rule.Id, keys);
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
    private static string? Explain(FileChange file, ReviewSimpleChangeRule rule, out IReadOnlyList<string> keys, out SimpleChangeMismatch? mismatch)
    {
        keys = [];
        mismatch = null;
        if (!FileMatches(rule, file.Path))
            return "the file is outside the rule's files";
        if (!file.Modified || file.Before is null || file.After is null)
            return "the file was added, deleted or renamed";

        Dictionary<string, Leaf> before, after;
        try
        {
            before = Flatten(file.Before);
            after = Flatten(file.After);
        }
        catch (YamlException ex)
        {
            return $"not valid YAML ({ex.Start.Line}:{ex.Start.Column})";
        }

        var changed = before.Keys.Union(after.Keys, StringComparer.Ordinal)
            .Where(k => !before.TryGetValue(k, out var b) || !after.TryGetValue(k, out var a) || b.Value != a.Value)
            .Order(StringComparer.Ordinal)
            .ToList();
        var pattern = string.IsNullOrWhiteSpace(rule.ValuePattern) ? null : new Regex(rule.ValuePattern, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        var paths = new List<string>();
        foreach (var composite in changed)
        {
            var path = (before.GetValueOrDefault(composite) ?? after[composite]).Path;
            if (!rule.AllowedKeys.Any(k => KeyMatches(k, path)))
                return $"key {path} is not an allowed key";
            paths.Add(path);
        }

        // Every changed key is allowed: only now is a refused value the rule's own decision (GitHub #99).
        if (pattern is not null)
        {
            foreach (var composite in changed)
            {
                var path = (before.GetValueOrDefault(composite) ?? after[composite]).Path;
                if (!after.TryGetValue(composite, out var value) || value.Value is null)
                    return $"key {path} was removed";
                if (!pattern.IsMatch(value.Value))
                {
                    mismatch = new SimpleChangeMismatch(rule.Id, file.Path, path, value.Value, rule.ValuePattern!,
                        string.Equals(rule.OnPatternMismatch?.Trim(), "human", StringComparison.OrdinalIgnoreCase));
                    return $"key {path} value '{value.Value}' does not match {rule.ValuePattern}";
                }
            }
        }

        keys = paths;
        return null;
    }

    private sealed record Leaf(string Path, string? Value);

    /// <summary>
    /// The YAML values that differ between two versions of a file, by dotted path (GitHub #95 reads image bumps with it).
    /// A value absent on one side is null there. Throws <see cref="YamlException"/> for text that is not YAML.
    /// </summary>
    public static IReadOnlyList<(string Path, string? Before, string? After)> ChangedValues(string before, string after)
    {
        var a = Flatten(before);
        var b = Flatten(after);
        return a.Keys.Union(b.Keys, StringComparer.Ordinal)
            .Where(k => !a.TryGetValue(k, out var x) || !b.TryGetValue(k, out var y) || x.Value != y.Value)
            .Order(StringComparer.Ordinal)
            .Select(k => ((a.GetValueOrDefault(k) ?? b[k]).Path, a.GetValueOrDefault(k)?.Value, b.GetValueOrDefault(k)?.Value))
            .ToList();
    }

    /// <summary>Every leaf of every document, keyed by document index and dotted path (sequence items by index).</summary>
    private static Dictionary<string, Leaf> Flatten(string yaml)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(yaml));
        var leaves = new Dictionary<string, Leaf>(StringComparer.Ordinal);
        for (var doc = 0; doc < stream.Documents.Count; doc++)
            Walk(stream.Documents[doc].RootNode, doc, "", leaves);
        return leaves;
    }

    private static void Walk(YamlNode node, int doc, string path, Dictionary<string, Leaf> leaves)
    {
        switch (node)
        {
            case YamlMappingNode { Children.Count: > 0 } map:
                foreach (var (key, value) in map.Children)
                    Walk(value, doc, Join(path, key is YamlScalarNode s ? s.Value ?? "" : key.ToString()), leaves);
                break;
            case YamlSequenceNode { Children.Count: > 0 } sequence:
                for (var i = 0; i < sequence.Children.Count; i++)
                    Walk(sequence.Children[i], doc, Join(path, i.ToString(System.Globalization.CultureInfo.InvariantCulture)), leaves);
                break;
            case YamlMappingNode:
                leaves[$"{doc}\u0000{path}"] = new(path, "{}");
                break;
            case YamlSequenceNode:
                leaves[$"{doc}\u0000{path}"] = new(path, "[]");
                break;
            case YamlScalarNode scalar:
                leaves[$"{doc}\u0000{path}"] = new(path, scalar.Value);
                break;
        }
    }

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
