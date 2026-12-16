using System.Text.RegularExpressions;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Server.Application.Review;

internal sealed record ReviewContextDocument(string Text, ReviewUnitParse Parse, IReadOnlyList<ReviewVerifyUnits.Unit> Units,
    HashSet<string> Words);

internal static partial class ReviewRelatedFiles
{
    internal const int MaxRelatedPaths = 100;
    private const int MaxCatalogPaths = 8_000;
    internal const int MaxSeeds = 24;
    private const int MaxScannedPaths = 64;
    private const int MaxGrepHits = 2;
    private const int MaxGrepLineChars = 180;

    private static readonly HashSet<string> SourceExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".py", ".pyi", ".c", ".cc", ".cpp", ".cxx", ".h", ".hh", ".hpp", ".hxx", ".ipp",
        ".ts", ".tsx", ".js", ".jsx", ".go", ".java", ".kt", ".rs", ".rb", ".sql",
    };

    internal static bool IsSource(string path) => SourceExtensions.Contains(Path.GetExtension(path));

    internal static bool IsTest(string path) =>
        path.Split('/').SkipLast(1).Any(segment => segment.Equals("tests", StringComparison.OrdinalIgnoreCase)
            || segment.Equals("test", StringComparison.OrdinalIgnoreCase) || segment.EndsWith(".Tests", StringComparison.OrdinalIgnoreCase)
            || segment is "__tests__" or "spec")
        || !string.Equals(PairName(path), Path.GetFileNameWithoutExtension(path), StringComparison.OrdinalIgnoreCase);

    internal static async Task<IReadOnlyList<string>> DiscoverAsync(ReviewWalk walk, IReadOnlyList<string> seeds,
        IReadOnlyList<string> checkout, IReadOnlyList<string> changed, CancellationToken ct)
    {
        var seedPaths = seeds.Where(IsSource).Take(MaxSeeds).ToArray();
        if (seedPaths.Length == 0)
            return [];

        var catalog = checkout.Where(IsSource).Take(MaxCatalogPaths).Where(ReviewContextSource.AllowsPath).ToArray();
        var changedPaths = changed.ToHashSet(StringComparer.Ordinal);
        var scores = new Dictionary<string, int>(StringComparer.Ordinal);
        var names = seedPaths.Select(PairName).Where(name => name.Length >= 3).ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var path in catalog)
        {
            if (seedPaths.Any(seed => DirectoryOf(seed) == DirectoryOf(path)))
                Offer(path, 5);
            if (names.Contains(PairName(path)) && seedPaths.Any(seed => IsTest(seed) != IsTest(path)
                && Family(seed) == Family(path)
                && PairName(seed).Equals(PairName(path), StringComparison.OrdinalIgnoreCase)))
                Offer(path, 40);
        }

        var symbols = new HashSet<string>(StringComparer.Ordinal);
        var references = new HashSet<string>(StringComparer.Ordinal);
        var imports = new List<(string Seed, string Name)>();
        foreach (var seed in seedPaths)
        {
            if (await walk.ContextDocumentAsync(seed, ct) is not { } document)
                continue;
            symbols.UnionWith(Symbols(document));
            references.UnionWith(document.Words);
            var dependencies = document.Parse.Spans.Count > 0 || document.Parse.Imports.Count > 0
                ? document.Parse.Imports : LexicalImports(document.Text);
            imports.AddRange(dependencies.Take(64).Select(import => (seed, import)));
        }

        foreach (var path in catalog)
        {
            if (imports.Any(import => IsImportPath(import.Seed, import.Name, path)))
                Offer(path, 60);
        }

        // Share a fixed scan across checks. Rank candidates near the changed projects first.
        var directories = changed.Where(IsSource).Take(MaxSeeds).Select(DirectoryOf)
            .Where(directory => directory.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
        var scan = catalog.Where(path => !changedPaths.Contains(path))
            .OrderByDescending(path => directories.Any(directory => path.StartsWith(directory + "/", StringComparison.Ordinal)))
            .ThenBy(path => path, StringComparer.Ordinal).Take(MaxScannedPaths);

        foreach (var path in scan.Concat(scores.Keys.Order(StringComparer.Ordinal).Take(MaxSeeds)).Distinct(StringComparer.Ordinal).ToArray())
        {
            if (await walk.ContextDocumentAsync(path, ct) is not { } document)
                continue;
            var definitions = Symbols(document).ToArray();
            var overlap = definitions.Count(references.Contains) + symbols.Count(document.Words.Contains);
            if (overlap > 0)
                Offer(path, 10 + Math.Min(15, overlap));
            if (imports.Any(import => Family(import.Seed) == "cs" && Family(path) == "cs"
                && document.Parse.Namespaces.Any(ns => import.Name == ns
                    || import.Name.StartsWith(ns + ".", StringComparison.Ordinal) && definitions.Any(
                        definition => import.Name.EndsWith("." + definition, StringComparison.Ordinal)))))
                Offer(path, 55);
        }

        return scores.OrderByDescending(entry => entry.Value).ThenBy(entry => entry.Key, StringComparer.Ordinal)
            .Take(MaxRelatedPaths).Select(entry => entry.Key).ToArray();

        void Offer(string path, int score)
        {
            if (!changedPaths.Contains(path) && !seedPaths.Contains(path, StringComparer.Ordinal))
                scores[path] = Math.Max(score, scores.GetValueOrDefault(path));
        }
    }

    // Only the range and symbol go into the plan. The decision call and the pack render the same numbered lines at the pinned head.
    internal sealed record GrepHit(ReviewContextPlanUnit Unit, string Text);

    internal static IReadOnlyList<GrepHit> Grep(ReviewContextDocument document, IReadOnlySet<string> changed)
    {
        if (!document.Words.Overlaps(changed))
            return [];

        var lines = document.Text.Split('\n');
        var hits = new List<GrepHit>();
        for (var i = 0; i < lines.Length && hits.Count < MaxGrepHits; i++)
        {
            if (string.IsNullOrWhiteSpace(lines[i]))
                continue;
            var symbol = ReviewVerifyUnits.Words(lines[i]).FirstOrDefault(changed.Contains);
            if (symbol is null)
                continue;

            var unit = new ReviewContextPlanUnit($"grep:{i + 1}", symbol, Math.Max(1, i), Math.Min(lines.Length, i + 2), 0);
            var text = Window(lines, unit);
            hits.Add(new(unit with { Tokens = (text.Length + 3) / 4 }, text));
            i += 2; // Skip overlapping windows.
        }
        return hits;
    }

    internal static bool IsGrep(ReviewContextPlanUnit unit) => unit.Id.StartsWith("grep:", StringComparison.Ordinal);

    internal static string? GrepText(ReviewContextDocument document, IReadOnlyList<ReviewContextPlanUnit> units)
    {
        var lines = document.Text.Split('\n');
        if (units.Any(u => !IsGrep(u) || u.StartLine < 1 || u.EndLine > lines.Length || u.EndLine < u.StartLine || u.EndLine - u.StartLine > 2))
            return null;
        return string.Join("\n", units.Select(u => Window(lines, u)));
    }

    private static string Window(string[] lines, ReviewContextPlanUnit unit)
    {
        var numbered = new List<string>();
        for (var line = unit.StartLine; line <= unit.EndLine; line++)
        {
            var value = lines[line - 1];
            if (value.Length > MaxGrepLineChars)
            {
                // Resolve the same whole identifier on replay, even if an unrelated longer name came first.
                var at = ReviewVerifyUnits.Identifier().Matches(value).FirstOrDefault(m => m.Value == unit.Name)?.Index ?? 0;
                var start = Math.Clamp(at - MaxGrepLineChars / 2, 0, value.Length - MaxGrepLineChars);
                value = (start > 0 ? "..." : "") + value.Substring(start, MaxGrepLineChars) + (start + MaxGrepLineChars < value.Length ? "..." : "");
            }
            numbered.Add($"{line}: {value}");
        }
        return string.Join("\n", numbered);
    }

    private static IEnumerable<string> Symbols(ReviewContextDocument document) =>
        document.Parse.Spans.Where(span => span.Kind is "type" or "class" or "struct" or "enum" or "method" or "function" or "member")
            .Select(span => span.Name[(span.Name.LastIndexOf('.') + 1)..])
            .Where(name => name.Length >= 5 && name is not ("ToString" or "Equals" or "GetHashCode" or "Dispose" or "Main"))
            .Distinct(StringComparer.Ordinal).Take(128);

    private static bool IsImportPath(string seed, string import, string path)
    {
        if (Family(seed) != Family(path))
            return false;
        var stem = path[..^Path.GetExtension(path).Length];
        if (Family(seed) == "cpp")
            return path == ResolveRelativePath(seed, import) || HasSuffix(path, import)
                || HasSuffix(stem, Path.GetFileNameWithoutExtension(import)) && DirectoryOf(seed) == DirectoryOf(path);
        if (Family(seed) == "py")
        {
            var module = import.TrimStart('.').Replace('.', '/');
            if (import.StartsWith('.'))
            {
                var parent = DirectoryOf(seed);
                for (var level = 1; level < import.Length && import[level] == '.'; level++)
                    parent = DirectoryOf(parent);
                var expected = parent.Length == 0 ? module : parent + "/" + module;
                return stem == expected || stem == expected.TrimEnd('/') + "/__init__";
            }
            return module.Length > 0 && (HasSuffix(stem, module) || HasSuffix(stem, module + "/__init__"));
        }
        return false;
    }

    private static string? ResolveRelativePath(string seed, string import)
    {
        if (import.StartsWith('/') || import.Contains(':'))
            return null;
        var parts = DirectoryOf(seed).Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();
        foreach (var part in import.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == "..")
            {
                if (parts.Count == 0)
                    return null;
                parts.RemoveAt(parts.Count - 1);
            }
            else if (part != ".")
                parts.Add(part);
        }
        return string.Join('/', parts);
    }

    private static bool HasSuffix(string path, string suffix) =>
        path == suffix || path.EndsWith("/" + suffix, StringComparison.Ordinal);

    private static string DirectoryOf(string path) => path[..Math.Max(0, path.LastIndexOf('/'))];

    private static string Family(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".py" or ".pyi" => "py",
        ".c" or ".cc" or ".cpp" or ".cxx" or ".h" or ".hh" or ".hpp" or ".hxx" or ".ipp" => "cpp",
        ".ts" or ".tsx" or ".js" or ".jsx" => "js",
        var extension => extension.TrimStart('.'),
    };

    private static string PairName(string path) =>
        TestAffix().Replace(Path.GetFileNameWithoutExtension(path), "");

    private static string[] LexicalImports(string source) => ImportLine().Matches(source)
        .Select(match => match.Groups["name"].Value).ToArray();

    [GeneratedRegex(@"^(?:test_|spec_)|(?:[._-](?:test|tests|spec)|Tests|Test|Spec)$", RegexOptions.CultureInvariant)]
    private static partial Regex TestAffix();

    [GeneratedRegex("""^[ \t]*(?:\#[ \t]*include[ \t]*["<]|(?:from|import)[ \t]+|(?:global[ \t]+)?using[ \t]+(?:static[ \t]+)?)(?<name>[\w./+-]+)""",
        RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex ImportLine();
}
