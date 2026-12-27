using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

namespace Antiphon.Analyzers;

/// <summary>
/// The Codex and Herdr boundaries in the session runner (owner decision 2026-12-01, Herdr/Codex extraction slices 7, 8, 14,
/// 15 and 16; docs/agent-kinds.md section 6 "Codex boundary", runner part, and docs/herdr-sessions.md "Herdr boundary in the
/// session runner"). The runner's Codex and Herdr code are their own assemblies, Antiphon.SessionRunner.Codex and
/// Antiphon.SessionRunner.Herdr; runner code (Antiphon.SessionRunner and Antiphon.SessionRunner.Abstractions) reaches them
/// only through their ports (<see cref="CodexPorts"/>, <see cref="HerdrPorts"/>).
/// <list type="bullet">
/// <item>ANT1023 reports a name in runner code that binds to a type the Codex assembly declares whose name starts with Codex
/// or ICodex, other than a port, unless <see cref="CodexAllowed"/> lists the file and the type. ANT1024 reports a
/// <see cref="CodexAllowed"/> row whose file the project compiles but no longer names the type.</item>
/// <item>ANT1025 and ANT1026 do the same for the Herdr assembly's Herdr and IHerdr types and <see cref="HerdrAllowed"/>.</item>
/// <item>ANT1027 reports runner code that holds backend code: a declared type named Codex* or ICodex* other than a Codex
/// port, a file named Codex*.cs, ICodex*.cs or Herdr*.cs, or a file under the runner's A2A/ folder.</item>
/// </list>
/// Names bind, so comments, strings, declarations and a member that shares a type's name do not count; an alias is seen
/// through. Codex-named types of Antiphon.SessionRunner.Contracts (wire DTOs, problem types) are the wire boundary and are
/// not counted. Replaces the source scans of CodexRunnerBoundaryGuardTests and HerdrRunnerBoundaryGuardTests and their
/// allow-list files; those classes keep the project-reference checks.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class RunnerBoundaryAnalyzer : DiagnosticAnalyzer
{
    public const string CodexReferenceId = "ANT1023";
    public const string CodexStaleRowId = "ANT1024";
    public const string HerdrReferenceId = "ANT1025";
    public const string HerdrStaleRowId = "ANT1026";
    public const string BackendCodeId = "ANT1027";

    public const string RunnerAssembly = "Antiphon.SessionRunner";
    public const string AbstractionsAssembly = "Antiphon.SessionRunner.Abstractions";
    public const string CodexAssembly = "Antiphon.SessionRunner.Codex";
    public const string HerdrAssembly = "Antiphon.SessionRunner.Herdr";
    private const string RunnerA2A = "src/Antiphon.SessionRunner/A2A/";

    /// <summary>The Codex ports runner code may name.</summary>
    public static readonly ImmutableHashSet<string> CodexPorts = ImmutableHashSet.Create(StringComparer.Ordinal,
        "ICodexRunnerBackend", "ICodexQuotaProbe", "ICodexPhoneHomeSettings");

    /// <summary>
    /// The Herdr ports runner code may name: what the runner calls, what the backend needs from the runtime and a session, and
    /// (slice 16) the session's opaque handle on its backend-owned Herdr state.
    /// </summary>
    public static readonly ImmutableHashSet<string> HerdrPorts = ImmutableHashSet.Create(StringComparer.Ordinal,
        "IHerdrRunnerBackend", "IHerdrRunnerHost", "IHerdrRunnerSession", "IHerdrRunnerSessionState");

    /// <summary>
    /// Runner files that still name a Codex type. Do not add rows to make a new reference pass: put it behind a port. Groups:
    /// R1 Windows launch policy and launch refusals, R2 CLI-version probe, R3 transcript tailing, R4 rollout probe, R5 auth
    /// probe, R6 resume detection, R7 subscription quota probe, R8 composition.
    /// <para>R2: the runtime's public constructor takes the probe (seventh parameter) and keeps the internal settable
    /// CodexCliProbe property. DI resolves the singleton probe into that parameter; CodexLaunchRefusalTests passes
    /// codexCliProbe: by name, C1022BackendCapabilitiesTests sets the property, and CodexCliVersionTestFixture and
    /// RunnerCodexCliEvidenceTests set it by reflection on the name "CodexCliProbe". Every read goes through
    /// ICodexRunnerBackend (Create reads the property on each call). It goes when DI hands the runtime its
    /// ICodexRunnerBackend instead, which changes those tests.</para>
    /// <para>R7: PhoneHomeSettings is the object bound from the PhoneHome section; its CodexQuota property is what binds
    /// PhoneHome:CodexQuota, so its type is the configuration shape (the quota probe reads it back through the
    /// ICodexPhoneHomeSettings port). Slice 15 closed the dispatcher and Program.cs rows.</para>
    /// </summary>
    public static readonly ImmutableArray<(string Group, string Path, string Name)> CodexAllowed = ImmutableArray.Create(
        ("R2", "src/Antiphon.SessionRunner/SessionRunnerRuntime.cs", "CodexCliVersionProbe"),
        ("R7", "src/Antiphon.SessionRunner/PhoneHomeSettings.cs", "CodexQuotaProbeSettings"));

    /// <summary>
    /// Runner files that still name a Herdr type. Do not add rows: move the reference behind a port. Groups: R1
    /// enabled/capabilities, R2 launch a pane, R3 attach/inspect/placement check, R4 adopt after restart, R5 pane alive /
    /// verified stamp, R6 kill/dispose and retire sidecar, R7 labels, R8 hosted services, R9 unavailable to 503, R10 absence
    /// evidence and temp sweep paths.
    /// <para>R1: the runtime's public constructor still takes the client (third parameter). DI resolves HerdrClient into it
    /// and over 130 hand-built constructions (tests, isolated hosts) use that signature; it goes when DI hands the runtime its
    /// IHerdrRunnerBackend instead. Slice 16 closed the eight RunnerSession rows (docs/herdr-sessions.md "Herdr per-session
    /// state").</para>
    /// </summary>
    public static readonly ImmutableArray<(string Group, string Path, string Name)> HerdrAllowed = ImmutableArray.Create(
        ("R1", "src/Antiphon.SessionRunner/SessionRunnerRuntime.cs", "HerdrClient"));

    private static readonly DiagnosticDescriptor CodexReference = new(
        CodexReferenceId,
        "Runner code names a Codex backend type",
        "{0} is named in {1}; runner code reaches Codex through ICodexRunnerBackend, ICodexQuotaProbe or ICodexPhoneHomeSettings",
        "Antiphon.Boundaries",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "docs/agent-kinds.md \"Codex boundary\", runner part. Put the call behind a port; do not add an allow-list row.");

    private static readonly DiagnosticDescriptor CodexStaleRow = new(
        CodexStaleRowId,
        "Stale runner Codex boundary allow-list row",
        "{0} no longer names {1}; delete its row from RunnerBoundaryAnalyzer.CodexAllowed",
        "Antiphon.Boundaries",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        customTags: WellKnownDiagnosticTags.CompilationEnd);

    private static readonly DiagnosticDescriptor HerdrReference = new(
        HerdrReferenceId,
        "Runner code names a Herdr backend type",
        "{0} is named in {1}; runner code reaches Herdr through IHerdrRunnerBackend and its ports",
        "Antiphon.Boundaries",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "docs/herdr-sessions.md \"Herdr boundary in the session runner\". Move the call behind a port; do not add an allow-list row.");

    private static readonly DiagnosticDescriptor HerdrStaleRow = new(
        HerdrStaleRowId,
        "Stale runner Herdr boundary allow-list row",
        "{0} no longer names {1}; delete its row from RunnerBoundaryAnalyzer.HerdrAllowed",
        "Antiphon.Boundaries",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        customTags: WellKnownDiagnosticTags.CompilationEnd);

    private static readonly DiagnosticDescriptor BackendCode = new(
        BackendCodeId,
        "Backend code in the runner",
        "{0} in {1}; Codex code belongs in src/Antiphon.SessionRunner.Codex and Herdr code in src/Antiphon.SessionRunner.Herdr",
        "Antiphon.Boundaries",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        ImmutableArray.Create(CodexReference, CodexStaleRow, HerdrReference, HerdrStaleRow, BackendCode);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            if (start.Compilation.AssemblyName is not (RunnerAssembly or AbstractionsAssembly)) return;
            var codexAllowed = new AllowListUse(CodexAllowed, RepositoryPath.Relative);
            var herdrAllowed = new AllowListUse(HerdrAllowed, RepositoryPath.Relative);
            var aliases = AliasNames.Collect(start.Compilation, start.CancellationToken);
            start.RegisterSyntaxTreeAction(tree => CheckFile(tree));
            start.RegisterSemanticModelAction(model => Scan(model, aliases, codexAllowed, herdrAllowed));
            start.RegisterCompilationEndAction(end =>
            {
                codexAllowed.ReportStale(end, CodexStaleRow);
                herdrAllowed.ReportStale(end, HerdrStaleRow);
            });
        });
    }

    /// <summary>The runner source a tree is, as src/Antiphon.SessionRunner[.Abstractions]/..., or null for any other file.</summary>
    public static string? RunnerPath(string file)
    {
        var path = RepositoryPath.Relative(file);
        return (path.StartsWith("src/Antiphon.SessionRunner/", StringComparison.Ordinal)
                || path.StartsWith("src/Antiphon.SessionRunner.Abstractions/", StringComparison.Ordinal))
            && !path.Split('/').Any(part => part is "bin" or "obj" || part.StartsWith("bin-", StringComparison.Ordinal))
            ? path
            : null;
    }

    /// <summary>Whether a runner file's name or folder marks backend code: Codex*.cs, ICodex*.cs, Herdr*.cs or the runner's A2A/.</summary>
    public static bool IsBackendFile(string path)
    {
        var name = path.Substring(path.LastIndexOf('/') + 1);
        return name.StartsWith("Codex", StringComparison.Ordinal) || name.StartsWith("ICodex", StringComparison.Ordinal)
            || name.StartsWith("Herdr", StringComparison.Ordinal) || path.StartsWith(RunnerA2A, StringComparison.Ordinal);
    }

    private static void CheckFile(SyntaxTreeAnalysisContext context)
    {
        var path = RunnerPath(context.Tree.FilePath);
        if (path is null) return;
        var root = context.Tree.GetRoot(context.CancellationToken);
        if (IsBackendFile(path))
            context.ReportDiagnostic(Diagnostic.Create(BackendCode, Location.Create(context.Tree, new TextSpan(0, 0)), "this file", path));
        foreach (var declaration in root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>())
        {
            var name = declaration.Identifier.ValueText;
            if ((name.StartsWith("Codex", StringComparison.Ordinal) || name.StartsWith("ICodex", StringComparison.Ordinal)) && !CodexPorts.Contains(name))
                context.ReportDiagnostic(Diagnostic.Create(BackendCode, declaration.Identifier.GetLocation(), "type " + name, path));
        }
    }

    private static void Scan(SemanticModelAnalysisContext context, HashSet<string> aliases, AllowListUse codexAllowed, AllowListUse herdrAllowed)
    {
        var tree = context.SemanticModel.SyntaxTree;
        var path = RunnerPath(tree.FilePath);
        if (path is null) return;
        foreach (var token in tree.GetRoot(context.CancellationToken).DescendantTokens())
        {
            if (!token.IsKind(SyntaxKind.IdentifierToken) || token.Parent is not SimpleNameSyntax name) continue;
            var text = token.ValueText;
            if (!IsBackendName(text) && !aliases.Contains(text)) continue;
            var info = context.SemanticModel.GetSymbolInfo(name, context.CancellationToken);
            var symbol = info.Symbol ?? info.CandidateSymbols.FirstOrDefault();
            if (symbol is IAliasSymbol alias) symbol = alias.Target;
            switch (Guarded(symbol))
            {
                case (CodexAssembly, var type) when !codexAllowed.Allows(path, type):
                    context.ReportDiagnostic(Diagnostic.Create(CodexReference, token.GetLocation(), type, path));
                    break;
                case (HerdrAssembly, var type) when !herdrAllowed.Allows(path, type):
                    context.ReportDiagnostic(Diagnostic.Create(HerdrReference, token.GetLocation(), type, path));
                    break;
            }
        }
    }

    private static bool IsBackendName(string text) =>
        text.StartsWith("Codex", StringComparison.Ordinal) || text.StartsWith("ICodex", StringComparison.Ordinal)
        || text.StartsWith("Herdr", StringComparison.Ordinal) || text.StartsWith("IHerdr", StringComparison.Ordinal);

    /// <summary>The backend assembly and type a symbol names (a type, or a constructor of one), or (null, "") for anything else.</summary>
    public static (string? Assembly, string Type) Guarded(ISymbol? symbol)
    {
        var type = symbol?.OriginalDefinition switch
        {
            INamedTypeSymbol named => named,
            IMethodSymbol { MethodKind: MethodKind.Constructor } constructor => constructor.ContainingType,
            _ => null,
        };
        if (type is null) return (null, "");
        var name = type.Name;
        return type.ContainingAssembly?.Name switch
        {
            CodexAssembly when (name.StartsWith("Codex", StringComparison.Ordinal) || name.StartsWith("ICodex", StringComparison.Ordinal))
                && !CodexPorts.Contains(name) => (CodexAssembly, name),
            HerdrAssembly when (name.StartsWith("Herdr", StringComparison.Ordinal) || name.StartsWith("IHerdr", StringComparison.Ordinal))
                && !HerdrPorts.Contains(name) => (HerdrAssembly, name),
            _ => (null, ""),
        };
    }
}
