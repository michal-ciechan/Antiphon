using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Antiphon.Analyzers;

/// <summary>
/// ANT1004 (CARD-0110 S7'): every test class is tagged Unit xor Integration, so the category-filter fast lanes cannot silently
/// rot. A class with tests (its own methods carry TUnit's [Test]) is reported when it has neither category, has both, or is
/// one lane with a test method tagged the other. Attributes are bound, so a partial class's parts count together and a
/// category spelled through an alias or a derived attribute counts. Replaces the source census of TestLaneCategoryGuardTests.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class TestLaneCategoryAnalyzer : DiagnosticAnalyzer
{
    public const string Id = "ANT1004";

    private static readonly DiagnosticDescriptor Rule = new(
        Id,
        "Test class outside exactly one lane",
        "Test class {0} {1}; the fast lanes pick classes by [Category(\"Unit\")] or [Category(\"Integration\")]",
        "Antiphon.Tests",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "CARD-0110 S7'. Tag the class with exactly one of Unit and Integration; a test method may repeat its " +
            "class's lane but not declare the other.");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = ImmutableArray.Create(Rule);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            var test = start.Compilation.GetTypeByMetadataName("TUnit.Core.TestAttribute");
            var category = start.Compilation.GetTypeByMetadataName("TUnit.Core.CategoryAttribute");
            if (test is null || category is null) return;
            start.RegisterSymbolAction(symbol => Analyze(symbol, test, category), SymbolKind.NamedType);
        });
    }

    private static void Analyze(SymbolAnalysisContext context, INamedTypeSymbol test, INamedTypeSymbol category)
    {
        var type = (INamedTypeSymbol)context.Symbol;
        if (type.TypeKind != TypeKind.Class || type.IsAbstract || type.IsStatic) return;
        var tests = type.GetMembers().OfType<IMethodSymbol>()
            .Where(method => method.GetAttributes().Any(attribute => Is(attribute.AttributeClass, test))).ToArray();
        if (tests.Length == 0) return;
        var unit = HasLane(type, "Unit", category);
        var integration = HasLane(type, "Integration", category);
        string? problem;
        if (!unit && !integration) problem = "has neither a Unit nor an Integration category";
        else if (unit && integration) problem = "is tagged both Unit and Integration";
        else if (unit && tests.Any(method => HasLane(method, "Integration", category))) problem = "is a Unit class with an Integration test method";
        else if (integration && tests.Any(method => HasLane(method, "Unit", category))) problem = "is an Integration class with a Unit test method";
        else return;
        var location = type.Locations.FirstOrDefault(candidate => candidate.IsInSource) ?? Location.None;
        context.ReportDiagnostic(Diagnostic.Create(Rule, location, Name(type), problem));
    }

    private static bool HasLane(ISymbol symbol, string lane, INamedTypeSymbol category) =>
        symbol.GetAttributes().Any(attribute => Is(attribute.AttributeClass, category)
            && attribute.ConstructorArguments.Length > 0 && attribute.ConstructorArguments[0].Value as string == lane);

    private static bool Is(INamedTypeSymbol? type, INamedTypeSymbol wanted)
    {
        for (; type is not null; type = type.BaseType)
            if (SymbolEqualityComparer.Default.Equals(type, wanted)) return true;
        return false;
    }

    private static string Name(INamedTypeSymbol type) =>
        type.ContainingType is null ? type.Name : Name(type.ContainingType) + "." + type.Name;
}
