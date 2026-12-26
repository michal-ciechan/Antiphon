using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Antiphon.Analyzers;

/// <summary>
/// ANT1003 (CARD-1913): EF 9 evaluates a call that reads no captured value inside a query expression, such as the instance
/// <c>UtcNow()</c> on <c>this</c> or a static helper of the same type, and writes the result into the SQL as a literal, so
/// every call compiles a new query. A call on a field or captured local, or one that takes an argument, becomes a parameter.
/// Reported: inside a lambda the compiler converts to an expression tree (<c>Expression&lt;T&gt;</c>, which is what an
/// IQueryable operator takes), a bare or <c>this.</c> call with no arguments, and any <c>UtcNow()</c> or
/// <c>GetUtcNow()</c> call. Static <c>DateTime.UtcNow</c> and <c>DateTimeOffset.UtcNow</c> are properties that Npgsql
/// translates to <c>now()</c>, and a lambda over objects in memory is a delegate, so neither is reported.
/// Replaces the checkout scan of EfLambdaClockGuardTests, which matched query operators by name.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class EfQueryLiteralCallAnalyzer : DiagnosticAnalyzer
{
    public const string Id = "ANT1003";

    private static readonly DiagnosticDescriptor Rule = new(
        Id,
        "Call inlined as a literal in an EF query",
        "{0}() inside an EF query expression is evaluated when the query is built and written into the SQL as a literal, so " +
            "every call compiles a new query; read it into a local before the query",
        "Antiphon.Data",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "CARD-1913. Compute clocks and other argument-free helper results before the query, so EF passes them as " +
            "parameters. DateTime.UtcNow and DateTimeOffset.UtcNow may stay inline: Npgsql translates them to now().");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = ImmutableArray.Create(Rule);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            if (!RepositoryScope.IsServer(start.Compilation)) return;
            var expression = start.Compilation.GetTypeByMetadataName("System.Linq.Expressions.Expression`1");
            if (expression is null) return;
            start.RegisterSyntaxNodeAction(node => Analyze(node, expression), SyntaxKind.InvocationExpression);
        });
    }

    private static void Analyze(SyntaxNodeAnalysisContext context, INamedTypeSymbol expression)
    {
        var call = (InvocationExpressionSyntax)context.Node;
        var name = InlinedName(call);
        if (name is null) return;
        foreach (var lambda in call.Ancestors().OfType<AnonymousFunctionExpressionSyntax>())
        {
            var converted = context.SemanticModel.GetTypeInfo(lambda, context.CancellationToken).ConvertedType;
            if (converted is not INamedTypeSymbol type || !SymbolEqualityComparer.Default.Equals(type.OriginalDefinition, expression)) continue;
            context.ReportDiagnostic(Diagnostic.Create(Rule, call.GetLocation(), name));
            return;
        }
    }

    /// <summary>The called name when the call would be inlined inside a query expression, else null (syntax only).</summary>
    internal static string? InlinedName(InvocationExpressionSyntax call)
    {
        var name = call.Expression switch
        {
            IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
            GenericNameSyntax generic => generic.Identifier.ValueText,
            MemberAccessExpressionSyntax access => access.Name.Identifier.ValueText,
            _ => null,
        };
        if (name is "UtcNow" or "GetUtcNow") return name;
        var bare = call.Expression is IdentifierNameSyntax or GenericNameSyntax
            || call.Expression is MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax };
        return bare && call.ArgumentList.Arguments.Count == 0 ? name : null;
    }
}
