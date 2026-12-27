using System;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Antiphon.Analyzers;

/// <summary>
/// CARD-0352 S1: the next specialist cannot be forgotten at one of fifty <c>AgentTaskRole.Check</c> comparison sites.
/// Check-specific semantics (creating a Check row, classifying a Check report, the Check reporting contract, the V1
/// standing-specialist seats) stay in the files <see cref="Allowed"/> lists; everything else asks
/// <c>AgentTaskRoles</c> (IsSpecialist and friends). ANT1028 reports a name in a server project that binds to the enum
/// member <c>AgentTaskRole.Check</c> outside those files; ANT1029 reports a row whose file the project compiles but no
/// longer names it, so the list only shrinks. Names bind, so comments, strings, documentation and another type's Check
/// member do not count, and <c>using static</c> does not hide one. Replaces the server/ text scan of
/// SpecialistRoleContractTests, which also covers the Antiphon.Server.* projects now.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class SpecialistRoleAnalyzer : DiagnosticAnalyzer
{
    public const string CheckReferenceId = "ANT1028";
    public const string StaleRowId = "ANT1029";

    private const string RoleType = "Antiphon.Server.Domain.Enums.AgentTaskRole";
    private const string Member = "AgentTaskRole.Check";

    /// <summary>
    /// The files that own Check-only semantics. AgentTaskCheckService (which names the member only in documentation) and
    /// StandingSpecialistSeatPolicy (which forwards) were rows of the former scan's list and name no reference. CARD-0415: the V1 standing-specialist subsystem is Check-only by schema;
    /// StandingSpecialistSeats (Core, so the Herdr placement lock can ask it) owns that fact as typed predicates and a
    /// role constant.
    /// </summary>
    public static readonly ImmutableArray<(string Group, string Path, string Name)> Allowed = ImmutableArray.Create(
        ("enum", "server/Domain/Enums/AgentTaskEnums.cs", Member),
        ("check", "server/Application/Services/AgentTaskReplyService.cs", Member),
        ("check", "server/Application/Services/DelegationReportFormatter.cs", Member),
        ("check", "server/Application/Services/CheckInterpreterProvisioner.cs", Member),
        ("seats", "server/Application/Core/StandingSpecialistSeats.cs", Member));

    private static readonly DiagnosticDescriptor CheckReference = new(
        CheckReferenceId,
        "AgentTaskRole.Check outside its owners",
        "{0} names AgentTaskRole.Check; ask AgentTaskRoles (IsSpecialist and friends) so the next specialist is not forgotten here",
        "Antiphon.Boundaries",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "CARD-0352 S1. Check-only semantics live in the files SpecialistRoleAnalyzer.Allowed lists.");

    private static readonly DiagnosticDescriptor StaleRow = new(
        StaleRowId,
        "Stale specialist-role allow-list row",
        "{0} no longer names {1}; delete its row from SpecialistRoleAnalyzer.Allowed",
        "Antiphon.Boundaries",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        customTags: WellKnownDiagnosticTags.CompilationEnd);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = ImmutableArray.Create(CheckReference, StaleRow);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            if (!RepositoryScope.IsServer(start.Compilation)) return;
            var check = start.Compilation.GetTypeByMetadataName(RoleType)?.GetMembers("Check").OfType<IFieldSymbol>().FirstOrDefault();
            if (check is null) return;
            var allowed = new AllowListUse(Allowed, RepositoryPath.Relative);
            start.RegisterSemanticModelAction(model => Scan(model, check, allowed));
            start.RegisterCompilationEndAction(end => allowed.ReportStale(end, StaleRow));
        });
    }

    private static void Scan(SemanticModelAnalysisContext context, IFieldSymbol check, AllowListUse allowed)
    {
        var tree = context.SemanticModel.SyntaxTree;
        var path = RepositoryPath.Relative(tree.FilePath);
        foreach (var token in tree.GetRoot(context.CancellationToken).DescendantTokens())
        {
            if (!token.IsKind(SyntaxKind.IdentifierToken) || token.ValueText != "Check" || token.Parent is not SimpleNameSyntax name) continue;
            var symbol = context.SemanticModel.GetSymbolInfo(name, context.CancellationToken).Symbol;
            if (!SymbolEqualityComparer.Default.Equals(symbol?.OriginalDefinition, check)) continue;
            if (!allowed.Allows(path, Member))
                context.ReportDiagnostic(Diagnostic.Create(CheckReference, token.GetLocation(), path));
        }
    }
}
