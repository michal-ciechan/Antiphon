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
/// CARD-0244 and CARD-0475: hand-built dispatcher and reply harnesses go through DelegationTestServices, so the next
/// clone cannot skip it the way CARD-0299's boot-wedge leftover did. ANT1030 reports, in a tests/ source:
/// <list type="bullet">
/// <item>A: <c>AddScoped&lt;DelegationWorktreeService&gt;</c> (use AddDelegationWorktreeGraph; TryAddScoped is the helper's).</item>
/// <item>B: <c>AddScoped&lt;AgentTaskDispatcher&gt;</c> in a file that neither calls <c>AddDelegationWorktreeGraph(</c> nor
/// constructs a recognized graph owner (<c>new LandingSafetyHarness</c>, <c>new LandingProtocolHarness</c>).</item>
/// <item>C: <c>AddSingleton&lt;AgentTaskReplyService&gt;</c> in a file that names none of AddDelegationWorktreeGraph,
/// AddGitWorkspaceService or BridgeQueueHarness.</item>
/// <item>D: <c>AddSingleton&lt;GitWorkspaceService&gt;</c> outside DelegationTestServices.cs and its pin,
/// DelegationTestServicesTests.cs.</item>
/// </list>
/// The rules read syntax, so comments, strings and a type-only mention (typeof) neither register nor own the graph.
/// Replaces the text scans of DelegationHarnessCensusTests, which read only Antiphon.Tests and Antiphon.Tests.Support;
/// the projects split from them and the probes are covered now. A file in <see cref="ExemptFiles"/> is not checked;
/// ANT1036 reports one that no longer breaks a rule, so the list only shrinks.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class DelegationHarnessAnalyzer : DiagnosticAnalyzer
{
    public const string HandBuiltHarnessId = "ANT1030";
    public const string StaleExemptionId = "ANT1036";

    /// <summary>
    /// Reviewed hand-built graphs. Do not add rows for new harnesses: call AddDelegationWorktreeGraph.
    /// <para>The CARD-0418 crash probe is a child process the ChannelOutboundRecovery and ChannelOutboundUnifiedTransport
    /// tests start and kill mid-dispatch. It builds the narrowest graph its one dispatcher tick needs, against refusing
    /// sinks, from the server project and two linked Tests.Support files; DelegationTestServices would bring the landing
    /// graph and Tests.Support types (TestRemovalEvidence) into it. It sat outside the former census's two projects, so
    /// the first build with the analyzer found it (2026-12-27).</para>
    /// </summary>
    public static readonly ImmutableArray<(string Path, string Reason)> ExemptFiles = ImmutableArray.Create(
        ("tests/Antiphon.ChannelOutbound.Probe/Program.cs",
            "CARD-0418 crash probe: a minimal graph for one dispatcher tick in a child process the recovery tests kill"));

    /// <summary>The files that may register GitWorkspaceService directly: the helper and the test that pins it.</summary>
    public static readonly ImmutableHashSet<string> GitWorkspaceOwners = ImmutableHashSet.Create(StringComparer.Ordinal,
        "DelegationTestServices.cs", "DelegationTestServicesTests.cs");

    private static readonly DiagnosticDescriptor HandBuiltHarness = new(
        HandBuiltHarnessId,
        "Hand-built delegation harness",
        "{0}: {1}",
        "Antiphon.Tests",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "CARD-0244/CARD-0475. Build dispatcher and reply harnesses with DelegationTestServices (AddDelegationWorktreeGraph).");

    private static readonly DiagnosticDescriptor StaleExemption = new(
        StaleExemptionId,
        "Stale delegation harness exemption",
        "{0} no longer hand-builds the delegation graph; delete its row from DelegationHarnessAnalyzer.ExemptFiles",
        "Antiphon.Tests",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = ImmutableArray.Create(HandBuiltHarness, StaleExemption);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterSyntaxTreeAction(Check);
    }

    private static void Check(SyntaxTreeAnalysisContext context)
    {
        var path = RepositoryPath.UnderTests(context.Tree.FilePath);
        if (path is null) return;
        var breaks = Find(context.Tree.GetRoot(context.CancellationToken), path).ToArray();
        if (ExemptFiles.Any(row => row.Path == path))
        {
            if (breaks.Length == 0)
                context.ReportDiagnostic(Diagnostic.Create(StaleExemption, Location.Create(context.Tree, new Microsoft.CodeAnalysis.Text.TextSpan(0, 0)), path));
            return;
        }

        foreach (var (location, message) in breaks)
            context.ReportDiagnostic(Diagnostic.Create(HandBuiltHarness, location, path, message));
    }

    /// <summary>The rule breaks in one source: where, and what to do instead.</summary>
    public static IEnumerable<(Location Location, string Message)> Find(SyntaxNode root, string path)
    {
        var invocations = root.DescendantNodes().OfType<InvocationExpressionSyntax>().ToArray();
        var registrations = invocations.Select(call => (Call: call, Method: MethodName(call), Type: SingleTypeArgument(call)))
            .Where(item => item.Type is not null).ToArray();
        var graphCall = invocations.Any(call => MethodName(call)?.Identifier.ValueText == "AddDelegationWorktreeGraph");
        var ownerBuilt = root.DescendantNodes().OfType<ObjectCreationExpressionSyntax>()
            .Any(creation => LastIdentifier(creation.Type) is "LandingSafetyHarness" or "LandingProtocolHarness");
        var names = new HashSet<string>(root.DescendantTokens().Where(token => token.IsKind(SyntaxKind.IdentifierToken)).Select(token => token.ValueText),
            StringComparer.Ordinal);
        var file = path.Substring(path.LastIndexOf('/') + 1);

        foreach (var (_, method, type) in registrations)
        {
            var at = method!.GetLocation();
            switch (method.Identifier.ValueText, type)
            {
                case ("AddScoped", "DelegationWorktreeService"):
                    yield return (at, "AddScoped<DelegationWorktreeService> hand-builds the worktree graph; call AddDelegationWorktreeGraph");
                    break;
                case ("AddScoped", "AgentTaskDispatcher") when !graphCall && !ownerBuilt:
                    yield return (at, "AddScoped<AgentTaskDispatcher> needs AddDelegationWorktreeGraph( or a constructed LandingSafetyHarness or LandingProtocolHarness in this file");
                    break;
                case ("AddSingleton", "AgentTaskReplyService") when !names.Contains("AddDelegationWorktreeGraph")
                        && !names.Contains("AddGitWorkspaceService") && !names.Contains("BridgeQueueHarness"):
                    yield return (at, "AddSingleton<AgentTaskReplyService> needs AddDelegationWorktreeGraph, AddGitWorkspaceService or BridgeQueueHarness in this file");
                    break;
                case ("AddSingleton", "GitWorkspaceService") when !GitWorkspaceOwners.Contains(file):
                    yield return (at, "AddSingleton<GitWorkspaceService> belongs only in DelegationTestServices.cs and DelegationTestServicesTests.cs; call AddGitWorkspaceService");
                    break;
            }
        }
    }

    private static SimpleNameSyntax? MethodName(InvocationExpressionSyntax call) => call.Expression switch
    {
        MemberAccessExpressionSyntax member => member.Name,
        MemberBindingExpressionSyntax binding => binding.Name,
        SimpleNameSyntax name => name,
        _ => null,
    };

    private static string? SingleTypeArgument(InvocationExpressionSyntax call) =>
        MethodName(call) is GenericNameSyntax { TypeArgumentList.Arguments.Count: 1 } generic
            ? LastIdentifier(generic.TypeArgumentList.Arguments[0])
            : null;

    private static string? LastIdentifier(TypeSyntax type) => type switch
    {
        QualifiedNameSyntax qualified => qualified.Right.Identifier.ValueText,
        AliasQualifiedNameSyntax alias => alias.Name.Identifier.ValueText,
        SimpleNameSyntax simple => simple.Identifier.ValueText,
        _ => null,
    };
}
