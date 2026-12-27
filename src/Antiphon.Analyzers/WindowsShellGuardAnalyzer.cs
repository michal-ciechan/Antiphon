using System;
using System.Collections.Concurrent;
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
/// CARD-1652. Off Windows <c>Environment.SystemDirectory</c> is empty, so a hard-coded command interpreter becomes the bare
/// name and the child either fails to start (a Windows-dependent red) or exits at once (a vacuous green for a test that
/// only asserts something did NOT happen). In the runner and Herdr test sources (tests/Antiphon.SessionRunner.Tests,
/// tests/Antiphon.Herdr.Tests, tests/Shared/HerdrTestProcess.cs and tests/Shared/TestShell.cs) ANT1032 reports a string
/// literal naming the interpreter (cmd.exe, any case) with no <c>OperatingSystem.IsWindows()</c> call on its line or the
/// <see cref="GuardWindow"/> lines above (a ternary or an exception filter), unless <see cref="Reviewed"/> lists the line.
/// ANT1033 reports a reviewed row whose file, in the project that owns it, no longer holds that line as many times as the
/// row counts. Comments and documentation are not code. Moved from WindowsShellGuardAuditTests.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class WindowsShellGuardAnalyzer : DiagnosticAnalyzer
{
    public const string UnguardedId = "ANT1032";
    public const string StaleRowId = "ANT1033";

    /// <summary>Lines above a literal that may carry its guard.</summary>
    public const int GuardWindow = 6;

    private static readonly string Interpreter = "cmd" + ".exe";
    private static readonly string[] Projects = ["tests/Antiphon.SessionRunner.Tests/", "tests/Antiphon.Herdr.Tests/"];
    private static readonly string[] SharedFiles = ["tests/Shared/HerdrTestProcess.cs", "tests/Shared/TestShell.cs"];

    /// <summary>
    /// Reviewed sites: the file (relative to tests/), the trimmed source line and how many identical lines it holds. Each is
    /// a string the test never spawns, or a spawn behind a method- or fixture-level skip further up than the guard window.
    /// </summary>
    public static readonly ImmutableArray<(string File, string Line, int Count, string Reason)> Reviewed = ImmutableArray.Create(
        ("Antiphon.SessionRunner.Tests/C1022BackendLaunchTests.cs",
            "var request = new RunnerLaunchRequest(sessionId, Path.Combine(Environment.SystemDirectory, \"cmd.exe\"),", 1,
            "LaunchAsync throws SkipTestException off Windows before it builds the request"),
        ("Antiphon.SessionRunner.Tests/GrokRulesHttpAcceptanceTests.cs",
            "var request = new RunnerLaunchRequest(id, Path.Combine(Environment.SystemDirectory, \"cmd.exe\"),", 1,
            "the test throws SkipTestException off Windows on its first line"),
        ("Antiphon.SessionRunner.Tests/RunnerCustodyTests.cs",
            "Request = new(Binding.Generation.SessionId, Path.Combine(Environment.SystemDirectory, \"cmd.exe\"),", 1,
            "CustodyFixture's constructor throws SkipTestException off Windows before it builds the request"),
        ("Antiphon.SessionRunner.Tests/C0824WindowsSlotHolderTests.cs",
            "FileName = Path.Combine(Environment.SystemDirectory, \"cmd.exe\"),", 1,
            "Cwd_census_skips_exited_process_with_retained_handle calls NativeWindowsGate.Require on its first line"),
        ("Antiphon.Herdr.Tests/HerdrPaneDisposalGuardTests.cs",
            "static Process Dummy() => Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, \"cmd.exe\"), \"/d /q /k\")", 1,
            "C461_G063 calls SkipLocatorOnLinux first (CARD-0864 Unix locator gap)"),
        ("Antiphon.Herdr.Tests/HerdrPaneDisposalStopRegressionTests.cs",
            "var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, \"cmd.exe\"), \"/d /q /k\")", 1,
            "AttachedGuard calls SkipLocatorOnLinux first (CARD-0864 Unix locator gap)"),
        ("Antiphon.SessionRunner.Tests/RunnerCustodyLedgerBackendTests.cs",
            "new(binding.Generation.SessionId, \"cmd.exe\", [], new Dictionary<string, string>(),", 1,
            "a request the custody ledger only records; nothing is spawned"),
        ("Antiphon.Herdr.Tests/HerdrAttachTests.cs", "HerdrAgentKinds.IsFamilyMember(HerdrAgentKinds.Codex, \"cmd.exe\").ShouldBeTrue();", 1,
            "a process name given to the family classifier; nothing is spawned"),
        ("Antiphon.Herdr.Tests/HerdrLaunchShapeTests.cs", "HerdrAgentKinds.IsFamilyMember(HerdrAgentKinds.Codex, \"cmd.exe\").ShouldBeTrue();", 1,
            "a process name given to the family classifier; nothing is spawned"),
        ("Antiphon.Herdr.Tests/HerdrLaunchShapeTests.cs", "[(900, \"cmd.exe\", new[] { \"codex.cmd\", \"--ask-for-approval\", \"never\" }, (string?)null)]);", 1,
            "a process name in fake Herdr pane info; nothing is spawned"),
        ("Antiphon.Herdr.Tests/HerdrPaneChildKillTests.cs", "(dummy.Id, \"cmd.exe\"),", 2, "a process name in fake Herdr pane info; nothing is spawned"),
        ("Antiphon.Herdr.Tests/HerdrPaneChildKillTests.cs", "[(dummy.Id, \"cmd.exe\", new[] { \"cmd\" }, settings.SessionLogPath)]);", 1,
            "a process name in fake Herdr pane info; nothing is spawned"),
        ("Antiphon.Herdr.Tests/HerdrPaneProcessCensusTests.cs", "(300, 200, \"cmd.exe\", T0.AddSeconds(2)),", 1,
            "a process name in a fake process-table row; nothing is spawned"),
        ("Antiphon.Herdr.Tests/HerdrPaneProcessCensusTests.cs",
            "var shellOnly = new HerdrPaneProcessInfo(\"w1:p1\", shell.Id, [new HerdrPaneProcess(shell.Id, \"cmd.exe\", [\"cmd.exe\"])]);", 1,
            "a process name in Herdr pane info; the test skips off Windows on its first line and its spawn is guarded"),
        ("Antiphon.SessionRunner.Tests/C1817RunnerRepositoryMaintenanceTests.cs",
            "Path.GetFileName(MaintenanceFixture.SleepStart(30).FileName).ShouldBe(\"cmd.exe\");", 1,
            "expected file name of a ProcessStartInfo the test never starts"),
        ("Antiphon.SessionRunner.Tests/C1817RunnerRepositoryMaintenanceTests.cs",
            "Path.GetFileName(MaintenanceFixture.TrueStart().FileName).ShouldBe(\"cmd.exe\");", 1,
            "expected file name of a ProcessStartInfo the test never starts"));

    private static readonly DiagnosticDescriptor Unguarded = new(
        UnguardedId,
        "Command interpreter without a Windows guard",
        "{0}:{1}: {2} names the command interpreter with no OperatingSystem.IsWindows() guard within {3} lines; guard it, use TestShell.ShellPath, or review the site in WindowsShellGuardAnalyzer.Reviewed",
        "Antiphon.Tests",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "CARD-1652. Off Windows the interpreter is a bare name: the spawn fails, or exits at once and the test passes vacuously.");

    private static readonly DiagnosticDescriptor StaleRow = new(
        StaleRowId,
        "Stale reviewed command-interpreter site",
        "tests/{0} holds \"{1}\" {2} time(s), not {3}; update or delete its row in WindowsShellGuardAnalyzer.Reviewed",
        "Antiphon.Tests",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        customTags: WellKnownDiagnosticTags.CompilationEnd);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = ImmutableArray.Create(Unguarded, StaleRow);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            var assembly = start.Compilation.AssemblyName ?? "";
            var owned = Reviewed.Where(row => row.File.StartsWith(assembly + "/", StringComparison.Ordinal)).ToArray();
            var counts = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
            start.RegisterSyntaxTreeAction(tree =>
            {
                var path = RepositoryPath.UnderTests(tree.Tree.FilePath);
                if (path is null || !InScope(path)) return;
                var file = path.Substring("tests/".Length);
                var text = tree.Tree.GetText(tree.CancellationToken);
                foreach (var row in owned.Where(row => row.File == file))
                    counts[row.File + "\n" + row.Line] = text.Lines.Count(line => line.ToString().Trim() == row.Line);
                foreach (var (line, trimmed) in Find(tree.Tree.GetRoot(tree.CancellationToken), text))
                {
                    if (Reviewed.Any(row => row.File == file && row.Line == trimmed)) continue;
                    var location = Location.Create(tree.Tree, text.Lines[line].Span);
                    tree.ReportDiagnostic(Diagnostic.Create(Unguarded, location, path, line + 1, trimmed, GuardWindow));
                }
            });
            if (owned.Length == 0) return;
            start.RegisterCompilationEndAction(end =>
            {
                foreach (var row in owned)
                {
                    var found = counts.TryGetValue(row.File + "\n" + row.Line, out var count) ? count : 0;
                    if (found != row.Count)
                        end.ReportDiagnostic(Diagnostic.Create(StaleRow, Location.None, row.File, row.Line, found, row.Count));
                }
            });
        });
    }

    /// <summary>Whether a tests/ path is one this rule reads.</summary>
    public static bool InScope(string path) =>
        (Projects.Any(project => path.StartsWith(project, StringComparison.Ordinal)) || SharedFiles.Contains(path, StringComparer.Ordinal))
        && !path.Split('/').Any(part => part is "bin" or "obj" || part.StartsWith("bin-", StringComparison.Ordinal));

    /// <summary>The unguarded lines (zero-based) that name the interpreter in a literal, with their trimmed text, in order.</summary>
    public static IEnumerable<(int Line, string Trimmed)> Find(SyntaxNode root, SourceText text)
    {
        var guards = root.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Where(call => call.ArgumentList.Arguments.Count == 0 && call.Expression is MemberAccessExpressionSyntax
            {
                Name.Identifier.ValueText: "IsWindows",
                Expression: IdentifierNameSyntax { Identifier.ValueText: "OperatingSystem" } or MemberAccessExpressionSyntax { Name.Identifier.ValueText: "OperatingSystem" },
            })
            .Select(call => text.Lines.GetLineFromPosition(((MemberAccessExpressionSyntax)call.Expression).Name.SpanStart).LineNumber)
            .ToArray();
        var lines = new SortedSet<int>();
        foreach (var token in root.DescendantTokens())
        {
            if (!IsStringText(token)) continue;
            for (var at = token.Text.IndexOf(Interpreter, StringComparison.OrdinalIgnoreCase); at >= 0;
                 at = token.Text.IndexOf(Interpreter, at + 1, StringComparison.OrdinalIgnoreCase))
                lines.Add(text.Lines.GetLineFromPosition(token.SpanStart + at).LineNumber);
        }

        foreach (var line in lines)
        {
            if (guards.Any(guard => guard <= line && guard >= line - GuardWindow)) continue;
            yield return (line, text.Lines[line].ToString().Trim());
        }
    }

    private static bool IsStringText(SyntaxToken token) => token.Kind() is SyntaxKind.StringLiteralToken
        or SyntaxKind.Utf8StringLiteralToken or SyntaxKind.InterpolatedStringTextToken or SyntaxKind.SingleLineRawStringLiteralToken
        or SyntaxKind.MultiLineRawStringLiteralToken or SyntaxKind.Utf8SingleLineRawStringLiteralToken
        or SyntaxKind.Utf8MultiLineRawStringLiteralToken or SyntaxKind.CharacterLiteralToken;
}
