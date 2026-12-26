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
/// Codex boundary (owner decision 2026-12-01; docs/agent-kinds.md "Codex boundary"): non-Codex server code reaches
/// Codex-specific behaviour only through <c>IAgentKindIntegration</c>. ANT1009 reports, in a non-exempt server file, a name
/// that binds to a Codex type (<see cref="CodexTypes"/>), keyed <c>Name</c>, and a branch on <c>AgentKind.Codex</c> (a
/// <c>==</c>/<c>!=</c>/<c>is</c> operand, a constant or type pattern, a <c>case</c> label), keyed
/// <c>AgentKind.Codex@Member</c> by the enclosing member; naming the value as data (a list, an argument, an assignment) is
/// plumbing, not a branch. <see cref="Allowed"/> lists the references that stay; ANT1010 reports a row that no longer matches,
/// so the list only shrinks. ANT1011: Antiphon.Server.Core and Antiphon.Server.Runners compile no Codex* or RunnerCodex*
/// file and reference neither Codex project (slice 13b moved that code to src/Antiphon.Server.Codex).
/// Exempt, both kinds: files whose name starts with Codex or RunnerCodex, IAgentKindIntegration.cs, the registry
/// AgentKindIntegrations.cs, server/Composition/ and the runner wire boundary (HerdrBoundaryAnalyzer.WireBoundaryFiles and
/// PhoneHome*RunnerClient.cs). Branches only: <see cref="BranchExemptFiles"/>.
/// Replaces the source scan of CodexBoundaryGuardTests and codex-boundary-allowlist.txt.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class CodexBoundaryAnalyzer : DiagnosticAnalyzer
{
    public const string ReferenceId = "ANT1009";
    public const string StaleRowId = "ANT1010";
    public const string ProjectId = "ANT1011";
    public const string BranchName = "AgentKind.Codex";
    private const string AgentKindType = "Antiphon.Server.Domain.Enums.AgentKind";
    private const string RunnerClientDirectory = "server/Infrastructure/Agents/SessionRunner/";

    public static readonly ImmutableHashSet<string> CodexTypes = ImmutableHashSet.Create(StringComparer.Ordinal,
        // Launch composition and account bootstrap.
        "CodexLaunchArgs", "CodexAccountBootstrap",
        // CLI-version evidence.
        "CodexCliObservation", "CodexCliProbeDescriptor",
        // Protocol adapters and the submit/startup machinery behind them.
        "RunnerCodexAdapter", "CodexAdapter", "CodexSubmitConfirmation", "CodexSubmitOptions",
        "CodexStartupCaptureStore", "CodexStartupReadiness", "CodexReadyWait", "CodexReadyTracker",
        // Screen detectors (Antiphon.Agents.Pty CodexDetectors.cs) and pointer composer evidence.
        "CodexWorkingIndicator", "CodexMcpBoot", "CodexOutputText", "CodexDoneDetector",
        "CodexTurnScreenTracker", "CodexTrustPromptDetector", "CodexPointerComposerEvidence",
        // Slice 10's moved Codex code: delivery evidence and the usage panel.
        "CodexDeliveryEvidence", "CodexUsagePanel",
        // Slice 11's moved Codex code: the model ladder and its CLI floors.
        "CodexModelLadder",
        // Slice 13b: the integrations and their registration, in src/Antiphon.Server.Codex; only the composition root names them.
        "CodexAgentKindIntegration", "CodexRunnerAgentKindIntegration", "CodexAgentKindRegistration");

    /// <summary>Exempt from both kinds of reference besides the Codex-named files.</summary>
    public static readonly ImmutableArray<string> ExemptFiles = ImmutableArray.Create(
        "server/Application/Interfaces/IAgentKindIntegration.cs",
        "server/Application/Core/AgentKindIntegrations.cs");

    /// <summary>
    /// Files whose <c>AgentKind.Codex</c> branches are pure data or plumbing, not Codex behaviour. Keep this list short: a file
    /// with any behaviour belongs in <see cref="Allowed"/> instead.
    /// </summary>
    public static readonly ImmutableArray<(string Path, string Reason)> BranchExemptFiles = ImmutableArray.Create(
        ("server/Application/Core/ProviderContractCatalog.cs", "catalog data: the per-kind provider contract table"),
        ("server/Application/Core/OrchestratorWorkspaceLayout.cs", "kind-to-CLI enum map for workspace file names"),
        ("server/Application/Services/HerdrAgentKindMap.cs", "kind-to-Herdr-kind enum map at the Herdr boundary"),
        ("server/Application/Services/AgentTuiMetrics.cs", "display: the metric label for a kind"),
        ("server/Application/Services/ProviderCapacityNotice.cs", "display: the provider name in a capacity notice"),
        ("server/Application/Review/ReviewTraceProviders.cs", "catalog data: the kind-to-model-vendor map for trace display"));

    /// <summary>
    /// Allow-list groups: A adapter creation, B launch composition and provider-endpoint projection, C model ladder, D admission
    /// and capability, E runner sign-in preflight and credential custody, F delivery evidence, G Herdr transcript format,
    /// H usage parsing, I CLI-version display, L specialist seats and routing (all covered by the interface; the rows below say
    /// why they stay); J Codex settings and K workspace are later slices.
    /// </summary>
    public static readonly ImmutableArray<string> Groups = ImmutableArray.Create("A", "B", "C", "D", "E", "F", "G", "H", "I", "J", "K", "L");

    /// <summary>
    /// References that stay, as (group and operation, path, name). A new reference outside the exempt files needs
    /// IAgentKindIntegration instead; do not add a row to make it pass.
    /// </summary>
    public static readonly ImmutableArray<(string Group, string Path, string Name)> Allowed = ImmutableArray.Create(
        // GitHub #157: a completion seat uses its configured kind to select the credential overlay's CLI profile.
        ("B delegation-completion-credential-overlay", "server/Application/Review/Decisions/DelegationCompletionModel.cs", "AgentKind.Codex@CompleteAsync"),
        // GitHub #157: a reviewer seat uses its resolved kind to select the credential overlay's CLI profile.
        ("B delegation-review-credential-overlay", "server/Application/Review/DelegationReviewAgentRunner.cs", "AgentKind.Codex@BuildCreateRequest"),
        // F: the composerless-recovery filter is an EF Core query translated to SQL: the kinds with their own composer reader
        // (Claude, Codex) must stay constants in the expression tree, so moving the Codex term behind the integration would
        // change the generated SQL.
        ("F delivery-composerless-recovery", "server/Infrastructure/Data/SessionMessageQueueStore.Queue.cs", "AgentKind.Codex@ComposerlessUnknownAttempts"),
        // GitHub review pickup (docs/superpowers/plans/2026-12-17-card-0000-github-review-issue-pickup-plan.md): the pickup
        // runs only Codex or Claude, by its own setting. The validator admits just those two kinds, and the verdict call picks
        // the provider, request dialect and default URL from the kind. Moving both behind IAgentKindIntegration (a review-API
        // member) is the pickup work's follow-up (2026-12-17).
        ("D pickup-agent-kind-admission", "server/Application/Settings/OrchestratorSettingsValidator.cs", "AgentKind.Codex@Validate"),
        ("B pickup-review-api-endpoint", "server/Application/Services/GitHubReviewWorker.cs", "AgentKind.Codex@Resolve"));

    /// <summary>The projects that hold no Codex integration code (slice 13b).</summary>
    private static readonly ImmutableArray<string> CodexFreeProjects = ImmutableArray.Create("Antiphon.Server.Core", "Antiphon.Server.Runners");
    private static readonly ImmutableArray<string> CodexProjects = ImmutableArray.Create("Antiphon.Server.Codex", "Antiphon.Agents.Pty.Codex");

    private static readonly DiagnosticDescriptor Reference = new(
        ReferenceId,
        "Codex named outside the Codex boundary",
        "{0} in {1}: non-Codex server code reaches Codex behaviour through IAgentKindIntegration",
        "Antiphon.Boundaries",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "docs/agent-kinds.md \"Codex boundary\". Add or use an IAgentKindIntegration member; do not add an allow-list row.");

    private static readonly DiagnosticDescriptor StaleRow = new(
        StaleRowId,
        "Stale Codex boundary allow-list row",
        "{0} no longer holds {1}; delete its row from CodexBoundaryAnalyzer.Allowed",
        "Antiphon.Boundaries",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        customTags: WellKnownDiagnosticTags.CompilationEnd);

    private static readonly DiagnosticDescriptor CodexInProject = new(
        ProjectId,
        "Codex integration code outside Antiphon.Server.Codex",
        "{0} {1}; Codex integration code belongs in src/Antiphon.Server.Codex",
        "Antiphon.Boundaries",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        customTags: WellKnownDiagnosticTags.CompilationEnd);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        ImmutableArray.Create(Reference, StaleRow, CodexInProject);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            var compilation = start.Compilation;
            if (!RepositoryScope.IsServer(compilation)) return;
            if (CodexFreeProjects.Contains(compilation.AssemblyName ?? ""))
                start.RegisterCompilationEndAction(CheckCodexFree);
            var agentKind = compilation.GetTypeByMetadataName(AgentKindType);
            var codex = agentKind?.GetMembers("Codex").OfType<IFieldSymbol>().FirstOrDefault();
            var allowed = new AllowListUse(Allowed);
            var aliases = AliasNames.Collect(compilation, start.CancellationToken);
            start.RegisterSemanticModelAction(model => Scan(model, codex, aliases, allowed));
            start.RegisterCompilationEndAction(end => allowed.ReportStale(end, StaleRow));
        });
    }

    public static bool IsExempt(string path)
    {
        var slash = path.LastIndexOf('/');
        var name = path.Substring(slash + 1);
        return name.StartsWith("Codex", StringComparison.Ordinal)
            || name.StartsWith("RunnerCodex", StringComparison.Ordinal)
            || ExemptFiles.Contains(path)
            || path.StartsWith("server/Composition/", StringComparison.Ordinal)
            || HerdrBoundaryAnalyzer.WireBoundaryFiles.Contains(path)
            || (path.StartsWith(RunnerClientDirectory, StringComparison.Ordinal) && slash == RunnerClientDirectory.Length - 1
                && name.StartsWith("PhoneHome", StringComparison.Ordinal) && name.EndsWith("RunnerClient.cs", StringComparison.Ordinal));
    }

    private static void Scan(SemanticModelAnalysisContext context, IFieldSymbol? codex, HashSet<string> aliases, AllowListUse allowed)
    {
        var tree = context.SemanticModel.SyntaxTree;
        var path = RepositoryPath.Display(tree.FilePath);
        if (IsExempt(path)) return;
        var branches = codex is not null && !BranchExemptFiles.Any(file => file.Path == path);
        var model = context.SemanticModel;
        foreach (var token in tree.GetRoot(context.CancellationToken).DescendantTokens())
        {
            if (!token.IsKind(SyntaxKind.IdentifierToken) || token.Parent is not SimpleNameSyntax name) continue;
            var text = token.ValueText;
            string? guarded = null;
            if (CodexTypes.Contains(text) || aliases.Contains(text))
            {
                var symbol = Bound(model, name, context);
                if (symbol is IAliasSymbol alias) symbol = alias.Target;
                guarded = symbol?.OriginalDefinition switch
                {
                    INamedTypeSymbol type when CodexTypes.Contains(type.Name) => type.Name,
                    _ => null,
                };
            }
            else if (branches && text == "Codex")
            {
                // AgentKind.Codex, qualified or not, or Codex through a using static; the outermost name is the value.
                SyntaxNode value = name;
                if (name.Parent is MemberAccessExpressionSyntax access && access.Name == name) value = access;
                else if (name.Parent is QualifiedNameSyntax qualified && qualified.Right == name) value = qualified;
                if (IsBranch(value) && SymbolEqualityComparer.Default.Equals(Bound(model, name, context), codex))
                    guarded = BranchName + "@" + EnclosingMember(value);
            }

            if (guarded is null || allowed.Allows(path, guarded)) continue;
            var what = guarded.StartsWith(BranchName + "@", StringComparison.Ordinal)
                ? "a branch on AgentKind.Codex (" + guarded + ")"
                : guarded;
            context.ReportDiagnostic(Diagnostic.Create(Reference, token.GetLocation(), what, path));
        }
    }

    private static ISymbol? Bound(SemanticModel model, SimpleNameSyntax name, SemanticModelAnalysisContext context)
    {
        var info = model.GetSymbolInfo(name, context.CancellationToken);
        return info.Symbol ?? info.CandidateSymbols.FirstOrDefault();
    }

    /// <summary>A comparison operand (<c>==</c>, <c>!=</c>, <c>is</c>), a constant or type pattern, or a <c>case</c> label.</summary>
    private static bool IsBranch(SyntaxNode value)
    {
        var node = value;
        while (node.Parent is ParenthesizedExpressionSyntax) node = node.Parent;
        return node.Parent switch
        {
            BinaryExpressionSyntax binary => binary.IsKind(SyntaxKind.EqualsExpression) || binary.IsKind(SyntaxKind.NotEqualsExpression)
                || binary.IsKind(SyntaxKind.IsExpression),
            ConstantPatternSyntax or TypePatternSyntax or CaseSwitchLabelSyntax => true,
            _ => false,
        };
    }

    /// <summary>The enclosing method, property, field, constructor or other member; the type for none.</summary>
    private static string EnclosingMember(SyntaxNode node)
    {
        foreach (var ancestor in node.Ancestors())
        {
            switch (ancestor)
            {
                case MethodDeclarationSyntax method: return method.Identifier.ValueText;
                case PropertyDeclarationSyntax property: return property.Identifier.ValueText;
                case ConstructorDeclarationSyntax constructor: return constructor.Identifier.ValueText + ".ctor";
                case FieldDeclarationSyntax field: return field.Declaration.Variables[0].Identifier.ValueText;
                case IndexerDeclarationSyntax: return "this[]";
                case OperatorDeclarationSyntax op: return "operator" + op.OperatorToken.ValueText;
                case ConversionOperatorDeclarationSyntax: return "operator-conversion";
                case EventDeclarationSyntax evt: return evt.Identifier.ValueText;
                case BaseTypeDeclarationSyntax type: return type.Identifier.ValueText;
            }
        }

        return "<global>";
    }

    private static void CheckCodexFree(CompilationAnalysisContext context)
    {
        var project = context.Compilation.AssemblyName;
        foreach (var tree in context.Compilation.SyntaxTrees)
        {
            var path = RepositoryPath.Display(tree.FilePath);
            var name = path.Substring(path.LastIndexOf('/') + 1);
            if (!name.StartsWith("Codex", StringComparison.Ordinal) && !name.StartsWith("RunnerCodex", StringComparison.Ordinal)) continue;
            context.ReportDiagnostic(Diagnostic.Create(CodexInProject, Location.Create(tree, new Microsoft.CodeAnalysis.Text.TextSpan(0, 0)),
                path, "compiles in " + project));
        }

        foreach (var reference in context.Compilation.ReferencedAssemblyNames)
        {
            if (CodexProjects.Contains(reference.Name))
                context.ReportDiagnostic(Diagnostic.Create(CodexInProject, Location.None, project, "references " + reference.Name));
        }
    }
}
