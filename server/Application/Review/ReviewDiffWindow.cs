using System.Globalization;
using System.Text;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// What part of a diff a model was shown (GitHub #77): the files in full, the files cut short, and the files
/// left out. <see cref="Describe"/> is what a node records, so a low-confidence answer can be traced to
/// missing context.
/// </summary>
public sealed record DiffWindow(string Text, int Files, IReadOnlyList<string> Partial, IReadOnlyList<string> Cut)
{
    public bool Complete => Partial.Count == 0 && Cut.Count == 0;

    public string Describe()
    {
        if (Complete)
            return Files == 0 ? "no diff" : $"the whole diff ({Files} files)";
        var full = Files - Partial.Count - Cut.Count;
        var text = new StringBuilder().Append(full).Append(" of ").Append(Files).Append(" files in full");
        if (Partial.Count > 0)
            text.Append(", ").Append(Partial.Count).Append(" cut short");
        if (Cut.Count > 0)
            text.Append(", ").Append(Cut.Count).Append(" left out (").Append(string.Join(", ", Cut.Take(8))).Append(Cut.Count > 8 ? ", ..." : "").Append(')');
        return text.ToString();
    }
}

/// <summary>
/// A diff cut to a character budget by file priority rather than from the top (GitHub #77): git orders a diff
/// by path, so the first N characters of a large PR can hold only tests. Production code comes first, then
/// tests and docs, then generated files and lockfiles. Every file first gets an equal share, so one large
/// file cannot fill the window; what is left then goes to the files cut short, in the same order.
/// </summary>
public static class ReviewDiffWindow
{
    /// <summary>The smallest first share a file gets, whatever the file count.</summary>
    public const int MinShare = 1_500;

    private static readonly HashSet<string> Lockfiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "package-lock.json", "yarn.lock", "pnpm-lock.yaml", "packages.lock.json", "Cargo.lock", "go.sum", "poetry.lock",
        "composer.lock", "Gemfile.lock", "Pipfile.lock", "npm-shrinkwrap.json",
    };

    private static readonly string[] GeneratedSuffixes =
    [
        ".Designer.cs", ".g.cs", ".g.i.cs", ".generated.cs", "ModelSnapshot.cs", ".min.js", ".min.css", ".map", ".snap", ".lock",
    ];

    private static readonly HashSet<string> GeneratedFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "dist", "node_modules", "obj", "bin", "generated", "__generated__", "vendor",
    };

    private static readonly HashSet<string> TestFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "test", "tests", "__tests__", "spec", "specs", "testing", "testdata", "fixtures",
    };

    /// <summary>0 production code, 1 tests and docs, 2 generated files and lockfiles.</summary>
    public static int Rank(string path)
    {
        var segments = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
            return 0;
        var name = segments.Length > 0 ? segments[^1] : path;
        if (Lockfiles.Contains(name) || GeneratedSuffixes.Any(s => name.EndsWith(s, StringComparison.OrdinalIgnoreCase))
            || segments[..^1].Any(GeneratedFolders.Contains))
            return 2;
        if (segments[..^1].Any(s => TestFolders.Contains(s) || s.EndsWith(".Tests", StringComparison.OrdinalIgnoreCase)
                || s.EndsWith(".Test", StringComparison.OrdinalIgnoreCase))
            || IsTestFile(name)
            || name.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
            || segments.Length > 1 && string.Equals(segments[0], "docs", StringComparison.OrdinalIgnoreCase))
            return 1;
        return 0;
    }

    private static bool IsTestFile(string name)
    {
        var stem = Path.GetFileNameWithoutExtension(name);
        return stem.EndsWith("Tests", StringComparison.Ordinal) || stem.EndsWith("Test", StringComparison.Ordinal)
            || name.Contains(".test.", StringComparison.OrdinalIgnoreCase) || name.Contains(".spec.", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("test_", StringComparison.OrdinalIgnoreCase) || stem.EndsWith("_test", StringComparison.OrdinalIgnoreCase);
    }

    public static DiffWindow Build(string? diff, int budget)
    {
        budget = Math.Max(1, budget);
        if (string.IsNullOrEmpty(diff))
            return new DiffWindow("", 0, [], []);
        var sections = ReviewDiffAnchors.Sections(diff);
        if (sections.Count == 0)
            return diff.Length <= budget ? new DiffWindow(diff, 1, [], []) : new DiffWindow(diff[..budget], 1, ["(diff)"], []);

        var ordered = sections.Select((s, index) => (Path: s.Key, Text: s.Value, Rank: Rank(s.Key), Index: index))
            .OrderBy(s => s.Rank).ThenBy(s => s.Index).ToList();
        var share = Math.Max(MinShare, budget / ordered.Count);
        var given = new int[ordered.Count];
        var left = budget;
        for (var i = 0; i < ordered.Count && left > 0; i++)
        {
            given[i] = Math.Min(Math.Min(ordered[i].Text.Length, share), left);
            left -= given[i];
        }

        for (var i = 0; i < ordered.Count && left > 0; i++)
        {
            var more = Math.Min(ordered[i].Text.Length - given[i], left);
            given[i] += more;
            left -= more;
        }

        var text = new StringBuilder();
        var partial = new List<string>();
        var cut = new List<string>();
        for (var i = 0; i < ordered.Count; i++)
        {
            var (path, section, _, _) = ordered[i];
            if (given[i] == 0)
            {
                cut.Add(path);
                continue;
            }

            if (given[i] < section.Length)
            {
                partial.Add(path);
                text.Append(section, 0, given[i]);
                if (text.Length > 0 && text[^1] != '\n')
                    text.Append('\n');
                text.Append("... (").Append((section.Length - given[i]).ToString(CultureInfo.InvariantCulture))
                    .Append(" more characters of ").Append(path).Append(" not shown)\n");
                continue;
            }

            text.Append(section);
        }

        return new DiffWindow(text.ToString(), ordered.Count, partial, cut);
    }
}
