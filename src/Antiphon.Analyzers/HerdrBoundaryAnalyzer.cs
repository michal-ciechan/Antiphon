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
/// Herdr boundary (owner decision 2026-12-01; docs/herdr-sessions.md "Herdr boundary"): non-Herdr server code reaches Herdr
/// behaviour only through <c>IHerdrLane</c>. ANT1007 reports a name in a non-exempt server file that binds to a Herdr server
/// service or wire type (<see cref="HerdrTypes"/>), a Herdr method of the runner client (<see cref="HerdrRunnerClientMembers"/>)
/// or a <c>RunnerCapabilityFeatures.Herdr*</c> member, unless <see cref="Allowed"/> lists the file and the name. Names bind, so
/// comments, strings and an unrelated member that shares a name do not count, and an alias is seen through. ANT1008 reports
/// an <see cref="Allowed"/> row whose file the project compiles but no longer names it, so the list only shrinks.
/// Exempt: files whose name starts with Herdr, IHerdrLane.cs, server/Composition/, <see cref="WireBoundaryFiles"/> and
/// server/Infrastructure/Agents/SessionRunner/PhoneHome*RunnerClient.cs (the runner wire boundary).
/// Replaces the source scan of HerdrBoundaryGuardTests and herdr-boundary-allowlist.txt; RepositoryAnalyzerTableGuardTests
/// checks that the files named here exist.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class HerdrBoundaryAnalyzer : DiagnosticAnalyzer
{
    public const string ReferenceId = "ANT1007";
    public const string StaleRowId = "ANT1008";
    private const string CapabilityFeatures = "RunnerCapabilityFeatures";
    private const string RunnerClientDirectory = "server/Infrastructure/Agents/SessionRunner/";

    public static readonly ImmutableHashSet<string> HerdrTypes = ImmutableHashSet.Create(StringComparer.Ordinal,
        // Herdr server services and policies.
        "HerdrSupervisionStateService", "HerdrSupervisionFailureEvidence", "HerdrAgentKindMap", "HerdrLaunchContextResolver",
        "HerdrPaneDisposalService", "HerdrLabelFollowService", "HerdrStatusCorroborationService", "HerdrPlacementLock",
        "HerdrPendingAlertState",
        // The lane implementation (Antiphon.Server.Herdr since slice 6): non-Herdr code names IHerdrLane; the hand-built
        // constructor fallbacks are the allow-listed exception.
        "HerdrLane",
        // Herdr wire/contract types (Antiphon.SessionRunner.Contracts).
        "HerdrProblemTypes", "HerdrPendingReasons", "HerdrLaunchOptions", "HerdrPaneDisposalCodes", "HerdrExitReasons",
        "HerdrPaneOrigins", "HerdrAttachRequest", "HerdrPaneInspectDto", "HerdrNativeSessionSources");

    /// <summary>The Herdr-only methods of <c>ISessionRunnerClient</c>.</summary>
    public static readonly ImmutableHashSet<string> HerdrRunnerClientMembers = ImmutableHashSet.Create(StringComparer.Ordinal,
        "InspectHerdrPaneAsync", "PreviewHerdrPaneDisposalAsync", "DisposeHerdrPaneAsync", "GetHerdrPaneDisposalPreviewAsync",
        "GetHerdrPaneDisposalAsync", "AttachHerdrAsync", "CheckHerdrPlacementAsync");

    /// <summary>The runner wire boundary: these files ARE the transport to the runner.</summary>
    public static readonly ImmutableArray<string> WireBoundaryFiles = ImmutableArray.Create(
        "server/Application/Interfaces/ISessionRunnerClient.cs",
        "server/Application/Dtos/AgentLaunchSpec.cs",
        RunnerClientDirectory + "SessionRunnerHttpClient.cs",
        RunnerClientDirectory + "RunnerScopedSessionRunnerClient.cs",
        RunnerClientDirectory + "RoutingSessionRunnerClient.cs",
        RunnerClientDirectory + "RunnerContractMapper.cs");

    /// <summary>
    /// Non-Herdr server files that still name a guarded name. Do not add rows to make a new reference pass: move it behind
    /// IHerdrLane. The one group left (slice 6, when HerdrLane moved into Antiphon.Server.Herdr): the constructor fallbacks of
    /// services that tests and hand-built harnesses construct without DI. They take IHerdrLane? and fall back to
    /// HerdrLane.Create, HerdrLane.ForContext or HerdrLane.PolicyOnly. Replacing them means registering the lane in every such
    /// harness (AttentionService alone has 54 hand-built constructions), so they stay, listed here, and the list only shrinks.
    /// </summary>
    public static readonly ImmutableArray<(string Group, string Path, string Name)> Allowed = ImmutableArray.Create(
        ("lane-fallback", "server/Application/Services/AgentControlService.cs", "HerdrLane"),
        ("lane-fallback", "server/Application/Services/AgentService.cs", "HerdrLane"),
        ("lane-fallback", "server/Application/Services/AgentSessionRuntime.cs", "HerdrLane"),
        ("lane-fallback", "server/Application/Services/AgentSessionService.cs", "HerdrLane"),
        ("lane-fallback", "server/Application/Services/AgentSupervisorService.cs", "HerdrLane"),
        ("lane-fallback", "server/Application/Services/AttentionService.cs", "HerdrLane"),
        ("lane-fallback", "server/Application/Services/ChatChannelService.cs", "HerdrLane"),
        ("lane-fallback", "server/Application/Services/SessionMessageQueueService.cs", "HerdrLane"));

    private static readonly DiagnosticDescriptor Reference = new(
        ReferenceId,
        "Herdr named outside the Herdr boundary",
        "{0} is named in {1}; non-Herdr server code reaches Herdr through IHerdrLane",
        "Antiphon.Boundaries",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "docs/herdr-sessions.md \"Herdr boundary\". Move the call behind IHerdrLane; do not add an allow-list row.");

    private static readonly DiagnosticDescriptor StaleRow = new(
        StaleRowId,
        "Stale Herdr boundary allow-list row",
        "{0} no longer names {1}; delete its row from HerdrBoundaryAnalyzer.Allowed",
        "Antiphon.Boundaries",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        customTags: WellKnownDiagnosticTags.CompilationEnd);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = ImmutableArray.Create(Reference, StaleRow);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            if (!RepositoryScope.IsServer(start.Compilation)) return;
            var allowed = new AllowListUse(Allowed);
            var aliases = AliasNames.Collect(start.Compilation, start.CancellationToken);
            start.RegisterSemanticModelAction(model => Scan(model, aliases, allowed));
            start.RegisterCompilationEndAction(end => allowed.ReportStale(end, StaleRow));
        });
    }

    public static bool IsExempt(string path)
    {
        var slash = path.LastIndexOf('/');
        var name = path.Substring(slash + 1);
        return name.StartsWith("Herdr", StringComparison.Ordinal)
            || name == "IHerdrLane.cs"
            || path.StartsWith("server/Composition/", StringComparison.Ordinal)
            || WireBoundaryFiles.Contains(path)
            || (path.StartsWith(RunnerClientDirectory, StringComparison.Ordinal) && slash == RunnerClientDirectory.Length - 1
                && name.StartsWith("PhoneHome", StringComparison.Ordinal) && name.EndsWith("RunnerClient.cs", StringComparison.Ordinal));
    }

    private static void Scan(SemanticModelAnalysisContext context, HashSet<string> aliases, AllowListUse allowed)
    {
        var tree = context.SemanticModel.SyntaxTree;
        var path = RepositoryPath.Display(tree.FilePath);
        if (IsExempt(path)) return;
        foreach (var token in tree.GetRoot(context.CancellationToken).DescendantTokens())
        {
            if (!token.IsKind(SyntaxKind.IdentifierToken) || token.Parent is not SimpleNameSyntax name) continue;
            var text = token.ValueText;
            if (!text.StartsWith("Herdr", StringComparison.Ordinal) && !HerdrTypes.Contains(text) && !HerdrRunnerClientMembers.Contains(text)
                && !aliases.Contains(text))
                continue;
            var info = context.SemanticModel.GetSymbolInfo(name, context.CancellationToken);
            var symbol = info.Symbol ?? info.CandidateSymbols.FirstOrDefault();
            if (symbol is IAliasSymbol alias) symbol = alias.Target;
            var guarded = Guarded(symbol);
            if (guarded is null) continue;
            if (allowed.Allows(path, guarded)) continue;
            context.ReportDiagnostic(Diagnostic.Create(Reference, token.GetLocation(), guarded, path));
        }
    }

    /// <summary>The guarded name a symbol stands for, as an <see cref="Allowed"/> row spells it, or null.</summary>
    internal static string? Guarded(ISymbol? symbol) => symbol?.OriginalDefinition switch
    {
        INamedTypeSymbol type when HerdrTypes.Contains(type.Name) => type.Name,
        IMethodSymbol { MethodKind: MethodKind.Constructor } constructor when HerdrTypes.Contains(constructor.ContainingType.Name) =>
            constructor.ContainingType.Name,
        IMethodSymbol method when HerdrRunnerClientMembers.Contains(method.Name) => method.Name,
        IFieldSymbol or IPropertySymbol when symbol.Name.StartsWith("Herdr", StringComparison.Ordinal)
            && symbol.ContainingType?.Name == CapabilityFeatures => CapabilityFeatures + "." + symbol.Name,
        _ => null,
    };
}
