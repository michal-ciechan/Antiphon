using System;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Antiphon.Analyzers;

/// <summary>
/// ANT1020: PostgreSQL connections are made through <c>PostgresConnection</c> (src/Antiphon.Postgres), which applies the shared
/// pool, timeout and keepalive policy. Outside tests/, a project may not construct an <c>NpgsqlConnection</c>,
/// <c>NpgsqlConnectionStringBuilder</c>, <c>NpgsqlDataSourceBuilder</c> or <c>NpgsqlSlimDataSourceBuilder</c>, call
/// <c>NpgsqlDataSource.Create</c> or EF's <c>SetConnectionString</c>, or register a provider (<c>UseNpgsql</c>,
/// <c>AddNpgsql</c>, <c>AddNpgsqlDataSource</c>, <c>AddNpgSql</c>, <c>UseNpgsqlConnection</c>), except at the sites in
/// <see cref="AllowedBuilders"/> and <see cref="AllowedRegistrations"/>, each tied to its argument so another use in the same
/// file is still reported. Names bind, so a global using or an alias is seen through. Replaces the Roslyn compile of
/// PostgresConnectionPolicyGuardTests, which now checks that every project with a provider call runs the analyzers.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class PostgresConnectionPolicyAnalyzer : DiagnosticAnalyzer
{
    public const string Id = "ANT1020";

    /// <summary>The one file that builds connections.</summary>
    public const string PolicyFile = "src/Antiphon.Postgres/PostgresConnection.cs";

    internal static readonly ImmutableHashSet<string> ProviderTypes = ImmutableHashSet.Create(StringComparer.Ordinal,
        "Npgsql.NpgsqlConnection", "Npgsql.NpgsqlConnectionStringBuilder", "Npgsql.NpgsqlDataSourceBuilder",
        "Npgsql.NpgsqlSlimDataSourceBuilder");

    internal static readonly ImmutableHashSet<string> Registrations = ImmutableHashSet.Create(StringComparer.Ordinal,
        "UseNpgsql", "AddNpgsql", "AddNpgsqlDataSource", "AddNpgSql", "UseNpgsqlConnection");

    /// <summary>Builders that inspect settings or prepare input to the shared policy: (file, first argument).</summary>
    public static readonly ImmutableArray<(string Path, string Argument)> AllowedBuilders = ImmutableArray.Create(
        ("server/Infrastructure/Data/ApplicationPostgresConnection.cs", "connectionString"),
        ("server/Composition/AntiphonComposition.cs", "connectionString"),
        ("server/Api/Endpoints/DiagnosticsEndpoints.cs", "db.Database.GetConnectionString()"),
        ("scripts/lib/Antiphon.Nightly/DevPostgresCheck.cs", "ResolveConnectionString(host, files, root, simpleMode)"));

    /// <summary>Provider registrations that take the policy's connection string: (file, method, first argument).</summary>
    public static readonly ImmutableArray<(string Path, string Method, string Argument)> AllowedRegistrations = ImmutableArray.Create(
        ("server/Composition/AntiphonComposition.cs", "AddNpgSql", "applicationPostgres.ConnectionString"),
        ("server/Infrastructure/Agents/HangfireConfiguration.cs", "UseNpgsqlConnection", "source.ConnectionString ?? string.Empty"));

    private static readonly DiagnosticDescriptor Rule = new(
        Id,
        "PostgreSQL connection outside the shared policy",
        "{0} uses {1}; create PostgreSQL connections through PostgresConnection",
        "Antiphon.Data",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "A connection made directly skips the shared pool, timeout and keepalive settings. Take the connection " +
            "string or data source from PostgresConnection.");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = ImmutableArray.Create(Rule);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            // Every provider API lives in Npgsql or a package built on it.
            if (start.Compilation.GetTypeByMetadataName("Npgsql.NpgsqlConnection") is null) return;
            // A test project is not checked, nor a production file it links (its own project checks that): skipping the
            // compilation saves every operation callback in the test projects that reference Npgsql through the server.
            if (start.Compilation.SyntaxTrees.Any(tree => RepositoryPath.UnderTests(tree.FilePath) is not null)) return;
            start.RegisterOperationAction(Created, OperationKind.ObjectCreation);
            start.RegisterOperationAction(Invoked, OperationKind.Invocation);
        });
    }

    private static void Created(OperationAnalysisContext context)
    {
        var creation = (IObjectCreationOperation)context.Operation;
        var type = creation.Type;
        if (type is null || !ProviderTypes.Contains(type.ToDisplayString())) return;
        var path = Checked(creation.Syntax.SyntaxTree.FilePath);
        if (path is null) return;
        var argument = FirstArgument(creation.Syntax);
        if (type.Name == "NpgsqlConnectionStringBuilder" && AllowedBuilders.Any(site => site.Path == path && site.Argument == argument))
            return;
        Report(context, creation.Syntax, path, type.Name);
    }

    private static void Invoked(OperationAnalysisContext context)
    {
        var invocation = (IInvocationOperation)context.Operation;
        var method = invocation.TargetMethod;
        var name = method.Name;
        string api;
        if (name == "SetConnectionString")
        {
            if ((method.ReducedFrom ?? method).ContainingType?.ToDisplayString() != "Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions")
                return;
            api = name;
        }
        else if (name == "Create" && method.ContainingType?.ToDisplayString() == "Npgsql.NpgsqlDataSource") api = "NpgsqlDataSource";
        else if (Registrations.Contains(name)) api = name;
        else return;
        var path = Checked(invocation.Syntax.SyntaxTree.FilePath);
        if (path is null) return;
        var argument = FirstArgument(invocation.Syntax);
        if (AllowedRegistrations.Any(site => site.Path == path && site.Method == name && site.Argument == argument)) return;
        Report(context, invocation.Syntax, path, api);
    }

    /// <summary>The repository path the rule checks, or null for tests/ and the policy file.</summary>
    private static string? Checked(string file)
    {
        if (RepositoryPath.UnderTests(file) is not null) return null;
        var path = RepositoryPath.Relative(file);
        return path == PolicyFile ? null : path;
    }

    private static string? FirstArgument(SyntaxNode node) => node switch
    {
        BaseObjectCreationExpressionSyntax creation => creation.ArgumentList?.Arguments.FirstOrDefault()?.Expression.ToString(),
        InvocationExpressionSyntax invocation => invocation.ArgumentList.Arguments.FirstOrDefault()?.Expression.ToString(),
        _ => null,
    };

    private static void Report(OperationAnalysisContext context, SyntaxNode node, string path, string api) =>
        context.ReportDiagnostic(Diagnostic.Create(Rule, node.GetLocation(), path, api));
}
