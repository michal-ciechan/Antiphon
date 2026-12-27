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
/// CARD-1620: the test-timing recorder keeps an operation label only when it is in its fixed vocabulary
/// (<c>TestTimingSession.OperationVocabulary</c>, tests/Shared/TestTiming.cs) and writes any other text as "omitted", so
/// no command line, path or secret becomes a label; a call site's label missing from the vocabulary leaves its slow span
/// unattributed. ANT1035 reports a <c>BeginPhase</c>/<c>BeginFixturePhase</c> call on TestTiming or TestTimingSession whose
/// operation argument is a constant string the vocabulary does not hold. The vocabulary is read from the constant of the
/// assembly that declares the called method, source or metadata, so a project that links TestTiming.cs and one that
/// references Antiphon.Tests.Support.Core are both checked. A computed label is not checked. Replaces the tests/ text scan
/// of TestTimingOperationLabelTests.C1620_EveryCallSiteOperationLabelIsKept.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class TestTimingLabelAnalyzer : DiagnosticAnalyzer
{
    public const string UnlistedLabelId = "ANT1035";

    private const string Namespace = "Antiphon.Tests.TestHelpers";
    private const string SessionType = Namespace + ".TestTimingSession";
    private const string VocabularyField = "OperationVocabulary";
    private static readonly string[] Methods = ["BeginPhase", "BeginFixturePhase"];
    private static readonly string[] Owners = ["TestTiming", "TestTimingSession"];

    private static readonly DiagnosticDescriptor UnlistedLabel = new(
        UnlistedLabelId,
        "Test-timing operation label outside the vocabulary",
        "\"{0}\" is not in TestTimingSession.OperationVocabulary (tests/Shared/TestTiming.cs); add it there, or the recorder writes it as \"omitted\"",
        "Antiphon.Tests",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "CARD-1620. Only static call-site labels are kept, so a slow span can be attributed and no free text becomes a label.");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = ImmutableArray.Create(UnlistedLabel);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            var vocabularies = new System.Collections.Concurrent.ConcurrentDictionary<IAssemblySymbol, ImmutableHashSet<string>?>(SymbolEqualityComparer.Default);
            start.RegisterSyntaxNodeAction(node => Check(node, vocabularies), SyntaxKind.InvocationExpression);
        });
    }

    private static void Check(SyntaxNodeAnalysisContext context,
        System.Collections.Concurrent.ConcurrentDictionary<IAssemblySymbol, ImmutableHashSet<string>?> vocabularies)
    {
        var call = (InvocationExpressionSyntax)context.Node;
        var name = call.Expression switch
        {
            MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
            SimpleNameSyntax simple => simple.Identifier.ValueText,
            _ => null,
        };
        if (name is null || !Methods.Contains(name, StringComparer.Ordinal)) return;
        if (context.SemanticModel.GetSymbolInfo(call, context.CancellationToken).Symbol is not IMethodSymbol method
            || !Owners.Contains(method.ContainingType.Name, StringComparer.Ordinal)
            || method.ContainingType.ContainingNamespace.ToDisplayString() != Namespace) return;
        var argument = OperationArgument(call, method);
        if (argument is null) return;
        if (context.SemanticModel.GetConstantValue(argument.Expression, context.CancellationToken) is not { HasValue: true, Value: string label }) return;
        var vocabulary = vocabularies.GetOrAdd(method.ContainingAssembly, Vocabulary);
        if (vocabulary is null || vocabulary.Contains(label)) return;
        context.ReportDiagnostic(Diagnostic.Create(UnlistedLabel, argument.GetLocation(), label));
    }

    /// <summary>The labels of TestTimingSession.OperationVocabulary in <paramref name="assembly"/>, or null when it has none.</summary>
    public static ImmutableHashSet<string>? Vocabulary(IAssemblySymbol assembly) =>
        assembly.GetTypeByMetadataName(SessionType)?.GetMembers(VocabularyField).OfType<IFieldSymbol>()
            .FirstOrDefault(field => field.HasConstantValue)?.ConstantValue is string text
            ? text.Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries).ToImmutableHashSet(StringComparer.Ordinal)
            : null;

    private static ArgumentSyntax? OperationArgument(InvocationExpressionSyntax call, IMethodSymbol method)
    {
        var arguments = call.ArgumentList.Arguments;
        for (var index = 0; index < arguments.Count; index++)
        {
            var parameter = arguments[index].NameColon is { } named
                ? method.Parameters.FirstOrDefault(candidate => candidate.Name == named.Name.Identifier.ValueText)
                : index < method.Parameters.Length ? method.Parameters[index] : null;
            if (parameter?.Name == "operation") return arguments[index];
        }

        return null;
    }
}
