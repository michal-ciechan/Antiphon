using System.Collections.Immutable;
using System.Globalization;
using Antiphon.Analyzers;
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
/// analyzers. This guard runs the same analyzer, against this host's assemblies, over the projects outside tests/ that do
/// not and whose project files reach a PostgreSQL provider package, directly or through a project reference
/// (<see cref="UnanalyzedProjects"/>); only their sources are read. Antiphon.Nightly is one: it is in the CLI launcher's
/// input closure, which must not take the analyzer project (and the layering files it embeds from tests/).
/// </summary>
[Category("RepositoryInvariant")]
[Category("Unit")]
public sealed class PostgresConnectionPolicyGuardTests
{
    private const string PolicyFile = "src/Antiphon.Postgres/PostgresConnection.cs";
    private const string NightlyProject = "scripts/lib/Antiphon.Nightly/Antiphon.Nightly.csproj";

    // Each API ANT1020 reports contains one of these words, so a source that can make a call it reports names one.
    private static readonly string[] ProviderTokens =
    [
        "NpgsqlConnection", "NpgsqlDataSource", "NpgsqlSlimDataSourceBuilder",
        "UseNpgsql", "AddNpgsql", "AddNpgSql", "SetConnectionString",
    ];

    [Test]
    public void provider_entry_points_use_the_shared_postgres_policy()
    {
        var projects = UnanalyzedProjects.Open();
        var covered = projects.Unanalyzed.Where(project => projects.Reaches(project, ReachesProvider)).ToArray();
        covered.Select(project => project.Path).ShouldContain(NightlyProject, "Antiphon.Nightly runs no analyzers; the guard covers it");

        var faults = new List<string>();
        foreach (var project in covered)
        {
            var paths = projects.Sources(project).Where(path => path != PolicyFile).ToArray();
            var text = paths.Zip(CheckoutText.ReadAll(paths.Select(path => Path.Combine(projects.Root, path))))
                .ToDictionary(file => file.First, file => file.Second, StringComparer.Ordinal);
            var named = paths.Where(path => MentionsProvider(text[path])).ToArray();
            if (named.Length == 0)
                continue;
            // Project-wide imports reach every file, as in the compiler.
            var imports = paths.Where(path => !named.Contains(path) && text[path].Contains("global using", StringComparison.Ordinal));
            faults.AddRange(Analyze(named.Concat(imports), text));
        }

        faults.ShouldBeEmpty("Create PostgreSQL connections through PostgresConnection.\n" + string.Join('\n', faults));
    }

    /// <summary>A project whose own file references a PostgreSQL provider package (Npgsql, its EF Core provider, or a package named for PostgreSQL).</summary>
    internal static bool ReachesProvider(UnanalyzedProjects.Project project) =>
        project.Packages.Any(package => package.Contains("Npgsql", StringComparison.OrdinalIgnoreCase)
            || package.Contains("Postgre", StringComparison.OrdinalIgnoreCase));

    private static readonly Lazy<MetadataReference[]> HostAssemblies = new(() =>
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
        .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path)).ToArray());

    /// <summary>ANT1020's diagnostics for sources compiled against this host's assemblies, which include Npgsql and EF Core.</summary>
    private static IEnumerable<string> Analyze(IEnumerable<string> paths, IReadOnlyDictionary<string, string> text)
    {
        var trees = paths.Select(path => CSharpSyntaxTree.ParseText(text[path], new CSharpParseOptions(LanguageVersion.Preview), path)).ToArray();
        var compilation = CSharpCompilation.Create("PostgresConnectionPolicy", trees, HostAssemblies.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        compilation.GetTypeByMetadataName("Npgsql.NpgsqlConnection").ShouldNotBeNull("the guard binds against Npgsql");
        return compilation.WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(new PostgresConnectionPolicyAnalyzer()))
            .GetAnalyzerDiagnosticsAsync().GetAwaiter().GetResult()
            .Select(diagnostic => diagnostic.Id + " " + diagnostic.GetMessage(CultureInfo.InvariantCulture));
    }

    private static bool MentionsProvider(string source) =>
        ProviderTokens.Any(token => source.Contains(token, StringComparison.Ordinal));
}
