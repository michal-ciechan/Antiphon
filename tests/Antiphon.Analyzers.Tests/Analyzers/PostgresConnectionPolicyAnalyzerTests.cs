using System.Collections.Immutable;
using Antiphon.Analyzers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Analyzers;

/// <summary>
/// ANT1020 (<see cref="PostgresConnectionPolicyAnalyzer"/>) on small compilations against the real Npgsql and EF Core
/// assemblies. The vectors are the ones PostgresConnectionPolicyGuardTests ran on its own compile.
/// </summary>
[Category("Unit")]
public sealed class PostgresConnectionPolicyAnalyzerTests
{
    // Every assembly of this test host: Npgsql, EF Core, its Npgsql provider, Hangfire.PostgreSql and the health checks.
    private static readonly Lazy<MetadataReference[]> References = new(() =>
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
        .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path)).ToArray());

    /// <summary>"path:line api" for each diagnostic, from the message.</summary>
    private static async Task<string[]> Reported(params (string Path, string Source)[] files) =>
        await Reported(References.Value, files);

    private static async Task<string[]> Reported(MetadataReference[] references, params (string Path, string Source)[] files)
    {
        var trees = files.Select(file => CSharpSyntaxTree.ParseText(file.Source, new CSharpParseOptions(LanguageVersion.Preview),
            @"C:\repo\" + file.Path.Replace('/', '\\'))).ToArray();
        var compilation = CSharpCompilation.Create("Antiphon.Server", trees, references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .ShouldBeEmpty("the fixture compiles");
        var diagnostics = await compilation.WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(new PostgresConnectionPolicyAnalyzer()))
            .GetAnalyzerDiagnosticsAsync();
        diagnostics.ShouldAllBe(diagnostic => diagnostic.Id == PostgresConnectionPolicyAnalyzer.Id && diagnostic.Severity == DiagnosticSeverity.Error);
        return diagnostics.OrderBy(diagnostic => diagnostic.Location.SourceTree?.FilePath).ThenBy(diagnostic => diagnostic.Location.SourceSpan.Start)
            .Select(diagnostic => diagnostic.GetMessage().Split(';')[0].Replace(" uses ", ":" + (diagnostic.Location.GetLineSpan().StartLinePosition.Line + 1) + " "))
            .ToArray();
    }

    private static string Bypass(string statement) => $$"""
        using Microsoft.EntityFrameworkCore;
        using Npgsql;
        class Bypass
        {
            void Open(DbContext context, string raw)
            {
                {{statement}}
            }
        }
        """;

    [Test]
    [Arguments("var connection = new NpgsqlConnection(raw);", "NpgsqlConnection")]
    [Arguments("NpgsqlConnection connection = new(raw);", "NpgsqlConnection")]
    [Arguments("var builder = new NpgsqlConnectionStringBuilder(raw);", "NpgsqlConnectionStringBuilder")]
    [Arguments("var builder = new NpgsqlDataSourceBuilder(raw);", "NpgsqlDataSourceBuilder")]
    [Arguments("var builder = new NpgsqlSlimDataSourceBuilder(raw);", "NpgsqlSlimDataSourceBuilder")]
    [Arguments("var source = NpgsqlDataSource.Create(raw);", "NpgsqlDataSource")]
    [Arguments("context.Database.SetConnectionString(raw);", "SetConnectionString")]
    [Arguments("new DbContextOptionsBuilder().UseNpgsql(raw);", "UseNpgsql")]
    public async Task Raw_construction_replacement_and_registration_are_reported(string statement, string api)
    {
        (await Reported(("server/Bypass.cs", Bypass(statement)))).ShouldBe(["server/Bypass.cs:7 " + api]);
    }

    [Test]
    public async Task A_global_import_or_alias_is_seen_through()
    {
        (await Reported(
            ("server/GlobalUsings.cs", "global using Npgsql; global using RawConnection = Npgsql.NpgsqlConnection;"),
            ("server/Bypass.cs", """
                class Bypass
                {
                    object Open(string raw) => new NpgsqlConnection(raw);
                    object OpenAlias(string raw) => new RawConnection(raw);
                }
                """)))
            .ShouldBe(["server/Bypass.cs:3 NpgsqlConnection", "server/Bypass.cs:4 NpgsqlConnection"]);
    }

    [Test]
    public async Task An_allowed_site_is_tied_to_its_argument()
    {
        const string sites = """
            using Npgsql;
            class Sites
            {
                void Read(string connectionString, string other)
                {
                    var allowed = new NpgsqlConnectionStringBuilder(connectionString);
                    var reported = new NpgsqlConnectionStringBuilder(other);
                }
            }
            """;
        (await Reported(("server/Composition/AntiphonComposition.cs", sites))).ShouldBe(["server/Composition/AntiphonComposition.cs:7 NpgsqlConnectionStringBuilder"]);
        (await Reported(("server/Other.cs", sites))).ShouldBe(["server/Other.cs:6 NpgsqlConnectionStringBuilder", "server/Other.cs:7 NpgsqlConnectionStringBuilder"]);
    }

    [Test]
    public async Task Tests_and_the_policy_file_are_not_checked()
    {
        var source = Bypass("var connection = new NpgsqlConnection(raw);");
        (await Reported(("tests/Antiphon.Tests/Fixtures/Bypass.cs", source))).ShouldBeEmpty();
        (await Reported((PostgresConnectionPolicyAnalyzer.PolicyFile, source))).ShouldBeEmpty();
        // A test project's link of a production file is checked in that file's own project.
        (await Reported(("tests/Antiphon.Tests/Fixtures/Empty.cs", "class Empty { }"), ("server/Linked/Bypass.cs", source))).ShouldBeEmpty();
        (await Reported(("server/Linked/Bypass.cs", source))).ShouldNotBeEmpty();
    }

    [Test]
    public async Task A_same_named_method_of_another_type_is_not_a_provider_call()
    {
        (await Reported(("server/Lookalike.cs", """
            class Facade
            {
                public void SetConnectionString(string value) { }
                public static object Create(string value) => value;
                public void UseNpgsqlLike(string value) { }
            }
            class Caller
            {
                void Run(Facade facade) { facade.SetConnectionString("x"); Facade.Create("x"); facade.UseNpgsqlLike("x"); }
            }
            """))).ShouldBeEmpty();
    }

    [Test]
    public async Task A_project_without_npgsql_is_skipped()
    {
        var platform = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);
        string[] names = ["System.Private.CoreLib", "System.Runtime"];
        var bare = names.Select(name => platform.First(path => Path.GetFileNameWithoutExtension(path) == name))
            .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path)).ToArray();
        (await Reported(bare, ("server/Plain.cs", "class NpgsqlConnection { public NpgsqlConnection(string raw) { } } class Use { object Open() => new NpgsqlConnection(\"x\"); }")))
            .ShouldBeEmpty();
    }
}
