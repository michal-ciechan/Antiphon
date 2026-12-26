using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;
using Antiphon.Analyzers;
using Antiphon.Tests.Infrastructure;
using Antiphon.Tests.TestHelpers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Invariants;

/// <summary>
/// PostgreSQL connections go through PostgresConnection (src/Antiphon.Postgres). The compiler checks the call sites (ANT1020,
/// PostgresConnectionPolicyAnalyzer, unit-tested in tests/Antiphon.Tests/Analyzers) in every project that references the
/// analyzers. This guard covers the projects outside tests/ with a source that names a provider API that do not: it runs the
/// same analyzer over those sources against this host's assemblies. Antiphon.Nightly is one: it is in the CLI launcher's
/// input closure, which must not take the analyzer project (and the layering files it embeds from tests/).
/// </summary>
[Category("RepositoryInvariant")]
[Category("Unit")]
public sealed class PostgresConnectionPolicyGuardTests
{
    private const string AnalyzerProject = "src/Antiphon.Analyzers/Antiphon.Analyzers.csproj";
    private const string PolicyFile = "src/Antiphon.Postgres/PostgresConnection.cs";

    // The rule's own source names every provider API; the analyzer project references no Npgsql.
    private const string AnalyzerSources = "src/Antiphon.Analyzers/";

    // Each API ANT1020 reports contains one of these words, so a project that can make a call it reports names one.
    private static readonly string[] ProviderTokens =
    [
        "NpgsqlConnection", "NpgsqlDataSource", "NpgsqlSlimDataSourceBuilder",
        "UseNpgsql", "AddNpgsql", "AddNpgSql", "SetConnectionString",
    ];

    [Test]
    public void provider_entry_points_use_the_shared_postgres_policy()
    {
        var root = DockerStackDocuments.RepoRoot;
        var files = SourceFiles(root).ToArray();
        _ = CheckoutText.ReadAll(files.Select(file => file.Path));
        var faults = new List<string>();
        foreach (var project in files.GroupBy(file => file.Project))
        {
            var named = project.Select(file => Relative(root, file.Path))
                .Where(path => path != PolicyFile && !path.StartsWith(AnalyzerSources, StringComparison.Ordinal) && MentionsProvider(CheckoutText.Read(Path.Combine(root, path)))).ToArray();
            if (named.Length == 0)
                continue;
            var builds = Directory.GetFiles(project.Key, "*.csproj");
            if (builds.Length != 1)
            {
                faults.Add(Relative(root, project.Key) + "/: no single project builds " + string.Join(", ", named));
                continue;
            }
            if (RunsTheAnalyzers(root, builds[0]))
                continue;
            // Project-wide imports reach every file, as in the compiler.
            var imports = project.Select(file => Relative(root, file.Path)).Where(path => !named.Contains(path)
                && CheckoutText.Read(Path.Combine(root, path)).Contains("global using", StringComparison.Ordinal));
            faults.AddRange(Analyze(root, named.Concat(imports)));
        }

        faults.ShouldBeEmpty("Create PostgreSQL connections through PostgresConnection.\n" + string.Join('\n', faults));
    }

    private static readonly Lazy<MetadataReference[]> HostAssemblies = new(() =>
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
        .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path)).ToArray());

    /// <summary>ANT1020's diagnostics for sources compiled against this host's assemblies, which include Npgsql and EF Core.</summary>
    private static IEnumerable<string> Analyze(string root, IEnumerable<string> paths)
    {
        var trees = paths.Select(path => CSharpSyntaxTree.ParseText(CheckoutText.Read(Path.Combine(root, path)),
            new CSharpParseOptions(LanguageVersion.Preview), path)).ToArray();
        var compilation = CSharpCompilation.Create("PostgresConnectionPolicy", trees, HostAssemblies.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        compilation.GetTypeByMetadataName("Npgsql.NpgsqlConnection").ShouldNotBeNull("the guard binds against Npgsql");
        return compilation.WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(new PostgresConnectionPolicyAnalyzer()))
            .GetAnalyzerDiagnosticsAsync().GetAwaiter().GetResult()
            .Select(diagnostic => diagnostic.Id + " " + diagnostic.GetMessage(CultureInfo.InvariantCulture));
    }

    private static bool MentionsProvider(string source) =>
        ProviderTokens.Any(token => source.Contains(token, StringComparison.Ordinal));

    // An Include is written with either separator; off Windows a backslash would be part of a file name.
    private static bool RunsTheAnalyzers(string root, string project) =>
        XDocument.Load(project).Descendants("ProjectReference").Any(item =>
            Relative(root, Path.GetFullPath(Path.Combine(Path.GetDirectoryName(project)!,
                (item.Attribute("Include")?.Value ?? "").Replace('\\', '/')))) == AnalyzerProject
            && item.Attribute("OutputItemType")?.Value == "Analyzer"
            && !item.AncestorsAndSelf().Any(element => element.Attribute("Condition") is not null));

    private static string Relative(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');

    private static IEnumerable<(string Project, string Path)> SourceFiles(string directory, string? parentProject = null)
    {
        var files = Directory.GetFiles(directory);
        var project = parentProject is null || files.Any(file => Path.GetExtension(file) == ".csproj") ? directory : parentProject;
        foreach (var file in files.Where(file => Path.GetExtension(file) == ".cs"))
            yield return (project, file);
        foreach (var child in Directory.EnumerateDirectories(directory))
        {
            var name = Path.GetFileName(child);
            if ((parentProject is null && name is ("tests" or "docs"))
                || name is "bin" or "obj" or "node_modules" || name.StartsWith('.') || name.StartsWith("bin-", StringComparison.Ordinal))
                continue;
            if (File.GetAttributes(child).HasFlag(FileAttributes.ReparsePoint))
                continue;
            foreach (var file in SourceFiles(child, project))
                yield return file;
        }
    }
}
