using Antiphon.Tests.Infrastructure;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Invariants;

[Category("RepositoryInvariant")]
[Category("Unit")]
public sealed class PostgresConnectionPolicyGuardTests
{
    private static readonly string[] ProviderTokens =
    [
        "NpgsqlConnection", "NpgsqlDataSource", "NpgsqlSlimDataSourceBuilder",
        "UseNpgsql", "AddNpgsql", "AddNpgSql", "SetConnectionString",
    ];

    [Test]
    public void provider_entry_points_use_the_shared_postgres_policy()
    {
        var root = DockerStackDocuments.RepoRoot;
        var faults = new List<string>();
        foreach (var file in SourceFiles(root, repositoryRoot: true))
        {
            var source = File.ReadAllText(file);
            // Migrations reference Npgsql model types. Parse only files that mention connection APIs.
            if (!ProviderTokens.Any(token => source.Contains(token, StringComparison.Ordinal)))
                continue;

            var path = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (path == "src/Antiphon.Postgres/PostgresConnection.cs")
                continue;

            faults.AddRange(FindFaults(source, path));
        }

        faults.ShouldBeEmpty("Create PostgreSQL connections through PostgresConnection.\n" + string.Join('\n', faults));
    }

    [Test]
    [Arguments("var connection = new NpgsqlConnection(raw);", "NpgsqlConnection")]
    [Arguments("NpgsqlConnection connection = new(raw);", "NpgsqlConnection")]
    [Arguments("var builder = new NpgsqlConnectionStringBuilder(raw);", "NpgsqlConnectionStringBuilder")]
    [Arguments("context.Database.SetConnectionString(raw);", "SetConnectionString")]
    public void provider_guard_rejects_raw_construction_and_replacement(string statement, string expectedApi)
    {
        var source = $$"""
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
        var faults = FindFaults(source, "samples/Bypass.cs");
        faults.Count.ShouldBe(1, $"Expected the guard to reject {expectedApi}");
        faults[0].ShouldEndWith(" " + expectedApi);
    }

    [Test]
    public void provider_guard_rejects_a_raw_constructor_using_a_project_global_import()
    {
        var faults = FindProjectFaults(new Dictionary<string, string>
        {
            ["samples/GlobalUsings.cs"] = "global using Npgsql;",
            ["samples/Bypass.cs"] = "class Bypass { object Open(string raw) => new NpgsqlConnection(raw); }"
        });

        faults.ShouldHaveSingleItem().ShouldBe("samples/Bypass.cs:1 NpgsqlConnection");
    }

    private static List<string> FindProjectFaults(IReadOnlyDictionary<string, string> sources) =>
        sources.SelectMany(source => FindFaults(source.Value, source.Key)).ToList();

    private static readonly CSharpCompilation Compilation = CSharpCompilation.Create("PostgresConnectionPolicy",
        references: ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Select(path => MetadataReference.CreateFromFile(path)),
        options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

    private static List<string> FindFaults(string source, string path)
    {
        var faults = new List<string>();
        var tree = CSharpSyntaxTree.ParseText(source, path: path);
        var nodes = tree.GetRoot().DescendantNodes().ToArray();
        var model = Compilation.AddSyntaxTrees(tree).GetSemanticModel(tree);
        foreach (var creation in nodes.OfType<BaseObjectCreationExpressionSyntax>())
        {
            var info = model.GetTypeInfo(creation);
            var type = info.Type ?? info.ConvertedType;
            var typeName = type?.ToDisplayString();
            var providerType = typeName is "Npgsql.NpgsqlConnection" or "Npgsql.NpgsqlConnectionStringBuilder"
                or "Npgsql.NpgsqlDataSourceBuilder" or "Npgsql.NpgsqlSlimDataSourceBuilder";
            if (!providerType)
                continue;

            var argument = creation.ArgumentList?.Arguments.FirstOrDefault()?.Expression.ToString();
            if (type!.Name == "NpgsqlConnectionStringBuilder" && IsAllowedBuilder(path, argument))
                continue;
            AddFault(creation, type.Name);
        }

        foreach (var invocation in nodes.OfType<InvocationExpressionSyntax>())
        {
            var method = invocation.Expression switch
            {
                MemberAccessExpressionSyntax member => member.Name,
                MemberBindingExpressionSyntax binding => binding.Name,
                SimpleNameSyntax simple => simple,
                _ => null
            };
            if (method is null)
                continue;
            var name = method.Identifier.ValueText;
            if (name == "SetConnectionString" || name == "Create")
            {
                var symbol = model.GetSymbolInfo(invocation).Symbol as IMethodSymbol;
                var owner = (symbol?.ReducedFrom ?? symbol)?.ContainingType.ToDisplayString();
                if (name == "SetConnectionString"
                    && (owner is null or "Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions"))
                    AddFault(invocation, name);
                else if (name == "Create" && owner == "Npgsql.NpgsqlDataSource")
                    AddFault(invocation, "NpgsqlDataSource");
                continue;
            }

            if (name is not ("UseNpgsql" or "AddNpgsql" or "AddNpgsqlDataSource" or "AddNpgSql" or "UseNpgsqlConnection"))
                continue;
            var argument = invocation.ArgumentList.Arguments.FirstOrDefault()?.Expression.ToString();
            if ((path, name, argument) is
                ("server/Program.cs", "AddNpgSql", "applicationPostgres.ConnectionString") or
                ("server/Infrastructure/Agents/HangfireConfiguration.cs", "UseNpgsqlConnection", "source.ConnectionString ?? string.Empty"))
                continue;
            AddFault(invocation, name);
        }
        return faults;

        void AddFault(SyntaxNode node, string api)
        {
            var line = tree.GetText().Lines.GetLineFromPosition(node.SpanStart).LineNumber + 1;
            faults.Add($"{path}:{line} {api}");
        }
    }

    // These sites inspect settings or prepare inputs to the shared policy. Keep each exception
    // tied to the expression so another use in the same file still passes through the guard.
    private static bool IsAllowedBuilder(string path, string? argument) => (path, argument) is
        ("server/Infrastructure/Data/ApplicationPostgresConnection.cs", "connectionString") or
        ("server/Program.cs", "rawConnectionString" or "connectionString") or
        ("server/Api/Endpoints/DiagnosticsEndpoints.cs", "db.Database.GetConnectionString()") or
        ("scripts/lib/Antiphon.Nightly/DevPostgresCheck.cs", "ResolveConnectionString(host, files, root, simpleMode)");

    private static IEnumerable<string> SourceFiles(string directory, bool repositoryRoot = false)
    {
        foreach (var file in Directory.EnumerateFiles(directory, "*.cs"))
            yield return file;
        foreach (var child in Directory.EnumerateDirectories(directory))
        {
            var name = Path.GetFileName(child);
            if ((repositoryRoot && name is ("tests" or "docs"))
                || name is "bin" or "obj" or "node_modules" || name.StartsWith('.') || name.StartsWith("bin-", StringComparison.Ordinal))
                continue;
            if (File.GetAttributes(child).HasFlag(FileAttributes.ReparsePoint))
                continue;
            foreach (var file in SourceFiles(child))
                yield return file;
        }
    }
}
