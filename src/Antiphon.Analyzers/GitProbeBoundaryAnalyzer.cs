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
/// ANT1001: the cached git probe is used only where workspace discovery happens. The protected symbols are
/// <c>GitRepositoryProbeCache</c> and every member of it, the <c>GitWorkspaceService</c>/<c>IGitWorkspace</c> discovery
/// entry points, and <c>IWorktreeManager.ScanDelegateWorktreesAsync</c> with its <c>WorktreeManager</c> implementation.
/// In every project that runs the analyzer, a name that binds to one of them, also through an alias, a <c>using static</c>
/// or a Unicode escape, is reported unless its file and method are a discovery site below. Generated code and the
/// migrations are checked like any other file.
/// ANT1002: Antiphon.Server.Git (src/Antiphon.Server.GitOperations), which compiles the cache, is missing a protected
/// type or member, so the boundary would check nothing.
/// Replaces the checkout scan of GitRepositoryProbeBoundaryTests, which compiled the server a second time in the test run.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class GitProbeBoundaryAnalyzer : DiagnosticAnalyzer
{
    public const string ProbeOutsideDiscoveryId = "ANT1001";
    public const string BoundaryTypeMissingId = "ANT1002";

    /// <summary>The assembly that compiles the cache and the implementations; it must see every protected symbol.</summary>
    public const string AnchorAssembly = "Antiphon.Server.Git";

    private const string CacheType = "Antiphon.Server.Application.Services.GitRepositoryProbeCache";
    private const string WorkspaceType = "Antiphon.Server.Application.Services.GitWorkspaceService";
    private const string WorkspaceContract = "Antiphon.Server.Application.Interfaces.IGitWorkspace";
    private const string WorktreeType = "Antiphon.Server.Infrastructure.Git.WorktreeManager";
    private const string WorktreeContract = "Antiphon.Server.Application.Interfaces.IWorktreeManager";
    private const string WorktreeScan = "ScanDelegateWorktreesAsync";

    private static readonly string[] WorkspaceEntries =
        ["DiscoverGitRepositoryAsync", "DiscoverGitRootAsync", "DiscoverWorkspaceGitInfoAsync", "ProbeDiscoveryAsync"];

    /// <summary>Stands for code outside any method in <see cref="DiscoverySites"/>.</summary>
    internal const string NoMethod = "";

    /// <summary>
    /// Files (from the repository root; a file matches by path suffix, so linked files count wherever they compile) allowed
    /// to name a protected symbol, with the methods allowed to in each. A null method list allows the whole file.
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, string[]?> DiscoverySites = new Dictionary<string, string[]?>(StringComparer.Ordinal)
    {
        ["server/Application/Interfaces/IGitWorkspace.cs"] = null,
        ["server/Application/Interfaces/IWorktreeManager.cs"] = null,
        ["server/Application/Services/AgentFilesService.cs"] =
            ["ProbeProgressAsync", "GetFilesAsync", "GetCommitsAsync", "GetTreeAsync", "PreviewIgnoreAsync", "GetContentAsync", "GetDiffAsync"],
        ["server/Application/Services/DelegateCheckProbe.cs"] = ["GatherGitAsync"],
        ["server/Application/Services/GitRepositoryProbeCache.cs"] = null,
        ["server/Application/Services/GitWorkspaceService.Discovery.cs"] = null,
        ["server/Application/Services/ProjectSetupService.cs"] = ["GitRepositoryCheckAsync"],
        ["server/Application/Services/WorkspaceInfoService.cs"] = ["ComputeWorkspaceAsync"],
        ["server/Application/Services/WorktreeHealthService.cs"] = ["SweepAsync"],
        ["server/Infrastructure/ExternalChanges/ChangeDetectionService.cs"] =
            [NoMethod, "DetectExternalChangesForWorkflowAsync", "RunGitCommandAsync"],
        ["server/Infrastructure/Git/OrchestratorWorkspaceFactGatherer.cs"] = [NoMethod, "GetGitToplevelAsync"],
        ["server/Infrastructure/Git/WorktreeManager.Discovery.cs"] = null,
    };

    private static readonly DiagnosticDescriptor ProbeOutsideDiscovery = new(
        ProbeOutsideDiscoveryId,
        "Cached git probe outside discovery",
        "{0} is named in {1}:{2}, which is not a git discovery site",
        "Antiphon.Boundaries",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "The git probe cache and the discovery entry points that fill it are used only at the discovery sites " +
            "listed in GitProbeBoundaryAnalyzer.DiscoverySites. Call a discovery site instead, or add the new site there.");

    private static readonly DiagnosticDescriptor BoundaryTypeMissing = new(
        BoundaryTypeMissingId,
        "Git probe boundary type not found",
        "The git probe boundary cannot find {0} in Antiphon.Server.Git; update GitProbeBoundaryAnalyzer with its new name or place",
        "Antiphon.Boundaries",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        customTags: WellKnownDiagnosticTags.CompilationEnd);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        ImmutableArray.Create(ProbeOutsideDiscovery, BoundaryTypeMissing);

    public override void Initialize(AnalysisContext context)
    {
        // Migration designers carry <auto-generated>, and the boundary covers them.
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.Analyze | GeneratedCodeAnalysisFlags.ReportDiagnostics);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(Start);
    }

    private static void Start(CompilationStartAnalysisContext context)
    {
        var compilation = context.Compilation;
        var anchor = string.Equals(compilation.AssemblyName, AnchorAssembly, StringComparison.Ordinal);
        var missing = new List<string>();
        INamedTypeSymbol? Find(string name)
        {
            var type = compilation.GetTypeByMetadataName(name);
            if (type is null) missing.Add(name);
            return type;
        }

        // A project sees the symbols its references and sources declare; it checks the ones it can name.
        var cache = Find(CacheType);
        var workspace = Find(WorkspaceType);
        var workspaceContract = Find(WorkspaceContract);
        var worktree = Find(WorktreeType);
        var worktreeContract = Find(WorktreeContract);
        var symbols = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        if (cache is not null)
        {
            symbols.Add(cache);
            symbols.UnionWith(cache.GetMembers().Where(member => member.CanBeReferencedByName));
        }
        foreach (var entry in WorkspaceEntries)
        {
            if (workspace is not null)
            {
                var overloads = workspace.GetMembers(entry);
                if (overloads.IsEmpty) missing.Add(WorkspaceType + "." + entry);
                symbols.UnionWith(overloads);
            }
            if (workspaceContract is not null) symbols.UnionWith(workspaceContract.GetMembers(entry));
        }
        if (worktreeContract is not null)
        {
            var scan = worktreeContract.GetMembers(WorktreeScan).FirstOrDefault();
            if (scan is null) missing.Add(WorktreeContract + "." + WorktreeScan);
            else
            {
                symbols.Add(scan);
                if (worktree?.FindImplementationForInterfaceMember(scan) is { } implementation) symbols.Add(implementation);
                else if (worktree is not null) missing.Add(WorktreeType + "." + WorktreeScan);
            }
        }

        if (anchor && missing.Count > 0)
        {
            context.RegisterCompilationEndAction(end =>
            {
                foreach (var name in missing) end.ReportDiagnostic(Diagnostic.Create(BoundaryTypeMissing, Location.None, name));
            });
        }
        if (symbols.Count == 0) return;

        var names = new HashSet<string>(symbols.Select(symbol => symbol.Name), StringComparer.Ordinal);
        // An alias may give a protected type a new spelling anywhere in the project (global using).
        foreach (var tree in compilation.SyntaxTrees)
        {
            var root = tree.GetRoot(context.CancellationToken);
            foreach (var directive in root.DescendantNodes(node => node is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax)
                         .OfType<UsingDirectiveSyntax>())
            {
                if (directive.Alias is { } alias) names.Add(alias.Name.Identifier.ValueText);
            }
        }

        context.RegisterSemanticModelAction(model => Scan(model, names, symbols));
    }

    private static void Scan(SemanticModelAnalysisContext context, HashSet<string> names, HashSet<ISymbol> symbols)
    {
        string? path = null;
        foreach (var token in context.SemanticModel.SyntaxTree.GetRoot(context.CancellationToken).DescendantTokens())
        {
            if (!token.IsKind(SyntaxKind.IdentifierToken) || !names.Contains(token.ValueText) || token.Parent is not SimpleNameSyntax name)
                continue;
            var symbol = context.SemanticModel.GetSymbolInfo(name, context.CancellationToken).Symbol;
            if (symbol is IAliasSymbol alias) symbol = alias.Target;
            if (symbol is null || !symbols.Contains(symbol.OriginalDefinition)) continue;

            path ??= DisplayPath(name.SyntaxTree.FilePath);
            var method = name.FirstAncestorOrSelf<MethodDeclarationSyntax>()?.Identifier.ValueText;
            if (IsDiscoverySite(path, method)) continue;
            context.ReportDiagnostic(Diagnostic.Create(ProbeOutsideDiscovery, name.GetLocation(), symbol.Name, path, method ?? "(no method)"));
        }
    }

    internal static bool IsDiscoverySite(string path, string? method) =>
        DiscoverySites.TryGetValue(path, out var methods) && (methods is null || methods.Contains(method ?? NoMethod, StringComparer.Ordinal));

    /// <summary>The path from the last <c>server/</c> folder on (a discovery-site key), or the whole path.</summary>
    internal static string DisplayPath(string file)
    {
        var normal = file.Replace('\\', '/');
        var at = normal.LastIndexOf("/server/", StringComparison.Ordinal);
        return at >= 0 ? normal.Substring(at + 1) : normal;
    }
}
