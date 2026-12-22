using System.Globalization;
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
/// open on them. GitHub #365: a value outside its <c>KeyBounds</c> entry is one too.
/// </summary>
public sealed record SimpleChangeMismatch(string RuleId, string Path, string Key, string Value, string Pattern, bool RequiresHuman)
{
    public string Kind { get; init; } = SimpleChangeMismatchKinds.Refused;

    /// <summary>GitHub #365: the value at the base, for a <c>MaxFactor</c> bound; null for a new key and for the other kinds.</summary>
    public string? Old { get; init; }

    /// <summary>GitHub #365: what a <c>KeyBounds</c> entry found (a factor, or why the bound is not usable); null otherwise.</summary>
    public string? Detail { get; init; }

    public string Reason => Kind switch
    {
        SimpleChangeMismatchKinds.Removed => $"simple-change {RuleId}: the value of {Key} in {Path} was removed",
        SimpleChangeMismatchKinds.TimedOut => $"simple-change {RuleId}: pattern {Pattern} timed out on the value of {Key} in {Path}",
        SimpleChangeMismatchKinds.Invalid when Detail is not null => $"simple-change {RuleId}: {Detail}, so the value of {Key} in {Path} was not checked",
        SimpleChangeMismatchKinds.Invalid => $"simple-change {RuleId}: pattern {Pattern} is invalid, so the value of {Key} in {Path} was not checked",
        SimpleChangeMismatchKinds.OutOfRange => $"simple-change {RuleId}: value '{Value}' of {Key} in {Path} is outside {Pattern}",
        SimpleChangeMismatchKinds.NotANumber => $"simple-change {RuleId}: value '{Value}' of {Key} in {Path} is not a number ({Pattern})",
        SimpleChangeMismatchKinds.Factor =>
            $"simple-change {RuleId}: the value of {Key} in {Path} went from {(Old is null ? "nothing" : $"'{Old}'")} to '{Value}': {Detail}",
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

    /// <summary>GitHub #365: a number outside a bound's <c>Min</c> and <c>Max</c>.</summary>
    public const string OutOfRange = "out-of-range";

    /// <summary>GitHub #365: a bound with a range or factor met a value that is not a number.</summary>
    public const string NotANumber = "not-a-number";

    /// <summary>GitHub #365: a change beyond a bound's <c>MaxFactor</c>, or one with no factor (a new key, 0, a change of sign).</summary>
    public const string Factor = "factor";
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
            if (!rule.AllowedKeys.Any(k => KeyMatches(k, path)) && BoundFor(rule, path) is null)
                return $"key {path} is not an allowed key";
            paths.Add(path);
        }

        // Every changed key is allowed: only now is a refused value the rule's own decision (GitHub #99). A value the pattern could
        // not accept for any reason (removed, timed out, or an invalid pattern) is a mismatch too, so a human rule fails closed.
        // GitHub #365: a key a KeyBounds entry matches is checked by that bound alone, and ValuePattern checks the rest.
        var requiresHuman = string.Equals(rule.OnPatternMismatch?.Trim(), "human", StringComparison.OrdinalIgnoreCase);
        SimpleChangeMismatch Mismatch(string key, string value, string kind, string text) =>
            new(rule.Id, file.Path, key, value, text, requiresHuman) { Kind = kind };

        Regex? pattern = null;
        if (!string.IsNullOrWhiteSpace(rule.ValuePattern))
        {
            try
            {
                pattern = new Regex(rule.ValuePattern, RegexOptions.CultureInvariant, PatternTimeout);
            }
            catch (ArgumentException ex)
            {
                mismatch = Mismatch(paths.FirstOrDefault() ?? "(no changed value)", "", SimpleChangeMismatchKinds.Invalid, rule.ValuePattern);
                return $"its ValuePattern {rule.ValuePattern} is not a valid regular expression ({ex.Message})";
            }
        }

        foreach (var composite in changed)
        {
            var path = (before.Leaves.GetValueOrDefault(composite) ?? after.Leaves[composite]).Path;
            var bound = BoundFor(rule, path);
            if (bound is null ? pattern is null : !HasParts(bound))
                continue;
            if (!after.Leaves.TryGetValue(composite, out var value) || value.Value is null)
            {
                mismatch = Mismatch(path, "", SimpleChangeMismatchKinds.Removed, bound is null ? rule.ValuePattern! : DescribeBound(bound));
                return $"key {path} was removed";
            }

            if (bound is not null)
            {
                var old = before.Leaves.GetValueOrDefault(composite)?.Value;
                if (BoundBroken(bound, path, old, value.Value, out var failure) is { } broken)
                {
                    mismatch = Mismatch(path, value.Value, failure.Kind, failure.Text) with { Old = old, Detail = failure.Detail };
                    return broken + " (KeyBounds)";
                }

                continue;
            }

            bool matches;
            try
            {
                matches = pattern!.IsMatch(value.Value);
            }
            catch (RegexMatchTimeoutException)
            {
                mismatch = Mismatch(path, value.Value, SimpleChangeMismatchKinds.TimedOut, rule.ValuePattern!);
                return $"its ValuePattern {rule.ValuePattern} timed out on the value of {path}";
            }

            if (!matches)
            {
                mismatch = Mismatch(path, value.Value, SimpleChangeMismatchKinds.Refused, rule.ValuePattern!);
                return $"key {path} value '{value.Value}' does not match {rule.ValuePattern}";
            }
        }

        // GitHub #141: the parsed tree hides line endings, whitespace, comments and order, so a whole-file rewrite plus one
        // allowed bump read as simple. Every raw line that changed must be a line of a changed allowed key.
        if (!rule.AllowFormattingChanges && RawDiffBroken(file.Before, file.After, before, after, changed, paths.Distinct(StringComparer.Ordinal).Count()) is { } raw)
            return raw;

        keys = paths.Distinct(StringComparer.Ordinal).ToList();
        values = changed
            .Select(c => new SimpleChangeValue((before.Leaves.GetValueOrDefault(c) ?? after.Leaves[c]).Path,
                before.Leaves.GetValueOrDefault(c)?.Value, after.Leaves.GetValueOrDefault(c)?.Value))
            .ToList();
        return null;
    }

    private static readonly TimeSpan PatternTimeout = TimeSpan.FromSeconds(1);

    /// <summary>GitHub #365: the first of the rule's <c>KeyBounds</c> whose key matches <paramref name="path"/>, or null.</summary>
    private static ReviewSimpleChangeKeyBound? BoundFor(ReviewSimpleChangeRule rule, string path) =>
        rule.KeyBounds?.FirstOrDefault(b => b is not null && !string.IsNullOrWhiteSpace(b.Key) && KeyMatches(b.Key, path));

    private static bool HasParts(ReviewSimpleChangeKeyBound bound) =>
        !string.IsNullOrWhiteSpace(bound.Pattern) || bound.Min is not null || bound.Max is not null || bound.MaxFactor is not null;

    /// <summary>GitHub #365: a bound as a reason names it, for example <c>^[0-9]+$, 0..1000, MaxFactor 10</c>.</summary>
    public static string DescribeBound(ReviewSimpleChangeKeyBound bound)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(bound.Pattern))
            parts.Add(bound.Pattern);
        if (RangeText(bound) is { } range)
            parts.Add(range);
        if (bound.MaxFactor is { } factor)
            parts.Add($"MaxFactor {Number(factor)}");
        return parts.Count == 0 ? "no bound" : string.Join(", ", parts);
    }

    private static string? RangeText(ReviewSimpleChangeKeyBound bound) => (bound.Min, bound.Max) switch
    {
        ({ } min, { } max) => $"{Number(min)}..{Number(max)}",
        ({ } min, null) => $">= {Number(min)}",
        (null, { } max) => $"<= {Number(max)}",
        _ => null,
    };

    private static string Number(decimal value) => value.ToString("0.############################", CultureInfo.InvariantCulture);

    private static bool TryNumber(string text, out decimal value) =>
        decimal.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value);

    /// <summary>GitHub #365: why a value failed its bound: the mismatch kind, the part of the bound it failed, and any detail.</summary>
    private readonly record struct BoundFailure(string Kind, string Text, string? Detail = null);

    /// <summary>
    /// GitHub #365: null when <paramref name="value"/> keeps to <paramref name="bound"/>; else why not. The parts are checked in
    /// order: the bound itself (Min above Max, or MaxFactor below 1, is not usable), the pattern, the number and its range, then the
    /// factor from <paramref name="old"/>.
    /// </summary>
    private static string? BoundBroken(ReviewSimpleChangeKeyBound bound, string path, string? old, string value, out BoundFailure failure)
    {
        failure = default;
        if (bound.Min > bound.Max || bound.MaxFactor < 1)
        {
            var problem = bound.Min > bound.Max ? $"has Min {Number(bound.Min!.Value)} above Max {Number(bound.Max!.Value)}"
                : $"has MaxFactor {Number(bound.MaxFactor!.Value)} below 1";
            failure = new(SimpleChangeMismatchKinds.Invalid, DescribeBound(bound), $"the bound for {bound.Key} {problem}");
            return $"its bound for {bound.Key} {problem}";
        }

        if (!string.IsNullOrWhiteSpace(bound.Pattern))
        {
            Regex regex;
            try
            {
                regex = new Regex(bound.Pattern, RegexOptions.CultureInvariant, PatternTimeout);
            }
            catch (ArgumentException ex)
            {
                failure = new(SimpleChangeMismatchKinds.Invalid, bound.Pattern);
                return $"its bound pattern {bound.Pattern} for {bound.Key} is not a valid regular expression ({ex.Message})";
            }

            bool matches;
            try
            {
                matches = regex.IsMatch(value);
            }
            catch (RegexMatchTimeoutException)
            {
                failure = new(SimpleChangeMismatchKinds.TimedOut, bound.Pattern);
                return $"its bound pattern {bound.Pattern} timed out on the value of {path}";
            }

            if (!matches)
            {
                failure = new(SimpleChangeMismatchKinds.Refused, bound.Pattern);
                return $"key {path} value '{value}' does not match {bound.Pattern}";
            }
        }

        if (bound.Min is null && bound.Max is null && bound.MaxFactor is null)
            return null;
        var numeric = string.Join(", ", new[] { RangeText(bound), bound.MaxFactor is { } f ? $"MaxFactor {Number(f)}" : null }.OfType<string>());
        if (!TryNumber(value, out var number))
        {
            failure = new(SimpleChangeMismatchKinds.NotANumber, numeric);
            return $"key {path} value '{value}' is not a number ({numeric})";
        }

        if (number < bound.Min || number > bound.Max)
        {
            failure = new(SimpleChangeMismatchKinds.OutOfRange, RangeText(bound)!);
            return $"key {path} value '{value}' is outside {RangeText(bound)}";
        }

        if (bound.MaxFactor is not { } maxFactor)
            return null;
        var limit = $"MaxFactor {Number(maxFactor)}";
        string? detail = null;
        if (old is null)
            detail = $"a new key has no old value to compare with {limit}";
        else if (!TryNumber(old, out var previous))
            detail = $"the old value is not a number, so {limit} cannot compare it";
        else if (previous != number)
        {
            if (previous == 0 || number == 0 || Math.Sign(previous) != Math.Sign(number))
                detail = $"a change to or from 0, or of sign, has no factor within {limit}";
            else
            {
                double a = Math.Abs((double)previous), b = Math.Abs((double)number);
                var ratio = Math.Max(a, b) / Math.Min(a, b);
                if (ratio > (double)maxFactor)
                    detail = $"a factor of {ratio.ToString("0.##", CultureInfo.InvariantCulture)}, more than {limit}";
            }
        }

        if (detail is null)
            return null;
        failure = new(SimpleChangeMismatchKinds.Factor, limit, detail);
        return $"key {path} went from {(old is null ? "nothing" : $"'{old}'")} to '{value}': {detail}";
    }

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

    private sealed record Leaf(string Path, string? Value, Shape Shape)
    {
        /// <summary>GitHub #141: where the leaf sits in the raw text, so the raw diff can be checked against it.</summary>
        public LineSpan Span { get; init; }
    }

    /// <summary>
    /// GitHub #141: a leaf's place in the raw text, in YamlDotNet's 1-based lines and columns: the line of its mapping key
    /// (0 for a sequence item or a document root) and the start and end of its value node.
    /// </summary>
    private readonly record struct LineSpan(int KeyLine, int StartLine, int EndLine, int EndColumn);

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
            Walk(stream.Documents[doc].RootNode, doc, "", $"{doc}\u0000", flat, 0, 0);
        return flat;
    }

    private static void Walk(YamlNode node, int doc, string path, string structure, Flat flat, int depth, int keyLine)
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
                    Walk(value, doc, Join(path, text), $"{structure}\u0001m{shape.Tag}\u0002{ExplicitTag(key)}\u0002{text}", flat, depth + 1,
                        (int)key.Start.Line);
                }

                break;
            case YamlSequenceNode { Children.Count: > 0 } sequence:
                for (var i = 0; i < sequence.Children.Count; i++)
                {
                    var index = i.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    Walk(sequence.Children[i], doc, Join(path, index), $"{structure}\u0001s{shape.Tag}\u0002{index}", flat, depth + 1, 0);
                }

                break;
            case YamlMappingNode:
                Add(flat, structure, new(path, "{}", shape) { Span = SpanOf(node, keyLine) });
                break;
            case YamlSequenceNode:
                Add(flat, structure, new(path, "[]", shape) { Span = SpanOf(node, keyLine) });
                break;
            case YamlScalarNode scalar:
                Add(flat, structure, new(path, scalar.Value, shape) { Span = SpanOf(node, keyLine) });
                break;
        }
    }

    /// <summary>An empty value (<c>tag:</c>) is a zero-width node marked at the next token, often on the next line: it owns its key's line only.</summary>
    private static LineSpan SpanOf(YamlNode node, int keyLine) =>
        node.Start.Index == node.End.Index && keyLine > 0
            ? new(keyLine, keyLine, keyLine, 1)
            : new(keyLine, (int)node.Start.Line, (int)node.End.Line, (int)node.End.Column);

    /// <summary>
    /// GitHub #141: null when every raw line that differs between <paramref name="beforeText"/> and <paramref name="afterText"/>
    /// is a line of one of the <paramref name="changed"/> leaves; otherwise why not, naming a line-ending change first. Line
    /// endings are significant. The lines outside the changed leaves must be identical and in the same order on both sides,
    /// and each changed leaf present on both sides must keep its place among them. A leaf's lines run from its key's line
    /// to the last line of its value (a block scalar's own lines included); a parent key's line is not a leaf's line, so a
    /// new or removed parent is not simple.
    /// </summary>
    private static string? RawDiffBroken(string beforeText, string afterText, Flat before, Flat after, IReadOnlyList<string> changed, int changedKeys)
    {
        // YamlDotNet counts these as line breaks too; rather than risk counting lines differently from it, refuse them.
        if (beforeText.IndexOfAny(UnicodeBreaks) >= 0 || afterText.IndexOfAny(UnicodeBreaks) >= 0)
            return "it contains a Unicode line separator (U+0085, U+2028 or U+2029), so its raw lines cannot be checked";

        var a = RawLines(beforeText);
        var b = RawLines(afterText);
        var reasons = new List<string>();

        var (styleA, describeA) = Endings(a);
        var (styleB, describeB) = Endings(b);
        if (styleA != styleB)
            reasons.Add($"line endings changed {describeA} -> {describeB}");

        var tokensA = Tokens(a, before, after, changed);
        var tokensB = Tokens(b, after, before, changed);
        var first = 0;
        while (first < tokensA.Count && first < tokensB.Count && tokensA[first].Token == tokensB[first].Token)
            first++;
        if (first < tokensA.Count || first < tokensB.Count)
        {
            var lines = ChangedLineCount(a, b);
            var where = first < tokensB.Count ? $"head line {tokensB[first].Line}" : $"base line {tokensA[first].Line}";
            reasons.Add($"raw diff changes {lines} {Plural(lines, "line")} but only {changedKeys} allowed {Plural(changedKeys, "key")} changed"
                + $" ({where} is not a line of a changed key)");
        }

        return reasons.Count == 0 ? null : string.Join("; ", reasons);
    }

    private static readonly char[] UnicodeBreaks = [(char)0x85, (char)0x2028, (char)0x2029];

    /// <summary>A diff larger than this many line pairs reports an upper bound for its size instead of an exact count.</summary>
    private const long MaxDiffCells = 16_000_000;

    private static string Plural(int n, string word) => n == 1 ? word : word + "s";

    /// <summary>The raw lines of <paramref name="text"/>, each with its own terminator (CRLF, LF or a lone CR, as YAML counts them).</summary>
    private static List<string> RawLines(string text)
    {
        var lines = new List<string>();
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                i++;
            else if (text[i] is not ('\r' or '\n'))
                continue;
            lines.Add(text[start..(i + 1)]);
            start = i + 1;
        }

        if (start < text.Length)
            lines.Add(text[start..]);
        return lines;
    }

    /// <summary>The file's line-ending style (<c>LF</c>, <c>CRLF</c>, <c>CR</c>, <c>mixed</c> or <c>none</c>) and how to name it.</summary>
    private static (string Style, string Describe) Endings(List<string> lines)
    {
        int crlf = 0, lf = 0, cr = 0;
        foreach (var line in lines)
        {
            if (line.EndsWith("\r\n", StringComparison.Ordinal))
                crlf++;
            else if (line.EndsWith('\n'))
                lf++;
            else if (line.EndsWith('\r'))
                cr++;
        }

        var kinds = new List<string>();
        if (crlf > 0)
            kinds.Add($"{crlf} CRLF");
        if (lf > 0)
            kinds.Add($"{lf} LF");
        if (cr > 0)
            kinds.Add($"{cr} CR");
        return kinds.Count switch
        {
            0 => ("none", "no line endings"),
            1 => (crlf > 0 ? "CRLF" : lf > 0 ? "LF" : "CR", crlf > 0 ? "CRLF" : lf > 0 ? "LF" : "CR"),
            _ => ("mixed", $"mixed ({string.Join(", ", kinds)})"),
        };
    }

    /// <summary>
    /// One side's raw lines as a sequence to compare with the other side's: a line outside every changed leaf is itself (with
    /// its terminator); the lines of the changed leaves present on both sides are one token naming those leaves (so a value
    /// may take more or fewer lines); the lines of a leaf present on this side only are left out. Each token keeps its
    /// 1-based line number.
    /// </summary>
    private static List<(string Token, int Line)> Tokens(List<string> lines, Flat side, Flat other, IReadOnlyList<string> changed)
    {
        var owners = new List<string>?[lines.Count];
        var oneSided = new bool[lines.Count];
        foreach (var composite in changed)
        {
            if (!side.Leaves.TryGetValue(composite, out var leaf))
                continue;
            var bothSides = other.Leaves.ContainsKey(composite);
            foreach (var line in LeafLines(leaf.Span, lines))
            {
                if (bothSides)
                    (owners[line - 1] ??= new List<string>()).Add(composite);
                else
                    oneSided[line - 1] = true;
            }
        }

        var tokens = new List<(string Token, int Line)>();
        string? previousOwned = null;
        for (var i = 0; i < lines.Count; i++)
        {
            if (owners[i] is { } names)
            {
                var token = "\u0001" + string.Join("\u0002", names.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
                if (token != previousOwned)
                    tokens.Add((token, i + 1));
                previousOwned = token;
                continue;
            }

            if (oneSided[i])
                continue;
            tokens.Add(("\u0000" + lines[i], i + 1));
            previousOwned = null;
        }

        return tokens;
    }

    /// <summary>
    /// The 1-based lines a leaf owns: its key's line through the last line of its value. A value node's end can sit on the
    /// next line (a block scalar ends after its trailing line breaks and the next line's indentation), so the end line counts
    /// only when the value put something other than whitespace on it. An alias's value sits at its anchor, before the key:
    /// then the key's line and the anchor's lines both count.
    /// </summary>
    private static IEnumerable<int> LeafLines(LineSpan span, List<string> lines)
    {
        var start = Math.Max(1, span.StartLine);
        var last = span.EndLine;
        if (last > start && last - 1 < lines.Count)
        {
            var text = lines[last - 1];
            var before = text[..Math.Clamp(span.EndColumn - 1, 0, text.Length)];
            if (string.IsNullOrWhiteSpace(before))
                last--;
        }

        last = Math.Min(Math.Max(last, start), lines.Count);
        var first = span.KeyLine > 0 && span.KeyLine <= start ? span.KeyLine : start;
        if (span.KeyLine > 0 && span.KeyLine <= lines.Count && span.KeyLine > start)
            yield return span.KeyLine;
        for (var line = first; line <= last; line++)
            yield return line;
    }

    /// <summary>
    /// How many lines a line diff of the two sides changes: the larger of the lines removed and the lines added, from the
    /// longest common subsequence after the common start and end are trimmed (line endings significant). A very large
    /// difference reports the larger trimmed side instead.
    /// </summary>
    private static int ChangedLineCount(List<string> a, List<string> b)
    {
        var start = 0;
        while (start < a.Count && start < b.Count && a[start] == b[start])
            start++;
        int endA = a.Count, endB = b.Count;
        while (endA > start && endB > start && a[endA - 1] == b[endB - 1])
        {
            endA--;
            endB--;
        }

        int n = endA - start, m = endB - start;
        if ((long)n * m > MaxDiffCells)
            return Math.Max(n, m);

        var previous = new int[m + 1];
        var current = new int[m + 1];
        for (var i = 1; i <= n; i++)
        {
            current[0] = 0;
            for (var j = 1; j <= m; j++)
                current[j] = a[start + i - 1] == b[start + j - 1] ? previous[j - 1] + 1 : Math.Max(previous[j], current[j - 1]);
            (previous, current) = (current, previous);
        }

        var common = previous[m];
        return Math.Max(n - common, m - common);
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
