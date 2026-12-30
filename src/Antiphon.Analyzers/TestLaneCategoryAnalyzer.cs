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
/// Every test project runs the repository analyzers; this rule holds in the lane projects (<see cref="LaneAssemblies"/>).
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class TestLaneCategoryAnalyzer : DiagnosticAnalyzer
{
    public const string Id = "ANT1004";

    /// <summary>The test projects (assembly names) whose classes must sit in exactly one lane. A new lane project joins the list.</summary>
    public static readonly ImmutableHashSet<string> LaneAssemblies = ImmutableHashSet.Create(System.StringComparer.Ordinal,
        "Antiphon.Tests",
        "Antiphon.Tests.Scripts",
        "Antiphon.Tests.Release",
        "Antiphon.Tests.Invariants",
        "Antiphon.Tests.AssemblyCensus",
        "Antiphon.Tests.Tui",
        "Antiphon.Server.Git.Tests",
        "Antiphon.Server.Review.Tests",
        "Antiphon.HostCleanup.Tests",
        "Antiphon.Server.Byoa.Tests",
        "Antiphon.Server.TeamHome.Tests",
        "Antiphon.Server.ApiSettings.Tests",
        "Antiphon.Server.ApiKeys.Tests",
        "Antiphon.Server.AgentTui.Tests",
        "Antiphon.Server.Hosting.Tests",
        "Antiphon.Server.PhoneHome.Tests",
        "Antiphon.Server.SessionQueue.Tests",
        "Antiphon.Server.ReviewWeb.Tests",
        "Antiphon.Server.Routing.Tests",
        "Antiphon.Server.Channels.Tests",
        "Antiphon.Server.Distillation.Tests",
        "Antiphon.Server.Quotas.Tests",
        "Antiphon.Server.Boot.Tests",
        "Antiphon.Server.WorktreeCleanup.Tests",
        "Antiphon.Server.HeldEvents.Tests",
        "Antiphon.Server.WorkspacePaths.Tests",
        "Antiphon.Server.ReceiptScan.Tests",
        "Antiphon.Server.TaskProgress.Tests",
        "Antiphon.Server.Specialists.Tests",
        "Antiphon.Server.Settings.Tests",
        "Antiphon.Server.Orchestrator.Tests",
        "Antiphon.Server.TrackerSync.Tests",
        "Antiphon.Server.CapacityRecovery.Tests",
        "Antiphon.Server.DataRetention.Tests",
        "Antiphon.Server.OutboundDelivery.Tests",
        "Antiphon.Server.ContextCompaction.Tests",
        "Antiphon.Server.Cards.Tests",
        "Antiphon.Server.Notifications.Tests",
        "Antiphon.Server.AgentInstructions.Tests",
        "Antiphon.Server.Workflows.Tests",
        "Antiphon.Server.LandDelivery.Tests",
        "Antiphon.Server.LandProtocol.Tests",
        "Antiphon.Server.LandCleanup.Tests",
        "Antiphon.Server.Projects.Tests",
        "Antiphon.Server.RemoteControl.Tests",
        "Antiphon.Server.Herdr.Tests",
        "Antiphon.Server.Attention.Tests",
        "Antiphon.Server.RunnerCapacity.Tests",
        "Antiphon.Server.HostLoad.Tests",
        "Antiphon.Server.Supervision.Tests",
        "Antiphon.Server.DispatchConcurrency.Tests",
        "Antiphon.Server.CardFiles.Tests",
        "Antiphon.Server.Expectations.Tests",
        "Antiphon.ServerStack.Tests",
        "Antiphon.Desktop.Tests",
        "Antiphon.OperatorCli.Tests",
        "Antiphon.Server.PostLandMutation.Tests",
        "Antiphon.Server.StandingSessions.Tests",
        "Antiphon.Server.TaskParking.Tests",
        "Antiphon.Server.DesktopLegacyRelease.Tests",
        "Antiphon.TestHarness.Tests",
        "Antiphon.Analyzers.Tests",
        "Antiphon.Server.TaskChecks.Tests",
        "Antiphon.Server.BootWatch.Tests",
        "Antiphon.Server.CapacityAdmission.Tests",
        "Antiphon.Server.InstructionBundles.Tests",
        "Antiphon.Server.LandPublication.Tests",
        "Antiphon.Server.TaskCommits.Tests",
        "Antiphon.Server.RunnerSettlement.Tests",
        "Antiphon.Server.Sessions.Tests",
        "Antiphon.Server.ReviewEvidence.Tests",
        "Antiphon.Server.DispatchBase.Tests",
        "Antiphon.Server.DispatchPipeline.Tests",
        "Antiphon.Server.StackContracts.Tests",
        "Antiphon.Server.TaskCreate.Tests",
        "Antiphon.Server.TaskReply.Tests");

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
            if (!LaneAssemblies.Contains(start.Compilation.AssemblyName ?? "")) return;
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
