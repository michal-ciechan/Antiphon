using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;
using Antiphon.Analyzers;
using Antiphon.Tests.TestHelpers;
using LibGit2Sharp;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Invariants;

/// <summary>
/// CARD-0277: a hosted pump does not end on a cancellation its owning token did not request. The compiler checks the pumps
/// (ANT1021/ANT1022, HostedPumpCancellationAnalyzer, unit-tested with this class's former vectors in
/// tests/Antiphon.Tests/Analyzers) in every project that references the analyzers. This guard covers the production
/// projects (server/, src/, Antiphon.AppHost/) with a hosted base or IChannelAdapter that do not: it runs the same analyzer
/// over their sources. Those are the published Antiphon.Messaging* packages and the service image built from their
/// directories alone, which cannot carry a project reference to the repository analyzers.
/// </summary>
[Category("RepositoryInvariant")]
[Category("Unit")]
public sealed class HostedPumpCancellationGuardTests
{
    private const string AnalyzerProject = "src/Antiphon.Analyzers/Antiphon.Analyzers.csproj";
    private const string AnalyzerSources = "src/Antiphon.Analyzers/";

    // The base names the analyzer treats as a pump owner; a project that declares one names it.
    private static readonly string[] OwnerTokens = ["BackgroundService", "IHostedService", "IHostedLifecycleService", "IChannelAdapter"];
    private static readonly string[] GeneratedSuffixes = [".Designer.cs", ".generated.cs", ".g.cs", ".g.i.cs"];

    [Test]
    public void Repository_has_no_unexplained_pump_exit()
    {
        var root = Repository.Discover(AppContext.BaseDirectory)
            ?? throw new DirectoryNotFoundException("Could not locate the Antiphon Git checkout from the test output.");
        using var repository = new Repository(root);
        var workingDirectory = repository.Info.WorkingDirectory;
        var tracked = repository.Index.Select(entry => entry.Path.Replace('\\', '/')).ToHashSet(StringComparer.Ordinal);
        var paths = tracked.Where(IsProductionSource).Order(StringComparer.Ordinal).ToArray();
        var sources = CheckoutText.ReadAll(paths.Select(path => Path.Combine(workingDirectory, path)));
        var projects = tracked.Where(file => file.EndsWith(".csproj", StringComparison.Ordinal))
            .ToLookup(file => Path.GetDirectoryName(file)!.Replace('\\', '/'), StringComparer.Ordinal);

        var text = paths.Zip(sources).ToDictionary(file => file.First, file => file.Second, StringComparer.Ordinal);

        var faults = new List<string>();
        foreach (var project in paths.GroupBy(path => OwningProject(path, projects)).Where(group => group.Any(path => NamesOwner(text[path]))))
        {
            if (project.Key is null)
                faults.Add("no single project builds " + string.Join(", ", project.Where(path => NamesOwner(text[path]))));
            else if (!RunsTheAnalyzers(workingDirectory, project.Key))
                // A partial declaration elsewhere in the project can hold the pump, as in the compiler.
                faults.AddRange(Analyze(project.Where(path => NamesOwner(text[path]) || text[path].Contains("partial", StringComparison.Ordinal)), text));
        }

        faults.ShouldBeEmpty("Leave a hosted pump only when its owning token is cancelled.\n" + string.Join('\n', faults));
    }

    private static bool NamesOwner(string source) => OwnerTokens.Any(token => source.Contains(token, StringComparison.Ordinal));

    /// <summary>The analyzer's diagnostics for one project's sources, compiled without references: the rule is syntactic.</summary>
    private static IEnumerable<string> Analyze(IEnumerable<string> paths, IReadOnlyDictionary<string, string> text)
    {
        var trees = paths.Select(path => CSharpSyntaxTree.ParseText(text[path], new CSharpParseOptions(LanguageVersion.Preview), path)).ToArray();
        var compilation = CSharpCompilation.Create("HostedPumpCheck", trees, [], new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        return compilation.WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(new HostedPumpCancellationAnalyzer()))
            .GetAnalyzerDiagnosticsAsync().GetAwaiter().GetResult()
            .Select(diagnostic => diagnostic.Id + " " + diagnostic.GetMessage(CultureInfo.InvariantCulture));
    }

    private static bool IsProductionSource(string path) =>
        (path.StartsWith("server/", StringComparison.Ordinal) || path.StartsWith("src/", StringComparison.Ordinal)
            || path.StartsWith("Antiphon.AppHost/", StringComparison.Ordinal))
        && !path.StartsWith(AnalyzerSources, StringComparison.Ordinal)
        && path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
        && !GeneratedSuffixes.Any(suffix => path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
        && !path.Split('/').Any(part => part is "Migrations" or "bin" or "obj"
            || part.StartsWith("bin-", StringComparison.Ordinal));

    /// <summary>The tracked project file in the source's nearest directory that has one.</summary>
    private static string? OwningProject(string path, ILookup<string, string> projects)
    {
        for (var directory = Path.GetDirectoryName(path)?.Replace('\\', '/'); !string.IsNullOrEmpty(directory);
             directory = Path.GetDirectoryName(directory)?.Replace('\\', '/'))
        {
            var here = projects[directory].ToArray();
            if (here.Length > 0)
                return here.Length == 1 ? here[0] : null;
        }
        return null;
    }

    private static bool RunsTheAnalyzers(string root, string project)
    {
        // An Include is written with either separator; off Windows a backslash would be part of a file name.
        var path = Path.Combine(root, project);
        return XDocument.Load(path).Descendants("ProjectReference").Any(item =>
            Path.GetRelativePath(root, Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!,
                (item.Attribute("Include")?.Value ?? "").Replace('\\', '/'))))
                .Replace('\\', '/') == AnalyzerProject
            && item.Attribute("OutputItemType")?.Value == "Analyzer"
            && !item.AncestorsAndSelf().Any(element => element.Attribute("Condition") is not null));
    }
}
