using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Antiphon.Checkpoints;

/// <summary>
/// The types declared in tests/**/*.cs by simple name, with their file and that file's namespaces. Build output, fixture
/// text and dot directories are left out. The plan guard (PlanCheckpointClassAudit) and the row redirects
/// (<see cref="RowRedirects"/>) read this one index.
/// </summary>
public sealed class TestClassIndex
{
    private static readonly Regex Declaration = new(
        @"^[ \t]*(?:(?:public|internal|private|protected|sealed|static|abstract|partial|file|readonly|unsafe|new|ref)\s+)*"
        + @"(?:class|struct|record(?:\s+(?:class|struct))?)\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)",
        RegexOptions.Multiline | RegexOptions.CultureInvariant);

    private static readonly Regex NamespaceDeclaration = new(
        @"^[ \t]*namespace\s+(?<name>[A-Za-z_][A-Za-z0-9_.]*)", RegexOptions.Multiline | RegexOptions.CultureInvariant);

    private readonly Dictionary<string, List<Site>> _sites = new(StringComparer.Ordinal);

    /// <summary>One declaring file (repository-relative, forward slashes) and the namespaces it declares ("" for none).</summary>
    public sealed record Site(string File, IReadOnlyList<string> Namespaces)
    {
        /// <summary>True when the filter's namespace segment (* or a glob) matches one of the file's namespaces.</summary>
        public bool In(string namespaceSegment) =>
            namespaceSegment == "*" || Glob(namespaceSegment) is var space && Namespaces.Any(space.IsMatch);
    }

    /// <summary>Every test source file, repository-relative with forward slashes. Names only; nothing is read.</summary>
    public static IReadOnlyList<string> Files(string root)
    {
        var files = new List<string>();
        var tests = Path.Combine(root, "tests");
        if (!Directory.Exists(tests))
            return files;
        var pending = new Stack<string>([tests]);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            foreach (var child in Directory.EnumerateDirectories(directory))
            {
                var leaf = Path.GetFileName(child);
                if (leaf.StartsWith('.') || leaf is "bin" or "obj" or "node_modules" or "TestOutput"
                    || leaf.StartsWith("bin-", StringComparison.Ordinal) || leaf.StartsWith("obj-", StringComparison.Ordinal)
                    || new FileInfo(child).LinkTarget is not null)
                    continue;
                pending.Push(child);
            }
            files.AddRange(Directory.EnumerateFiles(directory, "*.cs").Select(file => Path.GetRelativePath(root, file).Replace('\\', '/')));
        }
        return files;
    }

    public static TestClassIndex Read(string root) => Read(root, Files(root));

    public static TestClassIndex Read(string root, IReadOnlyList<string> files)
    {
        var index = new TestClassIndex();
        foreach (var (names, site) in files.AsParallel().AsOrdered().Select(file => Declared(root, file)).ToArray())
        foreach (var name in names)
        {
            if (!index._sites.TryGetValue(name, out var sites))
                index._sites.Add(name, sites = []);
            if (!sites.Contains(site))
                sites.Add(site);
        }
        return index;
    }

    /// <summary>The names one file declares.</summary>
    public static (IReadOnlyList<string> Names, Site Site) Declared(string root, string file)
    {
        var text = File.ReadAllText(Path.Combine(root, file));
        return (Declaration.Matches(text).Select(match => match.Groups["name"].Value).ToArray(),
            new Site(file, NamespaceDeclaration.Matches(text).Select(match => match.Groups["name"].Value).DefaultIfEmpty("").ToArray()));
    }

    /// <summary>Every declaring file, once per declared name.</summary>
    public IEnumerable<Site> All => _sites.Values.SelectMany(sites => sites);

    /// <summary>The files that declare exactly this name.</summary>
    public IReadOnlyList<Site> Sites(string name) => _sites.TryGetValue(name, out var sites) ? sites : [];

    /// <summary>The declared names a class operand selects (an exact name, a trailing *, or a glob).</summary>
    public IEnumerable<string> Names(string operand)
    {
        if (operand.IndexOfAny(['*', '?']) < 0)
            return _sites.ContainsKey(operand) ? [operand] : [];
        if (operand.IndexOfAny(['*', '?']) == operand.Length - 1 && operand[^1] == '*')
            return _sites.Keys.Where(name => name.StartsWith(operand[..^1], StringComparison.Ordinal));
        var glob = Glob(operand);
        return _sites.Keys.Where(name => glob.IsMatch(name));
    }

    /// <summary>True when the operand selects a declared name in a namespace the segment matches.</summary>
    public bool Selects(string operand, string namespaceSegment) =>
        Names(operand).Any(name => namespaceSegment == "*" || Sites(name).Any(site => site.In(namespaceSegment)));

    private static Regex Glob(string pattern) =>
        new("^" + Regex.Escape(pattern).Replace(@"\*", ".*").Replace(@"\?", ".") + "$", RegexOptions.CultureInvariant);
}

/// <summary>tests/checkpoint-retired-selections.json (CARD-2071): plan path, CP id and the class operands known to be gone.</summary>
public static class RetiredSelections
{
    public const string LedgerPath = "tests/checkpoint-retired-selections.json";

    public static Dictionary<string, Dictionary<string, HashSet<string>>> Read(string root)
    {
        var result = new Dictionary<string, Dictionary<string, HashSet<string>>>(StringComparer.Ordinal);
        var path = Path.Combine(root, LedgerPath);
        if (!File.Exists(path))
            return result;
        using var document = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
        var top = document.RootElement;
        if (top.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException(LedgerPath + ": the root must be an object");
        foreach (var property in top.EnumerateObject())
        {
            if (property.Name is not ("schema" or "card" or "note" or "plans"))
                throw new InvalidDataException(LedgerPath + ": unknown property " + property.Name);
        }
        if (!top.TryGetProperty("schema", out var schema) || schema.ValueKind != JsonValueKind.Number || schema.GetInt32() != 1)
            throw new InvalidDataException(LedgerPath + ": schema must be 1");
        if (!top.TryGetProperty("plans", out var plans) || plans.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException(LedgerPath + ": plans must be an object");
        foreach (var plan in plans.EnumerateObject())
        {
            if (plan.Value.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException(LedgerPath + ": " + plan.Name + " must map CP ids to operand arrays");
            var rows = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            foreach (var row in plan.Value.EnumerateObject())
            {
                if (row.Value.ValueKind != JsonValueKind.Array || row.Value.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String))
                    throw new InvalidDataException(LedgerPath + ": " + plan.Name + " " + row.Name + " must be an array of operands");
                rows[row.Name] = row.Value.EnumerateArray().Select(item => item.GetString()!).ToHashSet(StringComparer.Ordinal);
            }
            result[plan.Name] = rows;
        }
        return result;
    }
}
