using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Antiphon.Analyzers;

/// <summary>
/// A Windows checkout stores a test source as CRLF, so a multi-line raw string literal holds CRLF there and LF on Linux; as
/// a needle searched for in a checked-out file it then matches on one lane only. ANT1034 reports, in a tests/ source, a
/// local (or local constant) initialised with a raw string literal of two or more lines that is passed directly as the
/// first argument of <c>ShouldContain</c>, <c>Contains</c> or <c>IndexOf</c>, when its block neither passes it to
/// <c>SourceLines(</c> nor calls <c>.Replace(</c> on it. Fields are not read, as before: a class-level literal is usually
/// expected output the code under test writes from the same constant, not a needle for a checked-out file. Moved from
/// VolumeRetirementApplyGateTests.Multiline_raw_source_needles_are_newline_normalised, which read every tests/ source.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class RawSourceNeedleAnalyzer : DiagnosticAnalyzer
{
    public const string RawNeedleId = "ANT1034";

    private static readonly DiagnosticDescriptor RawNeedle = new(
        RawNeedleId,
        "Multi-line raw needle compared without newline normalisation",
        "{0}: the multi-line raw literal {1} is searched for as is; pass SourceLines({1}) or {1}.Replace(\"\\r\\n\", \"\\n\") so a CRLF checkout matches",
        "Antiphon.Tests",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = ImmutableArray.Create(RawNeedle);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterSyntaxTreeAction(tree =>
        {
            var path = RepositoryPath.UnderTests(tree.Tree.FilePath);
            if (path is null) return;
            foreach (var (use, name) in Find(tree.Tree.GetRoot(tree.CancellationToken)))
                tree.ReportDiagnostic(Diagnostic.Create(RawNeedle, use.GetLocation(), path, name));
        });
    }

    private static readonly string[] Searches = ["ShouldContain", "Contains", "IndexOf"];

    /// <summary>Each raw use of a multi-line raw needle: the argument and the needle's name.</summary>
    public static IEnumerable<(ArgumentSyntax Use, string Name)> Find(SyntaxNode root)
    {
        foreach (var variable in root.DescendantNodes().OfType<VariableDeclaratorSyntax>())
        {
            if (variable.Initializer?.Value is not LiteralExpressionSyntax literal
                || !literal.Token.IsKind(SyntaxKind.MultiLineRawStringLiteralToken)
                || literal.Token.ValueText.IndexOf('\n') < 0) continue;
            if (variable.Parent?.Parent is not LocalDeclarationStatementSyntax { Parent: { } scope }) continue;
            var name = variable.Identifier.ValueText;
            var calls = scope.DescendantNodes().OfType<InvocationExpressionSyntax>().ToArray();
            var normalised = calls.Any(call => MethodName(call) == "SourceLines" && call.ArgumentList.Arguments.FirstOrDefault()?.Expression is { } first
                    && first.ToString().StartsWith(name, StringComparison.Ordinal))
                || calls.Any(call => call.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Replace", Expression: IdentifierNameSyntax target }
                    && target.Identifier.ValueText == name);
            if (normalised) continue;
            foreach (var call in calls)
            {
                if (!Searches.Contains(MethodName(call), StringComparer.Ordinal)) continue;
                if (call.ArgumentList.Arguments.FirstOrDefault() is { Expression: IdentifierNameSyntax used } argument && used.Identifier.ValueText == name)
                    yield return (argument, name);
            }
        }
    }

    private static string? MethodName(InvocationExpressionSyntax call) => call.Expression switch
    {
        MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
        MemberBindingExpressionSyntax binding => binding.Name.Identifier.ValueText,
        SimpleNameSyntax name => name.Identifier.ValueText,
        _ => null,
    };
}
