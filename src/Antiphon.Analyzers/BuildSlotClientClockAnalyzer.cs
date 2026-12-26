using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Antiphon.Analyzers;

/// <summary>
/// CARD-2072. <c>BuildSlotClient</c> arms its admission deadline as <c>new CancellationTokenSource(wait, timeProvider)</c>. A test
/// that injects a fake <c>clock</c> or <c>delay</c> and a finite <c>wait</c>, but no <c>timeProvider</c>, runs that deadline on
/// real time while its busy loop runs on fake time, and a loaded host fires the deadline first (Windows rc run b8cbfb24 group
/// 112, docs/investigations/2026-11-25-why-missed-group-112-admission-reason.md). ANT1018 reports such a construction in a
/// tests/ file. The construction binds, so positional, named, qualified, aliased and target-typed forms count alike; a null
/// or default argument is not an injection. ANT1019 reports a <c>BuildSlotClient</c> whose constructor has lost one of the
/// parameters the rule reads. Replaces BuildSlotClientClockGuardTests, which parsed every tests/ file.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class BuildSlotClientClockAnalyzer : DiagnosticAnalyzer
{
    public const string RealTimeDeadlineId = "ANT1018";
    public const string ParameterGoneId = "ANT1019";
    public const string ClientType = "Antiphon.Checkpoints.BuildSlotClient";
    private static readonly string[] Read = ["wait", "clock", "delay", "timeProvider"];

    private static readonly DiagnosticDescriptor RealTimeDeadline = new(
        RealTimeDeadlineId,
        "Build slot deadline on real time under a fake clock",
        "This BuildSlotClient injects {0} and a finite wait but no timeProvider; its admission deadline runs on real time while the fake clock drives the loop (CARD-2072)",
        "Antiphon.Tests",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Pass the timeProvider the fake clock advances (a ControlledTimeProvider), so the deadline and the loop share it.");

    private static readonly DiagnosticDescriptor ParameterGone = new(
        ParameterGoneId,
        "BuildSlotClient lost a parameter the clock rule reads",
        "BuildSlotClient no longer has a '{0}' constructor parameter; update BuildSlotClientClockAnalyzer (CARD-2072)",
        "Antiphon.Tests",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        customTags: WellKnownDiagnosticTags.CompilationEnd);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = ImmutableArray.Create(RealTimeDeadline, ParameterGone);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            var client = start.Compilation.GetTypeByMetadataName(ClientType);
            if (client is null) return;
            var widest = client.InstanceConstructors.OrderByDescending(constructor => constructor.Parameters.Length).FirstOrDefault();
            var missing = Read.Where(name => widest is null || widest.Parameters.All(parameter => parameter.Name != name)).ToArray();
            if (missing.Length > 0)
            {
                start.RegisterCompilationEndAction(end =>
                {
                    foreach (var name in missing)
                        end.ReportDiagnostic(Diagnostic.Create(ParameterGone, client.Locations.FirstOrDefault(location => location.IsInSource) ?? Location.None, name));
                });
                return;
            }

            start.RegisterOperationAction(operation => Analyze(operation, client), OperationKind.ObjectCreation);
        });
    }

    private static void Analyze(OperationAnalysisContext context, INamedTypeSymbol client)
    {
        var creation = (IObjectCreationOperation)context.Operation;
        if (!SymbolEqualityComparer.Default.Equals(creation.Constructor?.ContainingType, client)) return;
        if (RepositoryPath.UnderTests(creation.Syntax.SyntaxTree.FilePath) is null) return;
        var supplied = new HashSet<string>(StringComparer.Ordinal);
        foreach (var argument in creation.Arguments)
        {
            if (argument.ArgumentKind == ArgumentKind.DefaultValue || argument.Parameter is null || IsNothing(argument.Value)) continue;
            supplied.Add(argument.Parameter.Name);
        }

        if (!supplied.Contains("wait") || supplied.Contains("timeProvider")) return;
        var fake = string.Join(" and ", new[] { "clock", "delay" }.Where(supplied.Contains));
        if (fake.Length == 0) return;
        context.ReportDiagnostic(Diagnostic.Create(RealTimeDeadline, creation.Syntax.GetLocation(), fake));
    }

    // A null or default argument injects nothing: the client falls back to its own default.
    private static bool IsNothing(IOperation value)
    {
        while (value is IConversionOperation conversion) value = conversion.Operand;
        return value is IDefaultValueOperation || value is ILiteralOperation { ConstantValue: { HasValue: true, Value: null } };
    }
}
