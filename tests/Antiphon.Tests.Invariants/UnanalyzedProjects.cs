using System.Xml.Linq;
using LibGit2Sharp;

namespace Antiphon.Tests.Invariants;

/// <summary>
/// The tracked production projects (every .csproj outside tests/, docs/ and samples/) and what their project files say:
/// SDK, package and framework references, project references and whether they run the repository analyzers. A guard
/// that runs an analyzer in-process for the projects the compiler does not check asks which of them can reach an API at
/// all (<see cref="Reaches"/>, through their project-reference closure) and reads only those projects' sources
/// (<see cref="Sources"/>), not the whole checkout. Only project files are read to decide.
/// </summary>
internal sealed class UnanalyzedProjects
{
    internal const string AnalyzerProject = "src/Antiphon.Analyzers/Antiphon.Analyzers.csproj";

    private static readonly string[] SkippedTrees = ["tests/", "docs/", "samples/"];
    private static readonly string[] GeneratedSuffixes = [".Designer.cs", ".generated.cs", ".g.cs", ".g.i.cs"];

    internal sealed record Project(
        string Path,
        string Directory,
        string Sdk,
        IReadOnlyList<string> Packages,
        IReadOnlyList<string> Frameworks,
        IReadOnlyList<string> References,
        bool RunsAnalyzers);

    private readonly Dictionary<string, Project> _projects;
    private readonly string[] _sources;

    private UnanalyzedProjects(string root, IReadOnlyCollection<string> tracked)
    {
        Root = root;
        _projects = tracked.Where(path => path.EndsWith(".csproj", StringComparison.Ordinal))
            .Select(path => Load(root, path)).ToDictionary(project => project.Path, StringComparer.Ordinal);
        _sources = tracked.Where(path => path.EndsWith(".cs", StringComparison.Ordinal)
            && !GeneratedSuffixes.Any(suffix => path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            && !path.Split('/').Any(part => part is "bin" or "obj" || part.StartsWith("bin-", StringComparison.Ordinal)))
            .Order(StringComparer.Ordinal).ToArray();
    }

    internal string Root { get; }

    /// <summary>Reads the checkout's index and its tracked project files.</summary>
    internal static UnanalyzedProjects Open()
    {
        var root = Repository.Discover(AppContext.BaseDirectory)
            ?? throw new DirectoryNotFoundException("Could not locate the Antiphon Git checkout from the test output.");
        using var repository = new Repository(root);
        var tracked = repository.Index.Select(entry => entry.Path.Replace('\\', '/')).ToArray();
        return new UnanalyzedProjects(repository.Info.WorkingDirectory, tracked);
    }

    /// <summary>The production projects that do not run the repository analyzers.</summary>
    internal IEnumerable<Project> Unanalyzed =>
        _projects.Values.Where(project => !project.RunsAnalyzers && project.Path != AnalyzerProject
            && !SkippedTrees.Any(tree => project.Path.StartsWith(tree, StringComparison.Ordinal)))
            .OrderBy(project => project.Path, StringComparer.Ordinal);

    /// <summary>Whether <paramref name="project"/> or a project it references, directly or not, satisfies <paramref name="marker"/>.</summary>
    internal bool Reaches(Project project, Func<Project, bool> marker) =>
        Reaches(project, marker, new Dictionary<string, bool>(StringComparer.Ordinal));

    private bool Reaches(Project project, Func<Project, bool> marker, Dictionary<string, bool> seen)
    {
        if (seen.TryGetValue(project.Path, out var known)) return known;
        seen[project.Path] = false; // a reference cycle adds nothing
        var result = marker(project) || project.References.Where(reference => reference != AnalyzerProject)
            .Select(reference => _projects.GetValueOrDefault(reference))
            .Any(referenced => referenced is not null && Reaches(referenced, marker, seen));
        return seen[project.Path] = result;
    }

    /// <summary>The tracked sources <paramref name="project"/> builds: under its directory, not under a nested project's.</summary>
    internal IReadOnlyList<string> Sources(Project project)
    {
        var prefix = project.Directory + "/";
        var nested = _projects.Values.Select(other => other.Directory + "/")
            .Where(directory => directory != prefix && directory.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
        return _sources.Where(path => path.StartsWith(prefix, StringComparison.Ordinal)
            && !nested.Any(directory => path.StartsWith(directory, StringComparison.Ordinal))).ToArray();
    }

    private static Project Load(string root, string path)
    {
        var document = XDocument.Load(Path.Combine(root, path));
        var directory = Path.GetDirectoryName(path)!.Replace('\\', '/');
        string Include(XElement item) => item.Attribute("Include")?.Value ?? "";
        var references = document.Descendants("ProjectReference").ToArray();
        string Resolve(XElement item) =>
            Path.GetRelativePath(root, Path.GetFullPath(Path.Combine(root, directory, Include(item).Replace('\\', '/')))).Replace('\\', '/');
        return new Project(
            path,
            directory,
            document.Root?.Attribute("Sdk")?.Value ?? "",
            document.Descendants("PackageReference").Select(Include).ToArray(),
            document.Descendants("FrameworkReference").Select(Include).ToArray(),
            references.Select(Resolve).ToArray(),
            // An Include is written with either separator; a conditional reference does not hold for every build.
            references.Any(item => Resolve(item) == AnalyzerProject && item.Attribute("OutputItemType")?.Value == "Analyzer"
                && !item.AncestorsAndSelf().Any(element => element.Attribute("Condition") is not null)));
    }
}
