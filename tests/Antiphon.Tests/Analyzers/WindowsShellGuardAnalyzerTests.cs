using Antiphon.Analyzers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Analyzers;

/// <summary>
/// ANT1032 and ANT1033 (<see cref="WindowsShellGuardAnalyzer"/>, CARD-1652) on runner and Herdr test-source fragments; the
/// rule reads syntax, so they need not bind. Moved from WindowsShellGuardAuditTests' scanner vectors.
/// </summary>
[Category("Unit")]
public sealed class WindowsShellGuardAnalyzerTests
{
    private static readonly string Interpreter = "cmd" + ".exe";
    private const string Probe = "tests/Antiphon.SessionRunner.Tests/Probe.cs";

    private static Task<string[]> Reported(string assembly, params (string Path, string Source)[] files) =>
        AnalyzerRun.Reported(new WindowsShellGuardAnalyzer(), assembly, AnalyzerRun.Framework, files, mayNotCompile: true);

    private static string Class(params string[] lines) => "class Probe\n{\n" + string.Join("\n", lines) + "\n}\n";

    private static string Unguarded(int line, string text) =>
        $"ANT1032 {Probe}:{line}: {text} names the command interpreter with no OperatingSystem.IsWindows() guard within 6 lines; guard it, use TestShell.ShellPath, or review the site in WindowsShellGuardAnalyzer.Reviewed";

    [Test]
    public async Task An_unguarded_literal_is_reported_and_guarded_or_commented_ones_are_not()
    {
        var bare = "static string Cmd => Path.Combine(Environment.SystemDirectory, \"" + Interpreter + "\");";
        (await Reported("Probe", (Probe, Class("    " + bare)))).ShouldBe([Unguarded(3, bare)]);
        (await Reported("Probe", (Probe, Class(
            "static string Exe = OperatingSystem.IsWindows()",
            "    ? Path.Combine(Environment.SystemDirectory, \"" + Interpreter + "\")",
            "    : \"/bin/sh\";",
            "// launches " + Interpreter + " on Windows",
            "/// <c>" + Interpreter + "</c>",
            "static void A() => Run(TestShell.ShellPath); // " + Interpreter + " on Windows")))).ShouldBeEmpty();
    }

    [Test]
    public async Task A_guard_outside_the_window_does_not_count_and_one_line_is_reported_once()
    {
        var both = "static void B() { var s = \"http://x\"; Start(\"" + Interpreter + "\", \"/c " + Interpreter + "\"); }";
        var far = new List<string> { "static void A() { if (OperatingSystem.IsWindows()) return; }" };
        far.AddRange(Enumerable.Repeat("static void X() { }", WindowsShellGuardAnalyzer.GuardWindow));
        far.Add(both);
        (await Reported("Probe", (Probe, Class([.. far])))).ShouldBe([Unguarded(3 + WindowsShellGuardAnalyzer.GuardWindow + 1, both)]);
    }

    [Test]
    public async Task Only_the_runner_and_herdr_sources_and_the_two_shared_files_are_read()
    {
        var bare = "static string Cmd = \"" + Interpreter.ToUpperInvariant() + "\";";
        (await Reported("Probe",
            ("tests/Antiphon.Herdr.Tests/Probe.cs", Class(bare)),
            ("tests/Shared/TestShell.cs", Class(bare)),
            ("tests/Shared/Other.cs", Class(bare)),
            ("tests/Antiphon.Tests/Probe.cs", Class(bare)),
            ("src/Antiphon.SessionRunner/Probe.cs", Class(bare))))
            .Select(message => message.Split(':')[0]).ShouldBe(["ANT1032 tests/Antiphon.Herdr.Tests/Probe.cs", "ANT1032 tests/Shared/TestShell.cs"]);
    }

    [Test]
    public async Task A_reviewed_line_passes_and_a_row_whose_count_changed_is_stale_in_its_owning_project()
    {
        var row = WindowsShellGuardAnalyzer.Reviewed.Single(row => row.File == "Antiphon.Herdr.Tests/HerdrPaneChildKillTests.cs" && row.Count == 2);
        var path = "tests/" + row.File;
        (await Reported("Antiphon.Herdr.Tests", (path, Class("static object[] A = [", row.Line, row.Line, "];"))))
            .Where(message => !message.StartsWith("ANT1033 ", StringComparison.Ordinal) || message.Contains($"holds \"{row.Line}\"", StringComparison.Ordinal))
            .ShouldBeEmpty();
        (await Reported("Antiphon.Herdr.Tests", (path, Class("static object[] A = [", row.Line, "];"))))
            .ShouldContain($"ANT1033 tests/{row.File} holds \"{row.Line}\" 1 time(s), not 2; update or delete its row in WindowsShellGuardAnalyzer.Reviewed");
        (await Reported("Antiphon.Herdr.Tests", ("tests/Antiphon.Herdr.Tests/Other.cs", Class())))
            .ShouldContain($"ANT1033 tests/{row.File} holds \"{row.Line}\" 0 time(s), not 2; update or delete its row in WindowsShellGuardAnalyzer.Reviewed",
                "a reviewed file the owning project no longer compiles is stale");
        (await Reported("Antiphon.Tests", ("tests/Antiphon.Tests/Other.cs", Class()))).ShouldBeEmpty("another project owns no reviewed row");
    }

    [Test]
    public void Every_reviewed_row_names_the_interpreter_and_gives_a_reason()
    {
        WindowsShellGuardAnalyzer.Reviewed.ShouldAllBe(row => row.Line.Contains(Interpreter, StringComparison.Ordinal)
            && row.Reason.Length > 0 && row.Count > 0 && WindowsShellGuardAnalyzer.InScope("tests/" + row.File));
    }
}
