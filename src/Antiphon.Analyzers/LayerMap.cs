using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text.RegularExpressions;

namespace Antiphon.Analyzers;

/// <summary>
/// The CARD-1729 layer map, src/Antiphon.Analyzers/Layering/layers.txt: <c>[edges]</c> lines <c>Layer -> Layer, Layer</c> (the
/// layers each layer may name besides its own; every layer has one) and <c>[rules]</c> lines <c>globs Layer</c>, where commas
/// separate globs, braces hold alternatives, <c>*</c> stays inside a folder and <c>**</c> spans folders. The first rule a path
/// matches gives its layer. <c>#</c> starts a comment. RcBoundary (scripts/lib/Antiphon.Nightly) reads the same grammar.
/// </summary>
public sealed class LayerMap
{
    public static readonly ImmutableArray<string> LayerNames = ImmutableArray.Create(
        "Host", "Core", "Persistence", "Git", "Runners", "Integrations", "Herdr", "Codex", "Review", "Application");

    private LayerMap(ImmutableArray<LayerRule> rules, ImmutableDictionary<string, ImmutableHashSet<string>> edges, ImmutableArray<string> errors)
    {
        Rules = rules;
        Edges = edges;
        Errors = errors;
    }

    public ImmutableArray<LayerRule> Rules { get; }

    public ImmutableDictionary<string, ImmutableHashSet<string>> Edges { get; }

    /// <summary>Lines that do not parse (<c>malformed-edge:</c>, <c>malformed-rule:</c>, <c>unknown-map-section:</c>) and <c>missing-edges:Layer</c>.</summary>
    public ImmutableArray<string> Errors { get; }

    public static LayerMap Parse(string text)
    {
        var errors = new List<string>();
        var rules = new List<LayerRule>();
        var edges = new Dictionary<string, ImmutableHashSet<string>>(StringComparer.Ordinal);
        var section = "";
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Split('#')[0].Trim();
            if (line.Length == 0) continue;
            if (line == "[edges]" || line == "[rules]")
            {
                section = line;
                continue;
            }

            if (section == "[edges]")
            {
                var arrow = line.IndexOf("->", StringComparison.Ordinal);
                var from = arrow < 0 ? "" : line.Substring(0, arrow).Trim();
                var to = arrow < 0 ? Array.Empty<string>() : line.Substring(arrow + 2).Split(',').Select(part => part.Trim()).Where(part => part.Length > 0).ToArray();
                if (arrow < 0 || line.IndexOf("->", arrow + 2, StringComparison.Ordinal) >= 0 || !LayerNames.Contains(from)
                    || to.Any(layer => !LayerNames.Contains(layer)) || edges.ContainsKey(from))
                    errors.Add("malformed-edge:" + line);
                else
                    edges[from] = to.ToImmutableHashSet(StringComparer.Ordinal);
            }
            else if (section == "[rules]")
            {
                var match = Regex.Match(line, @"^(\S(?:.*\S)?)\s+(\w+)$", RegexOptions.CultureInvariant);
                if (!match.Success || !LayerNames.Contains(match.Groups[2].Value))
                {
                    errors.Add("malformed-rule:" + line);
                    continue;
                }

                try
                {
                    var globs = ExpandGlobs(match.Groups[1].Value).Select(Glob).ToImmutableArray();
                    rules.Add(new LayerRule(match.Groups[1].Value, match.Groups[2].Value, globs));
                }
                catch (ArgumentException)
                {
                    errors.Add("malformed-rule:" + line);
                }
            }
            else
            {
                errors.Add("unknown-map-section:" + line);
            }
        }

        errors.AddRange(LayerNames.Where(layer => !edges.ContainsKey(layer)).Select(layer => "missing-edges:" + layer));
        return new LayerMap(rules.ToImmutableArray(), edges.ToImmutableDictionary(StringComparer.Ordinal), errors.ToImmutableArray());
    }

    /// <summary>The layer of a repository path, or null when no rule maps it.</summary>
    public string? LayerOf(string path)
    {
        foreach (var rule in Rules)
            if (rule.Matches(path)) return rule.Layer;
        return null;
    }

    public bool MayDepend(string from, string to) => from == to || Edges.TryGetValue(from, out var allowed) && allowed.Contains(to);

    /// <summary>The rules no path matches (<c>dead-rule:</c> in the census).</summary>
    public IEnumerable<string> DeadRules(IReadOnlyCollection<string> paths) =>
        Rules.Where(rule => !paths.Any(rule.Matches)).Select(rule => rule.Patterns);

    private static Regex Glob(string pattern) => new("^" + Regex.Escape(pattern)
        .Replace(@"\*\*", "\u0001").Replace(@"\*", "[^/]*").Replace("\u0001", ".*") + "$", RegexOptions.CultureInvariant);

    private static IEnumerable<string> ExpandGlobs(string pattern)
    {
        var depth = 0;
        var start = 0;
        for (var i = 0; i < pattern.Length; i++)
        {
            if (pattern[i] == '{') depth++;
            if (pattern[i] == '}') depth--;
            if (depth < 0 || depth > 1) throw new ArgumentException("unbalanced glob: " + pattern);
            if (pattern[i] != ',' || depth != 0) continue;
            foreach (var part in ExpandGlobs(pattern.Substring(start, i - start).Trim())) yield return part;
            start = i + 1;
        }

        if (depth != 0) throw new ArgumentException("unbalanced glob: " + pattern);
        var last = pattern.Substring(start).Trim();
        var open = last.IndexOf('{');
        if (open >= 0)
        {
            var close = last.IndexOf('}', open);
            foreach (var alternative in last.Substring(open + 1, close - open - 1).Split(','))
                foreach (var part in ExpandGlobs(last.Substring(0, open) + alternative + last.Substring(close + 1))) yield return part;
        }
        else
        {
            if (last.Length == 0 || last.StartsWith("/", StringComparison.Ordinal) || last.Contains("\\") || last.Split('/').Contains("..")
                || Regex.IsMatch(last, @"[^A-Za-z0-9_./*\-]")) throw new ArgumentException("invalid glob: " + last);
            yield return last;
        }
    }
}

public sealed class LayerRule
{
    internal LayerRule(string patterns, string layer, ImmutableArray<Regex> globs)
    {
        Patterns = patterns;
        Layer = layer;
        Globs = globs;
    }

    public string Patterns { get; }

    public string Layer { get; }

    private ImmutableArray<Regex> Globs { get; }

    public bool Matches(string path) => Globs.Any(glob => glob.IsMatch(path));
}

/// <summary>
/// The CARD-1729 allow list, src/Antiphon.Analyzers/Layering/allowlist.txt: a <c>strict: true</c> header, then
/// <c># slice name</c> groups of rows <c>from-file -> TypeName @ declaring-file</c>; other <c>#</c> lines are comments. A row
/// lets one file keep naming one type across a forbidden edge until its slice moves it.
/// </summary>
public sealed class LayerAllowList
{
    private LayerAllowList(ImmutableArray<LayerAllowRow> rows, ImmutableArray<string> errors)
    {
        Rows = rows;
        Errors = errors;
    }

    public ImmutableArray<LayerAllowRow> Rows { get; }

    /// <summary><c>missing-mode-header</c>, <c>malformed-row:</c>, <c>ungrouped-row:</c> and <c>duplicate-row:</c>.</summary>
    public ImmutableArray<string> Errors { get; }

    public static LayerAllowList Parse(string text)
    {
        var errors = new List<string>();
        var rows = new List<LayerAllowRow>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var lines = text.Replace("\r", "").Split('\n');
        // Strict since phase 0 ended: every crossing outside the rows fails. The header stays so a reader sees the mode.
        var header = lines[0] == "strict: true";
        if (!header) errors.Add("missing-mode-header");
        string? slice = null;
        foreach (var raw in lines.Skip(header ? 1 : 0))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith("# slice ", StringComparison.Ordinal))
            {
                slice = line.Substring(8).Trim();
                if (slice.Length == 0) slice = null;
                continue;
            }

            if (line.StartsWith("#", StringComparison.Ordinal)) continue;
            var match = Regex.Match(line, @"^(\S+) -> ([A-Za-z_][A-Za-z0-9_]*) @ (\S+)$", RegexOptions.CultureInvariant);
            if (!match.Success)
            {
                errors.Add("malformed-row:" + line);
                continue;
            }

            if (slice is null) errors.Add("ungrouped-row:" + line);
            if (!seen.Add(line)) errors.Add("duplicate-row:" + line);
            rows.Add(new LayerAllowRow(slice ?? "", match.Groups[1].Value, match.Groups[2].Value, match.Groups[3].Value));
        }

        return new LayerAllowList(rows.ToImmutableArray(), errors.ToImmutableArray());
    }
}

public sealed class LayerAllowRow
{
    internal LayerAllowRow(string slice, string from, string type, string to)
    {
        Slice = slice;
        From = from;
        Type = type;
        To = to;
    }

    public string Slice { get; }

    public string From { get; }

    public string Type { get; }

    public string To { get; }

    public override string ToString() => From + " -> " + Type + " @ " + To;
}
