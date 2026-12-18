using System.Collections.Immutable;
using System.Diagnostics;
using Antiphon.GitInProcess;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>Git child selection and automatic maintenance policy at the actual start sites.</summary>
[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class ServerGitProcessTests
{
    [Test]
    public async Task C1432_land_git_reads_gc_auto_zero()
    {
        await using var fixture = new LandingGitFixture();
        await fixture.InitializeAsync();
        await fixture.RequiredAsync(fixture.Repository, "config", "gc.auto", "6700");
        await fixture.RequiredAsync(fixture.Repository, "config", "maintenance.auto", "true");

        (await ReadAsync(fixture, "gc.auto")).ShouldBe("0", "the repository's own gc.auto=6700 must be overridden");
        (await ReadAsync(fixture, "maintenance.auto")).ShouldBe("false");
        // The fixture's GIT_CONFIG_COUNT=3 entries were appended to, not replaced.
        (await ReadAsync(fixture, "commit.gpgSign")).ShouldBe("false");
    }

    [Test]
    public void C1432_append_preserves_existing_entries()
    {
        var start = new ProcessStartInfo("git");
        start.Environment["GIT_CONFIG_COUNT"] = "2";
        start.Environment["GIT_CONFIG_KEY_0"] = "commit.gpgSign";
        start.Environment["GIT_CONFIG_VALUE_0"] = "false";
        start.Environment["GIT_CONFIG_KEY_1"] = "core.hooksPath";
        start.Environment["GIT_CONFIG_VALUE_1"] = "/none";
        start.ArgumentList.Add("status");

        ServerGitProcess.DisableAutoMaintenance(start);

        start.Environment["GIT_CONFIG_COUNT"].ShouldBe("4");
        start.Environment["GIT_CONFIG_KEY_0"].ShouldBe("commit.gpgSign");
        start.Environment["GIT_CONFIG_VALUE_0"].ShouldBe("false");
        start.Environment["GIT_CONFIG_KEY_1"].ShouldBe("core.hooksPath");
        start.Environment["GIT_CONFIG_VALUE_1"].ShouldBe("/none");
        start.Environment["GIT_CONFIG_KEY_2"].ShouldBe("gc.auto");
        start.Environment["GIT_CONFIG_VALUE_2"].ShouldBe("0");
        start.Environment["GIT_CONFIG_KEY_3"].ShouldBe("maintenance.auto");
        start.Environment["GIT_CONFIG_VALUE_3"].ShouldBe("false");
        start.ArgumentList.ShouldBe(["status"], "the argument vector the test seams read is unchanged");

        var empty = new ProcessStartInfo("git");
        empty.Environment.Remove("GIT_CONFIG_COUNT");
        ServerGitProcess.DisableAutoMaintenance(empty);
        empty.Environment["GIT_CONFIG_COUNT"].ShouldBe("2");
        empty.Environment["GIT_CONFIG_KEY_0"].ShouldBe("gc.auto");
        empty.Environment["GIT_CONFIG_KEY_1"].ShouldBe("maintenance.auto");
    }

    [Test]
    [Arguments("x")]
    [Arguments("-1")]
    [Arguments(" ")]
    public void C1432_invalid_count_throws(string count)
    {
        var start = new ProcessStartInfo("git");
        start.Environment["GIT_CONFIG_COUNT"] = count;
        Should.Throw<InvalidOperationException>(() => ServerGitProcess.DisableAutoMaintenance(start))
            .Message.ShouldBe("git_config_count_invalid");
        start.Environment["GIT_CONFIG_COUNT"].ShouldBe(count, "an invalid count is never overwritten");
    }

    // CARD-2594. Keep paths and inherited values out of failure messages, even on a mismatch.
    private static bool SitesRow =>
        Environment.GetEnvironmentVariable("ANTIPHON_TEST_PHASE_GROUP_ID") is "CP-2" or "CP-4" or "CP-6"
        && Environment.GetCommandLineArgs().Contains("/*/*/ServerGitProcessTests/C2594_*");

    private static string ExpectedImage()
    {
        InProcessGitReads.Enabled.ShouldBeTrue();
        InProcessGitReads.ChildReadsSameRepository(new ProcessStartInfo("git")).ShouldBeTrue();
        if (!OperatingSystem.IsWindows()) return "git";

        var image = Antiphon.Checkpoints.CheckpointGitExecutable.Current();
        if (SitesRow)
        {
            string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MSYSTEM")).ShouldBeTrue();
            (Path.IsPathFullyQualified(image) && File.Exists(image) && Path.GetFileName(image) == "git.exe")
                .ShouldBeTrue("desktop credit requires an existing inner Git for Windows executable");
            var layout = new FileInfo(image).Directory?.Parent?.Name;
            (layout is "mingw64" or "ucrt64" or "clangarm64").ShouldBeTrue();
            Console.WriteLine("C2594 eligible cmd launcher, unique sibling " + layout);
        }
        return image;
    }

    private static void CheckImages(string direct, params (string Site, string Actual, string Expected)[] images)
    {
        string Kind(string name) => name == "git" ? "bare" : name == direct ? "direct" : "explicit";
        var observations = images.Select(i => i.Site + "=" + Kind(i.Actual) + " match=" + (i.Actual == i.Expected));
        var summary = string.Join(", ", observations);
        Console.WriteLine("C2594 " + summary);
        images.All(i => i.Actual == i.Expected).ShouldBeTrue(summary);
    }

    private sealed class Offer(ProcessStartInfo start)
    {
        public string Name { get; } = start.FileName;
        public string Cwd { get; } = start.WorkingDirectory;
        public ImmutableArray<string> Arguments { get; } = [.. start.ArgumentList];
        public bool Input { get; } = start.RedirectStandardInput;
        public bool Outputs { get; } = start.RedirectStandardOutput && start.RedirectStandardError && !start.UseShellExecute;
        public string? ChildPath { get; } = start.Environment.TryGetValue("PATH", out var path) ? path : null;
        public ImmutableDictionary<string, string?> Env { get; } = start.Environment
            .Where(p => p.Key.StartsWith("GIT_", StringComparison.Ordinal) || p.Key == "MSYSTEM")
            .ToImmutableDictionary(StringComparer.Ordinal);

        public void CheckMaintenance(int inherited)
        {
            (Env.GetValueOrDefault("GIT_CONFIG_COUNT") == (inherited + 2).ToString()).ShouldBeTrue();
            (Env.GetValueOrDefault("GIT_CONFIG_KEY_" + inherited) == "gc.auto"
                && Env.GetValueOrDefault("GIT_CONFIG_VALUE_" + inherited) == "0"
                && Env.GetValueOrDefault("GIT_CONFIG_KEY_" + (inherited + 1)) == "maintenance.auto"
                && Env.GetValueOrDefault("GIT_CONFIG_VALUE_" + (inherited + 1)) == "false").ShouldBeTrue();
        }
    }

    private sealed class LandingCapture(string? identity = null, Action<ProcessStartInfo>? configure = null,
        IOException? failure = null) : LandingGit(git: Options.Create(new GitSettings { IdentityFile = identity ?? "" }))
    {
        public List<Offer> Starts { get; } = [];

        protected override void ConfigureProcess(ProcessStartInfo start) => configure?.Invoke(start);

        protected override Process? StartProcess(ProcessStartInfo start)
        {
            Starts.Add(new Offer(start));
            if (failure is not null) throw failure;
            return null;
        }

        public Task BatchAsync(string cwd, CancellationToken ct) =>
            RunGitInputBytesAsync(cwd, ["cat-file", "--batch"], [], ct);
    }

    private static string[] FormatRead(LandingGitFixture fixture) =>
        ["check-ref-format", "refs/antiphon/progress/" + fixture.TaskId.ToString("N") + "/settlement-sync"];

    [Test]
    public async Task C2594_landing_selects_the_configured_child()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var fixture = new LandingGitFixture();
        var cwd = fixture.Repository;
        var direct = ExpectedImage();
        if (OperatingSystem.IsWindows() && direct != "git")
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(6));
            var alias = await fixture.Git.RunAsync(cwd,
                ["-c", "alias.c2594=!command -v sh >/dev/null && printf C2594_OK", "c2594"], deadline.Token);
            alias.Succeeded.ShouldBeTrue();
            (alias.Output.TrimEnd('\r', '\n') == "C2594_OK").ShouldBeTrue();
            Console.WriteLine("C2594 shell helper OK");
        }

        var probe = new LandingCapture();
        var format = await probe.RunAsync(cwd, FormatRead(fixture), ct);
        probe.Starts.Count.ShouldBe(0);
        format.Succeeded.ShouldBeTrue();

        var identity = Path.Combine(fixture.Root, "identity");
        await File.WriteAllTextAsync(identity, "[user]\nname=Test\nemail=test@example.invalid\n", ct);
        async Task<Offer> CaptureAsync(Action<ProcessStartInfo> configure, bool batch = false)
        {
            var git = new LandingCapture(identity, start =>
            {
                start.Environment["GIT_AUTHOR_NAME"] = "conflict";
                start.Environment.Remove("GIT_OPTIONAL_LOCKS");
                start.Environment.Remove("MSYSTEM");
                start.Environment.ContainsKey("MSYSTEM").ShouldBeFalse();
                configure(start);
            });
            var error = await Should.ThrowAsync<IOException>(() => batch
                ? git.BatchAsync(cwd, ct) : git.RunAsync(cwd, ["version"], ct));
            error.Message.ShouldBe("git_start_failed");
            var offer = git.Starts.ShouldHaveSingleItem();
            (offer.Cwd == cwd).ShouldBeTrue();
            offer.Arguments.SequenceEqual(batch ? new[] { "cat-file", "--batch" } : ["version"]).ShouldBeTrue();
            offer.Outputs.ShouldBeTrue();
            offer.Input.ShouldBe(batch);
            (offer.Env.GetValueOrDefault("GIT_CONFIG_GLOBAL") == identity).ShouldBeTrue();
            offer.Env.ContainsKey("GIT_AUTHOR_NAME").ShouldBeFalse();
            (offer.Env.GetValueOrDefault("GIT_TERMINAL_PROMPT") == "0").ShouldBeTrue();
            (offer.Env.GetValueOrDefault("GIT_OPTIONAL_LOCKS") == "0").ShouldBeTrue();
            offer.CheckMaintenance(0);
            return offer;
        }

        var normal = await CaptureAsync(_ => { });
        var input = await CaptureAsync(_ => { }, batch: true);
        var empty = await CaptureAsync(start =>
        {
            start.Environment["MSYSTEM"] = "";
            start.Environment.ContainsKey("MSYSTEM").ShouldBeTrue();
            (start.Environment["MSYSTEM"] == "").ShouldBeTrue();
        });
        var populated = await CaptureAsync(start =>
        {
            start.Environment["MSYSTEM"] = "MINGW64";
            (start.Environment["MSYSTEM"] == "MINGW64").ShouldBeTrue();
        });
        normal.Env.ContainsKey("MSYSTEM").ShouldBeFalse();
        (empty.Env.GetValueOrDefault("MSYSTEM") == "").ShouldBeTrue();
        (populated.Env.GetValueOrDefault("MSYSTEM") == "MINGW64").ShouldBeTrue();
        var substitute = Path.Combine(cwd, "substitute.exe");
        var explicitPath = await CaptureAsync(start => start.FileName = substitute);
        var upper = await CaptureAsync(start => start.FileName = "GIT");
        var extension = await CaptureAsync(start => start.FileName = "git.exe");
        var privatePath = await CaptureAsync(start => start.Environment["PATH"] = cwd);
        (privatePath.ChildPath == cwd).ShouldBeTrue();

        var sentinel = new IOException("start sentinel");
        var throwing = new LandingCapture(failure: sentinel);
        var thrown = await Should.ThrowAsync<IOException>(() => throwing.RunAsync(cwd, ["version"], ct));
        thrown.ShouldBeSameAs(sentinel);
        throwing.Starts.Count.ShouldBe(1);

        CheckImages(direct, ("normal", normal.Name, direct), ("stdin", input.Name, direct),
            ("empty", empty.Name, direct), ("populated", populated.Name, "git"),
            ("substitute", explicitPath.Name, substitute), ("upper", upper.Name, "GIT"),
            ("extension", extension.Name, "git.exe"), ("private PATH", privatePath.Name, direct));
    }

    private sealed class RunnerCapture(bool allow = false) : RunnerWorkspaceService.IInProcessGitStarter
    {
        private ProcessStartInfo? _probe;
        public List<string> Probes { get; } = [];
        public int Answers { get; private set; }
        public List<Offer> Starts { get; } = [];
        public bool SameInfo { get; private set; }

        public bool MayAnswerInProcess(ProcessStartInfo psi)
        {
            _probe = psi;
            Probes.Add(psi.FileName);
            return allow;
        }

        public void AnsweredInProcess(ProcessStartInfo psi) => Answers++;

        public Process? Start(ProcessStartInfo psi)
        {
            SameInfo = ReferenceEquals(psi, _probe);
            Starts.Add(new Offer(psi));
            return null;
        }
    }

    [Test]
    public async Task C2594_runner_selects_only_after_in_process_declines()
    {
        var direct = ExpectedImage();
        var expected = string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MSYSTEM")) ? direct : "git";
        var inherited = new ProcessStartInfo("git").Environment;
        var count = Convert.ToInt32(inherited.TryGetValue("GIT_CONFIG_COUNT", out var raw) ? raw : null);
        var seeded = count == 1 && inherited.TryGetValue("GIT_CONFIG_KEY_0", out var key) && key == "c2594.marker"
            && inherited.TryGetValue("GIT_CONFIG_VALUE_0", out var value) && value == "seed";
        if (SitesRow) seeded.ShouldBeTrue("checkpoint must supply the marker");
        Console.WriteLine("C2594 inherited marker present=" + seeded);

        await using var fixture = new LandingGitFixture();
        var cwd = fixture.Repository;
        var ct = TestContext.Current!.Execution.CancellationToken;
        var budget = TimeSpan.FromSeconds(6);
        var read = FormatRead(fixture);
        var allowing = new RunnerCapture(allow: true);
        var answer = await RunnerWorkspaceService.RunGitAsync(cwd, allowing.Start, budget, ct, read);
        answer.ExitCode.ShouldBe(0);
        (allowing.Probes.ShouldHaveSingleItem() == "git").ShouldBeTrue();
        allowing.Answers.ShouldBe(1);
        allowing.Starts.Count.ShouldBe(0);

        async Task<Offer> DeclineAsync(bool inspection)
        {
            var capture = new RunnerCapture();
            var error = await Should.ThrowAsync<PhoneHomeAdmissionException>(() => inspection
                ? RunnerWorkspaceService.RunInspectionGitAsync(cwd, capture.Start, budget, ct, read)
                : RunnerWorkspaceService.RunGitAsync(cwd, capture.Start, budget, ct, read));
            error.Code.ShouldBe(PhoneHomeProblemTypes.UnsupportedTarget);
            error.StatusCode.ShouldBe(409);
            error.Message.EndsWith("could not start: no process was created.", StringComparison.Ordinal).ShouldBeTrue();
            (capture.Probes.ShouldHaveSingleItem() == "git").ShouldBeTrue();
            capture.Answers.ShouldBe(0);
            capture.SameInfo.ShouldBeTrue();
            return capture.Starts.ShouldHaveSingleItem();
        }

        var ordinary = await DeclineAsync(false);
        var inspection = await DeclineAsync(true);
        ordinary.CheckMaintenance(count);
        for (var i = 0; i < count; i++)
        {
            (ordinary.Env.GetValueOrDefault("GIT_CONFIG_KEY_" + i) == inherited["GIT_CONFIG_KEY_" + i]).ShouldBeTrue();
            (ordinary.Env.GetValueOrDefault("GIT_CONFIG_VALUE_" + i) == inherited["GIT_CONFIG_VALUE_" + i]).ShouldBeTrue();
        }
        var isolated = inspection.Env;
        var device = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
        (isolated.GetValueOrDefault("GIT_CONFIG_COUNT") == "16").ShouldBeTrue();
        isolated.Values.Contains("c2594.marker").ShouldBeFalse();
        (isolated.GetValueOrDefault("GIT_CONFIG_GLOBAL") == device
            && isolated.GetValueOrDefault("GIT_CONFIG_SYSTEM") == device
            && isolated.GetValueOrDefault("GIT_CONFIG_NOSYSTEM") == "1").ShouldBeTrue();
        (isolated.GetValueOrDefault("GIT_NO_REPLACE_OBJECTS") == "1"
            && isolated.GetValueOrDefault("GIT_NO_LAZY_FETCH") == "1").ShouldBeTrue();
        (inspection.Arguments[0] == "--no-replace-objects").ShouldBeTrue();

        Directory.CreateDirectory(Path.Combine(cwd, ".git"));
        var gc = new RunnerCapture();
        var maintenance = new RunnerRepositoryMaintenance(cwd, new RunnerRepositoryActivity(),
            new FakeTimeProvider(), NullLogger.Instance, start: gc.Start);
        var report = (await maintenance.RunAsync(ct, force: true)).Repositories.ShouldHaveSingleItem();
        (report.Outcome, report.Reason).ShouldBe(("failed", "git"));
        var child = gc.Starts.ShouldHaveSingleItem();
        child.Arguments.SequenceEqual(["gc", "--prune=" + RunnerRepositoryMaintenance.Prune]).ShouldBeTrue();
        child.Env.Keys.Any(k => k.StartsWith("GIT_CONFIG_", StringComparison.Ordinal)).ShouldBeFalse();
        (child.Env.GetValueOrDefault("GIT_TERMINAL_PROMPT") == "0").ShouldBeTrue();
        CheckImages(direct, ("ordinary", ordinary.Name, expected), ("inspection", inspection.Name, expected),
            ("GC", child.Name, expected));
    }

    [Test]
    public void C2594_service_and_worktree_resolve_the_launched_info()
    {
        var root = RepositoryRoot();
        SyntaxNode Parse(string file) => CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(root, file)),
            new CSharpParseOptions(LanguageVersion.Preview)).GetRoot();
        var failures = new List<string>();
        foreach (var type in new[] { "GitService", "WorktreeManager" })
        {
            var methods = Parse("server/Infrastructure/Git/" + type + ".cs").DescendantNodes()
                .OfType<MethodDeclarationSyntax>().ToLookup(m => m.Identifier.ValueText);
            var names = type == "GitService" ? new[] { "RunGitAsync", "TryRunGitAsync" } : ["RunGitAsync"];
            foreach (var name in names)
            {
                var method = methods[name].Single();
                var site = type + "." + name + "/psi";
                var creation = method.DescendantNodes().OfType<VariableDeclaratorSyntax>()
                    .Single(v => v.Identifier.ValueText == "psi");
                (creation.Initializer?.Value is ObjectCreationExpressionSyntax created
                    && created.Type.ToString() == "ProcessStartInfo").ShouldBeTrue(site);
                var calls = method.DescendantNodes().OfType<InvocationExpressionSyntax>().ToArray();
                var start = calls.Single(c => LaunchTarget(c) == "psi");
                var maintenance = calls.Single(c => c.Expression.ToString() == "ServerGitProcess.DisableAutoMaintenance"
                    && c.ArgumentList.Arguments.Single().Expression.ToString() == "psi");
                var selections = calls.Where(c => c.Expression.ToString() == "GitExecutable.ApplyTo").ToArray();
                if (selections is not [var selection]
                    || selection.ArgumentList.Arguments.Single().Expression.ToString() != "psi"
                    || creation.SpanStart >= maintenance.SpanStart
                    || !PrecedesOnSamePath(maintenance, selection) || !PrecedesOnSamePath(selection, start)
                    || calls.Any(c => c.Expression.ToString() == "RepositoryChildJournal.BeginAsync"
                        && !PrecedesOnSamePath(selection, c)))
                    failures.Add(site + (selections.Length == 0 ? " missing" : " wrong target, count or order"));
            }
            if (type == "WorktreeManager")
            {
                var probe = methods["InProcessReadsEligible"].Single();
                probe.DescendantNodes().OfType<InvocationExpressionSyntax>()
                    .Count(c => c.Expression.ToString() == "GitExecutable.ApplyTo").ShouldBe(0);
                var info = probe.DescendantNodes().OfType<ObjectCreationExpressionSyntax>()
                    .Single(n => n.Type.ToString() == "ProcessStartInfo");
                info.ArgumentList!.Arguments.Single().Expression.GetFirstToken().ValueText.ShouldBe("git");
            }
        }
        failures.ShouldBeEmpty();

        // Parent PATH and cwd are shared with other tests. Inspect the lookup boundary without changing either.
        var apply = Parse("src/Antiphon.GitInProcess/GitExecutable.cs").DescendantNodes()
            .OfType<MethodDeclarationSyntax>().Single(m => m.Identifier.ValueText == "ApplyTo");
        var callsInApply = apply.DescendantNodes().OfType<InvocationExpressionSyntax>();
        var lookups = callsInApply.Where(c => c.Expression.ToString() == "Current").ToArray();
        lookups.Length.ShouldBe(1, "resolve per eligible launch");
        var lookup = apply.DescendantNodes().OfType<TryStatementSyntax>().Single();
        lookup.Block.Statements.Count.ShouldBe(1);
        lookup.Block.DescendantNodes().OfType<InvocationExpressionSyntax>().Single().ShouldBe(lookups[0]);
        lookup.Block.DescendantNodes().OfType<AssignmentExpressionSyntax>().Any(a =>
            a.Left is IdentifierNameSyntax && a.Right == lookups[0]).ShouldBeTrue();
        var fallback = lookup.Catches.Single();
        fallback.Filter.ShouldNotBeNull().FilterExpression.DescendantNodes().OfType<IdentifierNameSyntax>()
            .Select(n => n.Identifier.ValueText).ShouldContain("IOException");
        (fallback.Block.Statements is [ReturnStatementSyntax { Expression: null }] && lookup.Finally is null)
            .ShouldBeTrue("ordinary lookup failure must retain the original child name");
    }

    // D-2: GitTool (agent-supplied git) and the runner are deliberately excluded.
    private static readonly (string File, int Constructions, int Launches)[] Roster =
    [
        ("server/Infrastructure/Git/LandingGit.cs", 3, 2),
        ("server/Infrastructure/Git/GitService.cs", 2, 2),
        ("server/Infrastructure/Git/WorktreeManager.cs", 2, 1),
        ("server/Infrastructure/Git/CardFileRepository.cs", 1, 1),
        ("server/Application/Services/GitWorkspaceService.cs", 3, 2),
        ("server/Application/Services/DelegationWorktreeService.cs", 1, 1),
        ("server/Application/Services/DelegationWorkspaceResolver.cs", 1, 1),
        ("server/Infrastructure/Git/OrchestratorWorkspaceFactGatherer.cs", 1, 1),
        ("server/Application/Services/AgentTaskReplyService.cs", 1, 1),
        ("server/Infrastructure/ExternalChanges/ChangeDetectionService.cs", 1, 1),
    ];

    [Test]
    public void C1432_every_server_git_start_site_disables_auto_maintenance()
    {
        Roster.Sum(r => r.Constructions).ShouldBe(16, "thirteen launches plus three non-launching eligibility probes");
        Roster.Sum(r => r.Launches).ShouldBe(13, "T-1 names thirteen server git start sites");
        var root = RepositoryRoot();
        var missing = new List<string>();
        foreach (var (file, constructions, launches) in Roster)
        {
            var text = File.ReadAllText(Path.Combine(root, file));
            var audit = AuditStartSites(text, file);
            audit.Constructions.ShouldBe(constructions, file + " ProcessStartInfo constructions");
            audit.Launches.ShouldBe(launches, file + " actual launches (eligibility probes are separate)");
            missing.AddRange(audit.Failures);
        }
        missing.ShouldBeEmpty();
    }

    [Test]
    [Arguments("LandingGit.cs", "InProcessEligible")]
    [Arguments("WorktreeManager.cs", "InProcessReadsEligible")]
    [Arguments("GitWorkspaceService.cs", "InProcessReadsEligible")]
    public void C1432_scanner_accepts_a_non_launching_probe_and_two_guarded_launches(string file, string method)
    {
        var source = ScannerSource.Replace("InProcessEligible", method);
        var audit = AuditStartSites(source, file);
        audit.Constructions.ShouldBe(3);
        audit.Launches.ShouldBe(2);
        audit.Failures.ShouldBeEmpty();
    }

    [Test]
    [Arguments("ExecuteProcessAsync")]
    [Arguments("RunGitInputBytesAsync")]
    public void C1432_scanner_names_each_unguarded_launch(string method)
    {
        var target = method == "ExecuteProcessAsync" ? "start" : "input";
        var source = ScannerSource.Replace("ServerGitProcess.DisableAutoMaintenance(" + target + ");", "");
        var failures = ScanStartSites(source, "LandingGit.cs");
        failures.Count.ShouldBe(1);
        failures[0].ShouldContain(method);
    }

    [Test]
    public void C1432_scanner_rejects_a_third_unguarded_launch()
    {
        var source = ScannerSource.Replace("// extra site", "void ThirdLaunch() { var third = new ProcessStartInfo(\"git\"); Process.Start(third); }");
        var failures = ScanStartSites(source, "LandingGit.cs");
        failures.Count.ShouldBe(1);
        failures[0].ShouldContain("ThirdLaunch");
    }

    [Test]
    [Arguments("comment")]
    [Arguments("wrong-target")]
    [Arguments("late")]
    [Arguments("conditional")]
    [Arguments("reconfigured")]
    public void C1432_scanner_rejects_guards_that_do_not_protect_the_launch(string shape)
    {
        const string guard = "ServerGitProcess.DisableAutoMaintenance(start);";
        var replacement = shape switch
        {
            "comment" => "/* " + guard + " */",
            "wrong-target" => "ServerGitProcess.DisableAutoMaintenance(other);",
            "late" => "",
            "conditional" => "if (enabled) { " + guard + " }",
            _ => guard + " ConfigureProcess(start);",
        };
        var source = ScannerSource.Replace(guard, replacement);
        if (shape == "late") source = source.Replace("StartProcess(start);", "StartProcess(start); " + guard);
        var failures = ScanStartSites(source, "LandingGit.cs");
        failures.Count.ShouldBe(1);
        failures[0].ShouldContain("ExecuteProcessAsync/start");
    }

    [Test]
    [Arguments("LandingGit.cs", "InProcessEligible")]
    [Arguments("WorktreeManager.cs", "InProcessReadsEligible")]
    [Arguments("GitWorkspaceService.cs", "InProcessReadsEligible")]
    public void C1432_scanner_rejects_a_launching_probe(string file, string method)
    {
        foreach (var launch in new[] { "Process.Start(probe);", "StartProcess(probe);",
            "var child = new Process(); child.StartInfo = probe; child.Start();", "LaunchElsewhere(probe);", "saved = probe;" })
        {
            var source = ScannerSource.Replace("InProcessEligible", method)
                .Replace("ConfigureProcess(probe);", "ConfigureProcess(probe); " + launch);
            var failures = ScanStartSites(source, file);
            failures.Count.ShouldBe(1, launch);
            failures[0].ShouldContain(method);
            failures[0].ShouldContain("probe");
        }
    }

    // CARD-1776 gave the LandingGit probe ApplyIdentity so the probe and the child agree on
    // GIT_CONFIG_GLOBAL; CARD-1787 made the helper scrub the inherited git env first.
    // Keep witness source readable by check-os-witnesses, which rejects raw and interpolated strings.
    private const string IdentityHelper =
        @"void ApplyIdentity(ProcessStartInfo start) { if (_identityFile is null) return; ServerGitIdentity.ScrubInherited(start.Environment); start.Environment[""GIT_CONFIG_GLOBAL""] = _identityFile; }";

    private static string ProbeWithIdentity(string helper)
        => ScannerSource.Replace("ConfigureProcess(probe);", "ConfigureProcess(probe); ApplyIdentity(probe);")
            .Replace("// extra site", helper);

    [Test]
    public void C1776_scanner_accepts_the_land_probe_identity_helper()
    {
        var audit = AuditStartSites(ProbeWithIdentity(IdentityHelper), "LandingGit.cs");
        audit.Constructions.ShouldBe(3);
        audit.Launches.ShouldBe(2);
        audit.Failures.ShouldBeEmpty();
    }

    [Test]
    public void C1776_scanner_rejects_an_identity_helper_that_launches_or_escapes()
    {
        foreach (var leak in new[] { "Process.Start(start);", "StartProcess(start);", "saved = start;", "LaunchElsewhere(start);",
            "var child = new Process(); child.StartInfo = start; child.Start();" })
        {
            var helper = IdentityHelper.Replace("ServerGitIdentity.ScrubInherited", leak + " ServerGitIdentity.ScrubInherited");
            var failures = ScanStartSites(ProbeWithIdentity(helper), "LandingGit.cs");
            failures.Count.ShouldBe(1, leak);
            failures[0].ShouldContain("InProcessEligible/probe");
        }
    }

    [Test]
    public void C1776_scanner_rejects_an_identity_helper_it_cannot_inspect()
    {
        // Undeclared, overloaded, or allowed in a file whose probe never had one.
        ScanStartSites(ProbeWithIdentity(""), "LandingGit.cs").Count.ShouldBe(1);
        ScanStartSites(ProbeWithIdentity(IdentityHelper + " void ApplyIdentity(ProcessStartInfo a, bool b) { }"), "LandingGit.cs")
            .Count.ShouldBe(1);
        var other = ProbeWithIdentity(IdentityHelper).Replace("InProcessEligible", "InProcessReadsEligible");
        ScanStartSites(other, "WorktreeManager.cs").Count.ShouldBe(1);
    }

    private const string ScannerSource = @"class LandingGit {
    bool InProcessEligible() { var probe = new ProcessStartInfo(""git""); ConfigureProcess(probe); ServerGitProcess.DisableAutoMaintenance(probe); return InProcessGitReads.ChildReadsSameRepository(probe); }
    void ExecuteProcessAsync() { var start = new ProcessStartInfo(""git""); ConfigureProcess(start); ServerGitProcess.DisableAutoMaintenance(start); StartProcess(start); }
    void RunGitInputBytesAsync() { var input = new ProcessStartInfo(""git""); ConfigureProcess(input); ServerGitProcess.DisableAutoMaintenance(input); Process.Start(input); }
    // extra site
}";

    private static List<string> ScanStartSites(string text, string file)
        => AuditStartSites(text, file).Failures;

    private static (int Constructions, int Launches, List<string> Failures) AuditStartSites(string text, string file)
    {
        var missing = new List<string>();
        var tree = CSharpSyntaxTree.ParseText(text, new CSharpParseOptions(LanguageVersion.Preview));
        foreach (var error in tree.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error))
            missing.Add(file + ": invalid C# source: " + error);
        var starts = tree.GetRoot().DescendantNodes().OfType<ObjectCreationExpressionSyntax>()
            .Where(node => node.Type.ToString() is "ProcessStartInfo" or "System.Diagnostics.ProcessStartInfo").ToList();
        var launchCount = 0;
        var identityHelperInert = Path.GetFileName(file) == "LandingGit.cs" && IdentityHelperIsInert(tree.GetRoot());
        foreach (var start in starts)
        {
            var method = start.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault();
            var target = start.Parent switch
            {
                EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax variable } => variable.Identifier.ValueText,
                AssignmentExpressionSyntax assignment when assignment.Right == start => assignment.Left.ToString(),
                _ => null,
            };
            var site = file + ":" + LineOf(text, start.SpanStart) + " "
                + (method?.Identifier.ValueText ?? "<outside method>") + "/" + (target ?? "<unknown target>");
            if (method is null || target is null)
            {
                missing.Add(site + ": unrecognized construction ownership");
                continue;
            }
            var calls = method.DescendantNodes().OfType<InvocationExpressionSyntax>().ToList();
            if (target == "probe" && (Path.GetFileName(file), method.Identifier.ValueText) is
                ("LandingGit.cs", "InProcessEligible")
                or ("WorktreeManager.cs", "InProcessReadsEligible")
                or ("GitWorkspaceService.cs", "InProcessReadsEligible"))
            {
                // Only these exact constructions are allowed to be non-launching. Their shared
                // eligibility helper only inspects the executable and environment. Forbid launches
                // anywhere in each method, including through an aliased Process.StartInfo.
                var escapes = method.DescendantNodes().OfType<IdentifierNameSyntax>()
                    .Where(id => id.Identifier.ValueText == "probe")
                    .Any(id => !(id.Parent is MemberAccessExpressionSyntax member && member.Expression == id)
                        && !(id.Parent is ArgumentSyntax argument && argument.Parent?.Parent is InvocationExpressionSyntax call
                            && (call.Expression.ToString() is "ConfigureProcess" or "ServerGitProcess.DisableAutoMaintenance"
                                    or "InProcessGitReads.ChildReadsSameRepository"
                                    or "Antiphon.GitInProcess.InProcessGitReads.ChildReadsSameRepository"
                                || identityHelperInert && call.Expression.ToString() == "ApplyIdentity")));
                if (calls.Any(call => LaunchTarget(call) is not null) || escapes)
                    missing.Add(site + ": eligibility probe must never launch or escape to a launch helper");
                continue;
            }

            var launches = calls.Where(call => LaunchTarget(call) == target).ToList();
            launchCount += launches.Count;
            if (launches.Count != 1)
                missing.Add(site + ": expected one actual launch, found " + launches.Count);
            foreach (var launch in launches)
            {
                var configuration = calls.Where(call => call.Expression.ToString() == "ConfigureProcess"
                    && call.ArgumentList.Arguments.SingleOrDefault()?.Expression.ToString() == target).ToList();
                var guarded = calls.Any(call => call.Expression.ToString() == "ServerGitProcess.DisableAutoMaintenance"
                    && call.ArgumentList.Arguments.SingleOrDefault()?.Expression.ToString() == target
                    && PrecedesOnSamePath(call, launch)
                    && configuration.All(config => PrecedesOnSamePath(config, call)));
                if (!guarded)
                    missing.Add(site + ": missing own auto-maintenance guard after configuration and before " + launch.Expression);
            }
        }
        return (starts.Count, launchCount, missing);
    }

    // CARD-1776: the land probe may pass through ApplyIdentity only while that single helper
    // neither launches nor lets its parameter go anywhere but the receiver of a member access.
    private static bool IdentityHelperIsInert(SyntaxNode root)
    {
        var helpers = root.DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Where(method => method.Identifier.ValueText == "ApplyIdentity").ToList();
        if (helpers is not [{ ParameterList.Parameters: [var parameter] } helper]
            || ((SyntaxNode?)helper.Body ?? helper.ExpressionBody) is not { } body)
            return false;
        return !body.DescendantNodes().OfType<InvocationExpressionSyntax>().Any(call => LaunchTarget(call) is not null)
            && body.DescendantNodes().OfType<IdentifierNameSyntax>()
                .Where(id => id.Identifier.ValueText == parameter.Identifier.ValueText)
                .All(id => id.Parent is MemberAccessExpressionSyntax member && member.Expression == id);
    }

    private static bool PrecedesOnSamePath(InvocationExpressionSyntax before, InvocationExpressionSyntax after)
        => before.Parent is ExpressionStatementSyntax { Parent: BlockSyntax block }
            && before.SpanStart < after.SpanStart && after.Ancestors().Contains(block);

    private static string? LaunchTarget(InvocationExpressionSyntax call)
    {
        if (call.Expression is IdentifierNameSyntax { Identifier.ValueText: "StartProcess" }
            || call.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "StartProcess" })
            return call.ArgumentList.Arguments.FirstOrDefault()?.Expression.ToString();
        if (call.Expression is not MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Start" } member)
            return null;
        if (member.Expression.ToString() is "Process" or "System.Diagnostics.Process")
            return call.ArgumentList.Arguments.FirstOrDefault()?.Expression.ToString();
        return call.ArgumentList.Arguments.Count == 0 ? member.Expression + ".StartInfo" : null;
    }

    private static int LineOf(string text, int index) => text.AsSpan(0, index).Count('\n') + 1;

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Antiphon.sln")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("repository root not found");
    }

    private static async Task<string> ReadAsync(LandingGitFixture fixture, string key)
    {
        var result = await fixture.Git.RunAsync(fixture.Repository, ["config", "--get", key], CancellationToken.None);
        result.Succeeded.ShouldBeTrue(key);
        return result.Output.Trim();
    }
}
