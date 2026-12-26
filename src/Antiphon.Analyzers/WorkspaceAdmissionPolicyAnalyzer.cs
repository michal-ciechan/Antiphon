using System;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Antiphon.Analyzers;

/// <summary>
/// Workspace admission waits for a PostgreSQL lock. Only an HTTP handler, which can offer a safe retry, may select the bounded
/// <c>WorkspaceAdmissionWaitPolicy.Interactive</c> wait; every other caller takes the <c>Background</c> default.
/// ANT1005: <c>Interactive</c> is named under server/Api/Endpoints/ only. Comparing a policy with it, or matching it in a
/// pattern, reads it and is allowed anywhere. Names bind, so an alias or a using static is seen through.
/// ANT1006: an admission entry point's policy parameter defaults to <c>Background</c>, in the journal, its interface and
/// WorkspaceUseAdmission (<see cref="EntryPointFiles"/>); a helper elsewhere that shares a name passes its caller's policy on.
/// Replaces WorkspaceAdmissionPolicyGuardTests, which read every server source at test time.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class WorkspaceAdmissionPolicyAnalyzer : DiagnosticAnalyzer
{
    public const string InteractiveOutsideHandlerId = "ANT1005";
    public const string EntryPointDefaultId = "ANT1006";
    public const string PolicyType = "Antiphon.Server.Application.Interfaces.WorkspaceAdmissionWaitPolicy";

    /// <summary>The methods that admit a workspace use; each takes the policy as an optional parameter.</summary>
    internal static readonly ImmutableHashSet<string> EntryPoints = ImmutableHashSet.Create(StringComparer.Ordinal,
        "TryAdmitConsumerAsync", "TryClaimRetirementAsync", "RequireConsumerAsync", "FenceCompletedAsync", "MeasureAdmissionLock",
        "AdmitWorkspaceAsync", "AcquireAsync");

    /// <summary>The files that declare the entry points.</summary>
    public static readonly ImmutableArray<string> EntryPointFiles = ImmutableArray.Create(
        "server/Infrastructure/Data/WorkspaceReservationJournal.cs",
        "server/Application/Interfaces/IWorkspaceReservationJournal.cs",
        "server/Application/Services/WorkspaceUseAdmission.cs");

    private static readonly DiagnosticDescriptor InteractiveOutsideHandler = new(
        InteractiveOutsideHandlerId,
        "Interactive workspace admission outside an HTTP handler",
        "WorkspaceAdmissionWaitPolicy.Interactive is selected in {0}; only HTTP handlers (server/Api/Endpoints/) may select it",
        "Antiphon.Data",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "A background caller that selects the interactive wait gives up on the admission lock instead of waiting " +
            "for it. Pass no policy and take the Background default.");

    private static readonly DiagnosticDescriptor EntryPointDefault = new(
        EntryPointDefaultId,
        "Workspace admission entry point without the Background default",
        "{0} parameter {1} must default to WorkspaceAdmissionWaitPolicy.Background",
        "Antiphon.Data",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Callers that pass no policy are background callers; the default keeps them waiting for the lock.");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        ImmutableArray.Create(InteractiveOutsideHandler, EntryPointDefault);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            if (!RepositoryScope.IsServer(start.Compilation)) return;
            var policy = start.Compilation.GetTypeByMetadataName(PolicyType);
            if (policy is null) return;
            var interactive = policy.GetMembers("Interactive").OfType<IFieldSymbol>().FirstOrDefault();
            var background = policy.GetMembers("Background").OfType<IFieldSymbol>().FirstOrDefault();
            if (interactive is not null)
                start.RegisterOperationAction(operation => Selected(operation, interactive), OperationKind.FieldReference);
            if (background is not null)
                start.RegisterSymbolAction(symbol => Defaulted(symbol, policy, background), SymbolKind.Method);
        });
    }

    private static void Selected(OperationAnalysisContext context, IFieldSymbol interactive)
    {
        var reference = (IFieldReferenceOperation)context.Operation;
        if (!SymbolEqualityComparer.Default.Equals(reference.Field, interactive)) return;
        if (Reads(reference)) return;
        var path = RepositoryPath.Display(reference.Syntax.SyntaxTree.FilePath);
        if (path.StartsWith("server/Api/Endpoints/", StringComparison.Ordinal)) return;
        context.ReportDiagnostic(Diagnostic.Create(InteractiveOutsideHandler, reference.Syntax.GetLocation(), path));
    }

    // A comparison or a pattern reads the value; it selects nothing.
    private static bool Reads(IOperation operation)
    {
        var parent = operation.Parent;
        while (parent is IConversionOperation) parent = parent.Parent;
        return parent is IBinaryOperation { OperatorKind: BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals }
            or IPatternOperation;
    }

    private static void Defaulted(SymbolAnalysisContext context, INamedTypeSymbol policy, IFieldSymbol background)
    {
        var method = (IMethodSymbol)context.Symbol;
        if (!EntryPoints.Contains(method.Name)) return;
        if (!method.DeclaringSyntaxReferences.Any(reference => EntryPointFiles.Contains(RepositoryPath.Display(reference.SyntaxTree.FilePath))))
            return;
        foreach (var parameter in method.Parameters)
        {
            if (!SymbolEqualityComparer.Default.Equals(parameter.Type, policy)) continue;
            if (parameter.HasExplicitDefaultValue && Equals(parameter.ExplicitDefaultValue, background.ConstantValue)) continue;
            var location = parameter.Locations.FirstOrDefault(candidate => candidate.IsInSource) ?? Location.None;
            context.ReportDiagnostic(Diagnostic.Create(EntryPointDefault, location, method.ContainingType.Name + "." + method.Name, parameter.Name));
        }
    }
}
