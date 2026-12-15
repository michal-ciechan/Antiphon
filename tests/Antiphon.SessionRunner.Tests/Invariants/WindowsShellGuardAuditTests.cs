using Antiphon.SessionRunner.Tests;
using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests.Invariants;

/// <summary>
/// CARD-1652. Off Windows <c>Environment.SystemDirectory</c> is empty, so a hard-coded command
/// interpreter becomes the bare name and the child either fails to start (a Windows-dependent red)
/// or exits at once (a vacuous green for a test that only asserts something did NOT happen).
/// Invariant: every command-interpreter literal in the runner and Herdr test sources is behind an
/// <c>OperatingSystem.IsWindows()</c> guard on its own or a nearby line, or is a reviewed site
/// listed below with the reason the Linux lane cannot reach it as a spawn.
/// </summary>
[Category("RepositoryInvariant")]
[Category("Unit")]
public sealed class WindowsShellGuardAuditTests
{
    private static readonly string Interpreter = "cmd" + ".exe";

    /// <summary>Lines above a literal that may carry its guard (a ternary or an exception filter).</summary>
    private const int GuardWindow = 6;

    /// <summary>
    /// Reviewed sites, keyed by path relative to tests/ and the trimmed source line, with the number of identical
    /// lines. Each one is a string the test never spawns, or a spawn behind a method- or fixture-level
    /// skip further up than this line scan looks.
    /// </summary>
    private static readonly (string File, string Line, int Count, string Reason)[] Reviewed =
    [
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
        ("Antiphon.Herdr.Tests/HerdrPaneChildKillTests.cs", "[(dummy.Id, \"cmd.exe\", new[] { \"cmd\" }, settings.SessionLogPath)]);", 1, "a process name in fake Herdr pane info; nothing is spawned"),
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
            "expected file name of a ProcessStartInfo the test never starts"),
    ];

    [Test]
    public void Every_command_interpreter_literal_is_behind_a_windows_guard()
    {
        var offenders = new List<string>();
        foreach (var (fullPath, relativePath) in SourceFiles())
            offenders.AddRange(Scan(relativePath, File.ReadAllLines(fullPath)));

        offenders.ShouldBeEmpty(
            "C1652_UNGUARDED_INTERPRETER: guard with OperatingSystem.IsWindows(), use TestShell.ShellPath, "
            + "or review the site in WindowsShellGuardAuditTests.Reviewed:\n" + string.Join("\n", offenders));
    }

    [Test]
    public void Every_reviewed_site_still_exists_as_counted()
    {
        var files = SourceFiles().ToDictionary(file => file.RelativePath, file => File.ReadAllLines(file.FullPath), StringComparer.Ordinal);
        var stale = Reviewed
            .Where(r => !files.TryGetValue(r.File, out var lines)
                || lines.Count(l => string.Equals(l.Trim(), r.Line, StringComparison.Ordinal)) != r.Count)
            .Select(r => r.File + ": " + r.Line)
            .ToList();
        stale.ShouldBeEmpty("C1652_STALE_REVIEWED_SITE:\n" + string.Join("\n", stale));
        Reviewed.ShouldAllBe(r => r.Reason.Length > 0);
    }

    [Test]
    public void Scan_flags_an_unguarded_literal_and_accepts_guarded_or_commented_ones()
    {
        var bare = "private static string Cmd => Path.Combine(Environment.SystemDirectory, \"" + Interpreter + "\");";
        Scan("Probe.cs", ["    " + bare]).ShouldHaveSingleItem().ShouldContain("Probe.cs:1:");
        Scan("Probe.cs", ["var exe = OperatingSystem.IsWindows()", "    ? Path.Combine(Environment.SystemDirectory, \"" + Interpreter + "\")", "    : \"/bin/sh\";"])
            .ShouldBeEmpty();
        Scan("Probe.cs", ["// launches " + Interpreter + " on Windows", "/// <c>" + Interpreter + "</c>"]).ShouldBeEmpty();
        Scan("Probe.cs", ["Run(TestShell.ShellPath); // " + Interpreter + " on Windows"]).ShouldBeEmpty();
        Scan("Probe.cs", ["var s = \"http://x\"; Start(\"" + Interpreter + "\");"]).ShouldHaveSingleItem();
        var far = new List<string> { "if (OperatingSystem.IsWindows()) return;" };
        far.AddRange(Enumerable.Repeat("x();", GuardWindow));
        far.Add(bare);
        Scan("Probe.cs", far).ShouldHaveSingleItem("a guard outside the window does not count");
    }

    internal static IReadOnlyList<string> Scan(string file, IReadOnlyList<string> lines)
    {
        var offenders = new List<string>();
        for (var i = 0; i < lines.Count; i++)
        {
            var code = CodePart(lines[i]);
            if (code.IndexOf(Interpreter, StringComparison.OrdinalIgnoreCase) < 0)
                continue;
            var guarded = false;
            for (var j = Math.Max(0, i - GuardWindow); j <= i && !guarded; j++)
                guarded = CodePart(lines[j]).Contains("OperatingSystem.IsWindows()", StringComparison.Ordinal);
            if (guarded)
                continue;
            var trimmed = lines[i].Trim();
            if (Reviewed.Any(r => r.File == file && r.Line == trimmed))
                continue;
            offenders.Add($"{file}:{i + 1}: {trimmed}");
        }
        return offenders;
    }

    /// <summary>The line without a trailing <c>//</c> comment; quotes are tracked so a URL survives.</summary>
    private static string CodePart(string line)
    {
        var trimmed = line.TrimStart();
        if (trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.StartsWith('*'))
            return "";
        var inString = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (inString && c == '\\') { i++; continue; }
            if (c == '"') inString = !inString;
            else if (!inString && c == '/' && i + 1 < line.Length && line[i + 1] == '/')
                return line[..i];
        }
        return line;
    }

    private static IEnumerable<(string FullPath, string RelativePath)> SourceFiles()
    {
        var tests = Path.Combine(RepoRoot, "tests");
        var projects = new[] { "Antiphon.SessionRunner.Tests", "Antiphon.Herdr.Tests" };
        var bin = Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar;
        var obj = Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar;
        return projects.SelectMany(project => Directory.EnumerateFiles(Path.Combine(tests, project), "*.cs", SearchOption.AllDirectories))
            .Where(p => !p.Contains(bin, StringComparison.Ordinal) && !p.Contains(obj, StringComparison.Ordinal))
            // This file names the interpreter only as data (the reviewed keys and the scanner probes).
            .Where(p => Path.GetFileName(p) != nameof(WindowsShellGuardAuditTests) + ".cs")
            .Append(Path.Combine(tests, "Shared", "HerdrTestProcess.cs"))
            .Append(Path.Combine(tests, "Shared", "TestShell.cs"))
            .Order(StringComparer.Ordinal)
            .Select(path => (path, Path.GetRelativePath(tests, path).Replace('\\', '/')));
    }

    private static string RepoRoot
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Antiphon.sln")))
                dir = dir.Parent;
            return dir?.FullName
                ?? throw new DirectoryNotFoundException("Could not locate repo root (Antiphon.sln) from test base dir.");
        }
    }
}
