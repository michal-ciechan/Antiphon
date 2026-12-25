using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Antiphon.Checkpoints;

/// <summary>
/// Which project under tests/ compiles a test source file. The folder alone does not answer that: projects link files from
/// each other and leave files out, so this reads the Compile items of every tests/*/*.csproj in order. It does not run
/// MSBuild; an item with a condition or an unknown property, or a project file that does not parse, makes the files it
/// names unanswerable.
/// </summary>
internal sealed class TestProjectOwners
{
    public const string CatalogPath = "tests/test-selection-policy.json";

    private sealed record Item(bool Include, bool Unknown, Regex Pattern, Regex? Exclude);
    private sealed record Project(string Directory, bool DefaultItems, IReadOnlyList<Item> Items);

    private readonly List<Project> _projects = [];
    private readonly Lazy<HashSet<string>> _ordinary;

    private TestProjectOwners(string root) => _ordinary = new(() => ReadCatalog(Path.Combine(root, CatalogPath)));

    public static TestProjectOwners Read(string root)
    {
        var owners = new TestProjectOwners(root);
        var tests = Path.Combine(root, "tests");
        if (!Directory.Exists(tests))
            return owners;
        foreach (var directory in Directory.EnumerateDirectories(tests).Order(StringComparer.Ordinal))
        {
            var files = Directory.GetFiles(directory, "*.csproj");
            if (files.Length == 1)
                owners._projects.Add(Parse("tests/" + Path.GetFileName(directory), files[0]));
        }
        return owners;
    }

    /// <summary>True when the row's project is one project folder under tests/.</summary>
    public bool Has(string project) => _projects.Any(item => item.Directory == project);

    public bool Compiles(string project, string file) => _projects.FirstOrDefault(item => item.Directory == project) is { } found
        && Compiles(found, file) == true;

    /// <summary>The projects that compile the file; null when a conditional item makes the answer unknown.</summary>
    public IReadOnlyList<string>? Of(string file)
    {
        var result = new List<string>();
        foreach (var project in _projects)
        {
            if (Compiles(project, file) is not { } compiled)
                return null;
            if (compiled)
                result.Add(project.Directory);
        }
        return result;
    }

    /// <summary>The test project a namespace is named for: the shortest project name that is the namespace or its parent. The
    /// namespace itself when there is none.</summary>
    public string Home(string space) => _projects.Select(project => project.Directory[(project.Directory.LastIndexOf('/') + 1)..])
        .Where(name => IsUnder(space, name)).MinBy(name => name.Length) ?? space;

    public static bool IsUnder(string space, string name) =>
        space == name || space.StartsWith(name + ".", StringComparison.Ordinal);

    /// <summary>True when the selection catalog lists the project in a suite that runs without a person.</summary>
    public bool IsOrdinarySuite(string project) => _ordinary.Value.Contains(project);

    private static bool? Compiles(Project project, string file)
    {
        var inside = project.DefaultItems && file.StartsWith(project.Directory + "/", StringComparison.Ordinal);
        foreach (var item in project.Items)
        {
            if (!item.Pattern.IsMatch(file) || item.Exclude?.IsMatch(file) == true)
                continue;
            if (item.Unknown)
                return null;
            inside = item.Include;
        }
        return inside;
    }

    private static Project Parse(string directory, string file)
    {
        XDocument document;
        try { document = SecureXml.Parse(ReceiptFile.ReadText(file)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException)
        { return new Project(directory, false, [new Item(true, true, new Regex(""), null)]); }
        var defaults = !document.Descendants().Any(element => element.Name.LocalName is "EnableDefaultCompileItems" or "EnableDefaultItems"
            && element.Value.Trim().Equals("false", StringComparison.OrdinalIgnoreCase));
        var items = new List<Item>();
        foreach (var element in document.Descendants().Where(element => element.Name.LocalName == "Compile"))
        {
            var include = (string?)element.Attribute("Include");
            var paths = include ?? (string?)element.Attribute("Remove");
            if (paths is null)
                continue;
            var conditional = element.AncestorsAndSelf().Any(node => node.Attribute("Condition") is not null);
            var exclude = (string?)element.Attribute("Exclude") is { } text ? Pattern(directory, text, out _) : null;
            foreach (var path in paths.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                items.Add(new Item(include is not null, conditional | !Known(directory, path, out var pattern), pattern, exclude));
        }
        return new Project(directory, defaults, items);
    }

    private static bool Known(string directory, string path, out Regex pattern)
    {
        pattern = Pattern(directory, path, out var known);
        return known;
    }

    // An MSBuild path list as one anchored regex over repository-relative paths. A path that still holds a property matches
    // by file name only and is not known.
    private static Regex Pattern(string directory, string paths, out bool known)
    {
        known = true;
        var alternatives = new List<string>();
        foreach (var raw in paths.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var path = raw.Replace("$(MSBuildThisFileDirectory)", "", StringComparison.OrdinalIgnoreCase)
                .Replace("$(MSBuildProjectDirectory)/", "", StringComparison.OrdinalIgnoreCase).Replace('\\', '/');
            if (path.Contains("$(", StringComparison.Ordinal) || path.Contains("@(", StringComparison.Ordinal))
            {
                known = false;
                alternatives.Add("(?:.*/)?" + Glob(path[(path.LastIndexOf('/') + 1)..]));
                continue;
            }
            var segments = new List<string>();
            foreach (var segment in (directory + "/" + path).Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                if (segment == "." || segment == ".." && segments.Count == 0)
                    continue;
                if (segment == "..")
                    segments.RemoveAt(segments.Count - 1);
                else
                    segments.Add(segment);
            }
            alternatives.Add(Glob(string.Join('/', segments)));
        }
        return new Regex("^(?:" + string.Join('|', alternatives) + ")$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private static string Glob(string path)
    {
        var text = new StringBuilder();
        for (var i = 0; i < path.Length; i++)
        {
            if (string.CompareOrdinal(path, i, "**/", 0, 3) == 0) { text.Append("(?:.*/)?"); i += 2; }
            else if (string.CompareOrdinal(path, i, "**", 0, 2) == 0) { text.Append(".*"); i++; }
            else if (path[i] == '*') text.Append("[^/]*");
            else if (path[i] == '?') text.Append("[^/]");
            else text.Append(Regex.Escape(path[i].ToString()));
        }
        return text.ToString();
    }

    private static HashSet<string> ReadCatalog(string path)
    {
        var ordinary = new HashSet<string>(StringComparer.Ordinal);
        if (!File.Exists(path))
            return ordinary;
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        if (!document.RootElement.TryGetProperty("sets", out var sets) || sets.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException(CatalogPath + ": sets must be an array");
        foreach (var set in sets.EnumerateArray())
        {
            if (set.TryGetProperty("eligibility", out var eligibility) && eligibility.GetString() == "manual"
                || !set.TryGetProperty("remainderProjects", out var projects) || projects.ValueKind != JsonValueKind.Array)
                continue;
            foreach (var project in projects.EnumerateArray())
                if (project.GetString() is { } file && file.LastIndexOf('/') is > 0 and var slash)
                    ordinary.Add(file[..slash]);
        }
        return ordinary;
    }
}
