using Antiphon.Tests.Infrastructure;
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
        "UseNpgsql", "AddNpgsqlDataSource", "AddNpgSql",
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

    private static List<string> FindFaults(string source, string path)
    {
        var faults = new List<string>();
        var tree = CSharpSyntaxTree.ParseText(source, path: path);
        foreach (var token in tree.GetRoot().DescendantTokens())
        {
            if (token.ValueText is "NpgsqlDataSourceBuilder" or "NpgsqlSlimDataSourceBuilder" or "NpgsqlDataSource"
                || (token.ValueText == "NpgsqlConnection" && token.Parent?.AncestorsAndSelf()
                    .OfType<ObjectCreationExpressionSyntax>().Any(creation => creation.Type.Span.Contains(token.Span)) == true))
            {
                faults.Add($"{path}:{Line(token.SpanStart)} {token.ValueText}");
            }

            if (token.ValueText is not ("UseNpgsql" or "AddNpgsqlDataSource" or "AddNpgSql" or "UseNpgsqlConnection"))
                continue;
            var method = token.Parent;
            if (method?.Parent is MemberAccessExpressionSyntax member && member.Name == method)
                method = member;
            if (method?.Parent is not InvocationExpressionSyntax invocation)
                continue;
            var argument = invocation.ArgumentList.Arguments.FirstOrDefault()?.Expression.ToString();
            if ((path, token.ValueText, argument) is
                ("server/Program.cs", "AddNpgSql", "applicationPostgres.ConnectionString") or
                ("server/Infrastructure/Agents/HangfireConfiguration.cs", "UseNpgsqlConnection", "source.ConnectionString ?? string.Empty"))
                continue;
            faults.Add($"{path}:{Line(token.SpanStart)} {token.ValueText}");
        }

        return faults;

        int Line(int offset) => tree.GetText().Lines.GetLineFromPosition(offset).LineNumber + 1;
    }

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
