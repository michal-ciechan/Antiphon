using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Antiphon.Nightly;
using Antiphon.Tests.Scripts.Nightly;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// CARD-1350. The prerequisite cases. C487_PrerequisiteGate runs in-process on NightlyTests.Run since W2-nightly S15 (it was
/// the scripts/test-nightly-tests.ps1 case); C487_PrerequisiteSettle on NightlyRun.Run since S19 (the nightly-run harness case).
/// C1391_LintGate (W2-nightly S12) ran the production entry scripts/nightly-tests.ps1 end to end on a seamed npm fixture;
/// since S17 it runs NightlyTests.Run in-process on the same fixture.
/// </summary>
[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class NightlyPrerequisiteTests
{
    private const string AntiphonProject = @"tests\Antiphon.Tests\Antiphon.Tests.csproj";
    private const string RunnerProject = @"tests\Antiphon.SessionRunner.Tests\Antiphon.SessionRunner.Tests.csproj";

    [Test]
    public void Selected_build_uses_preparation_roots()
    {
        CheckImpactBuild("selected", missingRoot: false);
        CheckImpactBuild(null, missingRoot: false);
        CheckImpactBuild("", missingRoot: false);
        CheckImpactBuild("clean", missingRoot: false);
        CheckImpactBuild("selected", missingRoot: true);
        CheckImpactBuild("selected", missingRoot: false, filterUnavailable: true);
        CheckImpactBuild("selected", missingRoot: false, omitRunnerOutput: true);

        using var invalid = new NightlyTestsWorld("rc-build-mode", copyProjects: false);
        invalid.Variable("ANTIPHON_RC_BUILD_MODE", "incremental");
        invalid.Run().Refusal.ShouldBe("invalid-rc-build-mode: expected clean or selected");
        invalid.Launcher.Launches.ShouldBeEmpty();
    }

    [Test]
    public void Selected_build_refuses_disabled_root_with_old_host()
        => CheckImpactBuild("selected", missingRoot: false, disabledRunnerRoot: true);

    [Test]
    public void Selected_build_refuses_incomplete_native_metadata()
    {
        using var world = NightlySelectionWorld.NpmWorld(out var npm, out _);
        world.Variable("ANTIPHON_RC_BUILD_MODE", "selected");
        world.Probe.PlatformName = "linux";
        var json = JsonNode.Parse(File.ReadAllText(world.PolicyPath))!;
        var gitRow = json["suites"]!["server-git"]!.AsObject();
        var assembly = gitRow["assembly"]!.GetValue<string>();
        gitRow.Remove("assembly");
        var hash = ExecutionPolicy.HashOf(json.ToJsonString());
        json["policyHash"] = hash;
        File.WriteAllText(world.PolicyPath, json.ToJsonString());

        const string mapping = "{4EC1651C-23F4-4981-ACA1-9722265A5ECA}.Debug|Any CPU.Build.0 = Debug|Any CPU";
        var solution = File.ReadAllLines(Path.Combine(NightlyPlanCases.Repo, "Antiphon.sln"));
        var disabled = solution.Where(line => line.Trim() == mapping).ShouldHaveSingleItem();
        var solutionPath = Path.Combine(world.Clone, "Antiphon.sln");
        File.WriteAllLines(solutionPath, solution.Where(line => line != disabled));
        var oldHost = WriteNativeOutputs(world, assembly, "old build");
        File.SetLastWriteTimeUtc(oldHost, DateTime.UnixEpoch.AddDays(1));

        string[] selected = ["antiphon", "server-git", "client"];
        var options = ImpactOptions(world, selected);
        world.Behaviour = launch => launch.FileName == "git" ? CleanSource(launch)
            : NightlyTestsWorld.Result(launch.Arguments.Contains(npm) ? 0 : 1);
        var result = NightlyTests.Run(options, world.Host(), NightlyTestsWorld.SeamedBindings());
        const string reason = "unresolved-suite-host:server-git";
        result.Reasons.ShouldContain(reason, "missing assembly must stop preparation before either build target");
        result.ExitCode.ShouldBe(1);
        result.Selected.ShouldBe(selected);
        result.PolicyHash.ShouldBe(hash);
        result.TestsPassed.ShouldBeFalse();
        result.CoverageComplete.ShouldBeFalse();
        var summary = NightlyTestsWorld.Summary(result);
        summary.GetProperty("outcome").GetString().ShouldBe("BUILD");
        summary.GetProperty("reasons").EnumerateArray().Select(r => r.GetString()).ShouldContain(reason);
        summary.GetProperty("selectedSuites").EnumerateArray().Select(s => s.GetString()).ShouldBe(selected);
        summary.GetProperty("policyHash").GetString().ShouldBe(hash);
        summary.GetProperty("testsPassed").GetBoolean().ShouldBeFalse();
        summary.GetProperty("coverageComplete").GetBoolean().ShouldBeFalse();
        world.Launcher.Launches.Where(l => l.FileName != "git" && !l.Arguments.Contains(npm)).ShouldBeEmpty(
            "only source checks and npm preparation may run before refusal");
        foreach (var file in new[] { "rc-preparation.slnf", "rc-build-prerequisite.json", "dispatch-schedule.json" })
            File.Exists(Path.Combine(options.LogRoot, file)).ShouldBeFalse(file);
        Directory.EnumerateFiles(options.LogRoot, "*.discovery.json").ShouldBeEmpty();

        // With the mapping enabled, vary just the host fields and preparation requirements in memory.
        File.WriteAllLines(solutionPath, solution);
        var policy = NightlyPolicy.Read(world.Clone, world.PolicyPath);
        var git = policy.Object.Suites["server-git"];
        var project = git.Project;
        string Logs(string name) => Directory.CreateDirectory(world.Fixture.PathOf(name)).FullName;
        void Refuse(string name, string id = "server-git")
        {
            var logs = Logs(name);
            Should.Throw<NightlyRefusal>(() => RcPrerequisiteBuild.Plan(world.Clone, logs, policy, [id], [id], true), name)
                .Message.ShouldBe("unresolved-suite-host:" + id, name);
            File.Exists(Path.Combine(logs, "rc-preparation.slnf")).ShouldBeFalse(name);
        }

        Refuse("sole");
        git.Assembly = " ";
        Refuse("blank");
        git.Assembly = assembly;
        git.Project = "";
        Refuse("missing-project");
        git.Project = project;
        git.Assembly = "path/" + assembly;
        Refuse("path-like");
        git.Assembly = "Other.Tests";
        Refuse("mismatch");
        policy.Object.Suites["e2e"].Assembly = "";
        Refuse("required-manual", "e2e");

        git.Assembly = "";
        git.Requires = ["unknown-preparation"];
        Refuse("before-fallback");
        git.Assembly = assembly;
        var root = new RcPrerequisiteRoot("server-git", project, assembly);
        var fallback = RcPrerequisiteBuild.Plan(world.Clone, Logs("fallback"), policy, ["server-git"], [], true);
        fallback.FallbackReason.ShouldBe("unresolved-preparation-suite:server-git");
        fallback.Target.ShouldBe("Antiphon.sln");
        fallback.Roots.ShouldBe([root]);

        git.Requires = [];
        var valid = Should.NotThrow(() => RcPrerequisiteBuild.Plan(world.Clone, Logs("manual"), policy,
            ["server-git", "e2e", "client", "scripts"], ["server-git"], true));
        valid.Roots.ShouldBe([root]);
        valid.UsesFilter.ShouldBeTrue();
        FilterProjects(valid.Target).ShouldBe([project.Replace('/', '\\')]);
        var mixedCase = Should.NotThrow(() => RcPrerequisiteBuild.Plan(world.Clone, Logs("mixed-case"), policy,
            ["server-git", "ClIeNt", "ScRiPtS"], ["server-git"], true));
        mixedCase.Roots.ShouldBe([root]);

        git.Assembly = "";
        var other = RcPrerequisiteBuild.Plan(world.Clone, Logs("non-impact"), policy, ["server-git"], [], false);
        other.FallbackReason.ShouldBe("selected-build-requires-rc-impact");
        other.Roots.ShouldBeEmpty();
    }

    [Test]
    public async Task Selected_source_proof_refuses_hidden_test_edits()
    {
        using var repo = new ScratchGitRepo("rc-source-proof");
        const string source = "ExampleTests.cs";
        const string original = "class ExampleTests {}\n";
        await repo.CommitFileAsync(source, original);
        var sha = (await repo.GitReadAsync("rev-parse", "HEAD")).Trim();
        var host = NightlyHost.Production(TextWriter.Null, TextWriter.Null);
        RcPrerequisiteBuild.AssertSource(host, repo.Path, sha);

        foreach (var flag in new[] { "skip-worktree", "assume-unchanged" })
        {
            await repo.GitAsync("update-index", "--" + flag, source);
            await File.WriteAllTextAsync(Path.Combine(repo.Path, source), "class DifferentTests {}\n");
            (await repo.GitReadAsync("status", "--porcelain=v1")).ShouldBeEmpty(flag);
            Should.Throw<NightlyRefusal>(() => RcPrerequisiteBuild.AssertSource(host, repo.Path, sha), flag)
                .Message.ShouldBe("rc-build-source-index:indexed_path_hidden");
            await repo.GitAsync("update-index", "--no-" + flag, source);
            await File.WriteAllTextAsync(Path.Combine(repo.Path, source), original);
            RcPrerequisiteBuild.AssertSource(host, repo.Path, sha);
        }
    }

    [Test]
    public void Selected_discovery_and_execution_use_validated_dll_with_stale_apphost()
        => CheckImpactBuild("selected", missingRoot: false, staleApphost: true);

    private static NightlyLaunchResult CleanSource(NightlyLaunch launch) =>
        new() { ExitCode = 0, StandardOutputText = launch.Arguments.Contains("rev-parse") ? NightlyTestsWorld.Sha : "" };

    private static void CheckImpactBuild(string? mode, bool missingRoot, bool omitRunnerOutput = false,
        bool disabledRunnerRoot = false, bool staleApphost = false, bool filterUnavailable = false)
    {
        using var world = NightlySelectionWorld.NpmWorld(out _, out _);
        world.Variable("ANTIPHON_RC_BUILD_MODE", mode);
        world.Probe.PlatformName = "linux";
        var solution = File.ReadAllText(Path.Combine(NightlyPlanCases.Repo, "Antiphon.sln"));
        if (missingRoot) solution = solution.Replace(RunnerProject, @"tests\other\other.csproj", StringComparison.Ordinal);
        if (disabledRunnerRoot)
        {
            const string mapping = "{88A7299E-A9D5-4CAD-8524-E15741074EFE}.Debug|Any CPU.Build.0 = Debug|Any CPU";
            solution.ShouldContain(mapping);
            solution = string.Join('\n', solution.Split('\n').Where(line => !line.Contains(mapping, StringComparison.Ordinal)));
            var oldAssembly = WriteNativeOutputs(world, "Antiphon.SessionRunner.Tests", "old build");
            File.SetLastWriteTimeUtc(oldAssembly, DateTime.UnixEpoch.AddDays(1));
        }
        var staleExe = Path.ChangeExtension(NativeAssembly(world, "Antiphon.Tests"), ".exe");
        if (staleApphost)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(staleExe)!);
            File.WriteAllText(staleExe, "stale apphost");
        }
        File.WriteAllText(Path.Combine(world.Clone, "Antiphon.sln"), solution);
        var options = ImpactOptions(world, ["antiphon", "session-runner", "client"]);

        var order = new List<string>();
        var antiphon = NativePass("uid-antiphon", "SampleClass");
        var runner = NativePass("uid-runner", "CarriedClass");
        world.Behaviour = launch =>
        {
            var argv = launch.Arguments;
            if (launch.FileName == "git")
                return CleanSource(launch);
            if (argv[0] == "build")
            {
                order.Add("dotnet build");
                foreach (var project in argv[1].EndsWith(".slnf", StringComparison.Ordinal) ? FilterProjects(argv[1]) : [AntiphonProject, RunnerProject])
                {
                    if ((omitRunnerOutput || disabledRunnerRoot) && project == RunnerProject) continue;
                    var assembly = project.Split('\\')[1];
                    WriteNativeOutputs(world, assembly, assembly);
                }
                return NightlyTestsWorld.Result(0);
            }
            if (argv[0] == "exec" || launch.FileName == staleExe)
            {
                if (argv.Contains("test-client"))
                {
                    order.Add("run client");
                    return antiphon(launch);
                }
                var hostPath = argv[0] == "exec" ? argv[1] : launch.FileName;
                File.Exists(hostPath).ShouldBeTrue("the selected host must exist before dispatch opens it");
                var assembly = Path.GetFileNameWithoutExtension(hostPath);
                order.Add((argv.Contains("--list-tests") ? "discover " : "run ") + assembly);
                return (assembly == "Antiphon.Tests" ? antiphon : runner)(launch);
            }
            var command = string.Join(" ", argv);
            foreach (var step in new[] { "install", "run build", "run lint" })
                if (Regex.IsMatch(command, "(^| )" + step + "($| )")) order.Add(step);
            return NightlyTestsWorld.Result(0);
        };

        var logs = options.LogRoot;
        if (filterUnavailable) Directory.CreateDirectory(Path.Combine(logs, "rc-preparation.slnf"));
        var host = world.Host();
        host.Variables("ANTIPHON_RC_BUILD_MODE").ShouldBe(mode);
        var result = NightlyTests.Run(options, host, NightlyTestsWorld.SeamedBindings());
        if (missingRoot || disabledRunnerRoot)
        {
            result.Reasons.ShouldContain("unresolved-solution-root:session-runner:tests/Antiphon.SessionRunner.Tests/Antiphon.SessionRunner.Tests.csproj",
                "a missing or disabled Debug build mapping cannot be satisfied by an existing host");
            result.TestsPassed.ShouldBeFalse();
            order.ShouldBe(["install", "run build", "run lint"]);
            File.Exists(Path.Combine(logs, "dispatch-schedule.json")).ShouldBeFalse();
            return;
        }
        var build = world.Launcher.Launches.Where(l => l.Arguments.FirstOrDefault() == "build").ShouldHaveSingleItem();
        var filtered = mode == "selected" && !filterUnavailable;
        Path.GetExtension(build.Arguments[1]).ShouldBe(filtered ? ".slnf" : ".sln",
            "selected Impact must build the preparation roots even when the selection excludes a suite from execution");
        if (filtered)
        {
            build.Arguments.ShouldContain("-p:Platform=Any CPU");
            FilterProjects(build.Arguments[1]).ShouldBe([AntiphonProject, RunnerProject]);
            using var document = JsonDocument.Parse(File.ReadAllText(build.Arguments[1]));
            var path = document.RootElement.GetProperty("solution").GetProperty("path").GetString()!;
            Path.GetFullPath(path, logs).ShouldBe(Path.Combine(world.Clone, "Antiphon.sln"));
        }
        else if (filterUnavailable)
            build.Arguments.ShouldBe(["build", "Antiphon.sln", "-c", "Debug", "--nologo", "-p:Platform=Any CPU"]);
        else build.Arguments.ShouldBe(["build", "Antiphon.sln", "-c", "Debug", "--nologo"]);
        if (mode == "selected")
        {
            using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(logs, "rc-build-prerequisite.json")));
            var receipt = document.RootElement;
            receipt.GetProperty("argv").EnumerateArray().Select(a => a.GetString()).ShouldBe(build.Arguments);
            receipt.GetProperty("effectiveMode").GetString().ShouldBe(filtered ? "selected" : "clean");
            receipt.GetProperty("fallbackReason").GetString().ShouldBe(filtered ? "" : "solution-filter-unavailable");
            receipt.GetProperty("exitCode").GetInt32().ShouldBe(0);
            receipt.GetProperty("verifiedPreparation").GetBoolean().ShouldBe(filtered && !omitRunnerOutput);
        }
        else File.Exists(Path.Combine(logs, "rc-build-prerequisite.json")).ShouldBeFalse();
        if (omitRunnerOutput)
        {
            result.TestsPassed.ShouldBeFalse();
            result.Reasons.ShouldContain("rc-build-output-missing:session-runner:Antiphon.SessionRunner.Tests.dll");
            order.ShouldBe(["install", "run build", "run lint", "dotnet build"]);
            File.Exists(Path.Combine(logs, "dispatch-schedule.json")).ShouldBeFalse();
            return;
        }
        result.TestsPassed.ShouldBeTrue(string.Join(", ", result.Reasons) + "\n" + world.Fixture.Error);
        // A suite with no test project (client) always runs under an Impact class selection (RcImpactSelection.SelectChunks).
        order.ShouldBe(["install", "run build", "run lint", "dotnet build", "discover Antiphon.Tests", "discover Antiphon.SessionRunner.Tests", "run Antiphon.Tests", "run client"]);
        if (staleApphost)
        {
            File.ReadAllText(staleExe).ShouldBe("stale apphost");
            var dll = NativeAssembly(world, "Antiphon.Tests");
            world.Launcher.Launches.Count(l => l.FileName == staleExe).ShouldBe(0,
                "discovery and execution must both bypass the stale apphost beside the validated DLL");
            var launches = world.Launcher.Launches.Where(l => l.Arguments.Take(2).SequenceEqual(["exec", dll])).ToArray();
            launches.Length.ShouldBe(2);
            foreach (var launch in launches) Path.GetFileNameWithoutExtension(launch.FileName).ShouldBe("dotnet");
            launches[0].Arguments.ShouldContain("--list-tests");
            launches[1].Arguments.ShouldContain("--report-trx");
            using var discovery = JsonDocument.Parse(File.ReadAllText(Path.Combine(logs, "antiphon-profile.discovery.json")));
            discovery.RootElement.GetProperty("assemblyHash").GetString()
                .ShouldBe(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(dll))));
        }
        using var schedule = JsonDocument.Parse(File.ReadAllText(Path.Combine(logs, "dispatch-schedule.json")));
        schedule.RootElement.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("suite").GetString()).ShouldBe(["antiphon", "client"]);
        File.Exists(Path.Combine(logs, "session-runner-profile.discovery.json")).ShouldBeTrue();
    }

    private static NightlyTestsOptions ImpactOptions(NightlyTestsWorld world, string[] suites)
    {
        // The digest-bound attempt selects a class only in antiphon. Other hosts still require preparation.
        var request = NightlySelectionWorld.SelectionFixture(world.Fixture, mode: "Impact", impactJson: JsonSerializer.Serialize(new
        {
            ok = true,
            mode = "release-uncapped",
            schema = 1,
            complete = true,
            classes = new[] { new { @class = "Ns.SampleClass", project = "tests/Antiphon.Tests" } },
        }));
        return world.Options(o =>
        {
            o.Suites = suites;
            o.LogRoot = world.Fixture.PathOf("run logs");
            o.ReleaseRoot = request.ReleaseRoot!;
            o.CandidateId = request.CandidateId!;
            o.RunId = request.RunId!;
            o.Profile = request.Profile!;
            o.ExpectedSha = request.CandidateSha!;
            o.GitRef = request.CandidateRef!;
            o.TimingRoot = request.TimingRoot!;
            o.SelectionMode = request.SelectionMode!;
            o.SelectionAttemptPath = request.SelectionAttemptPath!;
            o.SelectionAttemptDigest = request.SelectionAttemptDigest!;
            o.SelectionPath = request.SelectionPath!;
            o.SelectionDigest = request.SelectionDigest!;
            o.ImpactSelectionPath = request.ImpactSelectionPath!;
        });
    }

    private static string NativeAssembly(NightlyTestsWorld world, string assembly) =>
        Path.Combine(world.Clone, "tests", assembly, "bin", "Debug", "net9.0", assembly + ".dll");

    private static string WriteNativeOutputs(NightlyTestsWorld world, string assembly, string content)
    {
        var dll = NativeAssembly(world, assembly);
        Directory.CreateDirectory(Path.GetDirectoryName(dll)!);
        foreach (var extension in new[] { ".dll", ".deps.json", ".runtimeconfig.json" })
            File.WriteAllText(Path.ChangeExtension(dll, extension), content);
        return dll;
    }

    private static string[] FilterProjects(string path)
    {
        using var filter = JsonDocument.Parse(File.ReadAllText(path));
        return filter.RootElement.GetProperty("solution").GetProperty("projects").EnumerateArray().Select(p => p.GetString()!).ToArray();
    }

    private static Func<NightlyLaunch, NightlyLaunchResult> NativePass(string uid, string className) =>
        NightlyTestsWorld.C487NativePass([new NightlyTrxRow(uid, "Ns." + className, "Runs")], [new NightlyTestNode(uid, className, "Runs", "Ns")]);

    /// <summary>A failed npm build is a prerequisite. Later steps must not run, and the summary must not claim the tests passed.</summary>
    [Test]
    public void C487_PrerequisiteGate()
    {
        using var world = NightlySelectionWorld.NpmWorld(out _, out _);
        world.Behaviour = launch => NightlyTestsWorld.Result(Regex.IsMatch(string.Join(" ", launch.Arguments), "(^| )run build($| )") ? 2 : 0, "");
        var result = world.Run(o => o.Suites = ["client"]);
        var launches = world.Launcher.Launches.Select(l => string.Join(" ", l.Arguments)).ToArray();
        var sawInstall = launches.Any(j => Regex.IsMatch(j, "(^| )install($| )"));
        var sawBuild = launches.Any(j => Regex.IsMatch(j, "(^| )run build($| )"));
        var sawLater = launches.Any(j => Regex.IsMatch(j, "(^| )run lint($| )") || Regex.IsMatch(j, @"Antiphon\.sln") || Regex.IsMatch(j, "(^| )test-client( |$)"));
        var summary = NightlyTestsWorld.Summary(result);
        var hasSummary = summary.ValueKind == JsonValueKind.Object;
        var reasons = NightlyTestsWorld.SummaryReasons(result);
        var reason = reasons.Contains("prerequisite-failed:npm run build", StringComparer.Ordinal);
        var summaryPass = hasSummary && summary.GetProperty("testsPassed").GetBoolean();
        var summaryComplete = hasSummary && summary.GetProperty("coverageComplete").GetBoolean();
        var rows = new NightlyCaseRows();
        rows.Check(sawInstall && sawBuild && !sawLater && result.ExitCode != 0 && !result.TestsPassed && hasSummary && !summaryPass && !summaryComplete && reason,
            "C487 prerequisite npm build stops the pipeline and summary testsPassed is false",
            "install=" + sawInstall + " build=" + sawBuild + " later=" + sawLater + " exit=" + result.ExitCode + " pass=" + result.TestsPassed + " summaryPass=" + (hasSummary ? summaryPass.ToString() : "missing")
            + " reasons=" + string.Join(",", reasons));
        rows.ShouldAllPass(1);
    }

    /// <summary>
    /// In-process since W2-nightly S19 (was the scripts/test-nightly-run.ps1 case, on NightlyRun.Run): a child that exits
    /// nonzero while summary.json still says testsPassed must not leave that success flag settled beside last-run.json.
    /// </summary>
    [Test]
    public void C487_PrerequisiteSettle()
    {
        using var w = new NightlyRunWorld("c487-settle");
        w.Clock = NightlyRunWorld.At("2026-09-17T23:35:00Z");
        w.Behaviour = NightlyRunWorld.TestsHop(NightlyRunWorld.C545Summary(true), 2);
        var result = w.Run(o => { o.NoSync = true; o.NoReport = false; o.RunId = "c545-npm-build-failed-" + Guid.NewGuid().ToString("N")[..8]; });
        var last = w.OutLines[^1];
        using var record = JsonDocument.Parse(last);
        var summaryPath = record.RootElement.GetProperty("summaryPath").GetString() ?? "";
        var summaryPassed = true;
        if (summaryPath.Length > 0 && File.Exists(summaryPath))
        {
            using var summary = JsonDocument.Parse(File.ReadAllText(summaryPath));
            summaryPassed = summary.RootElement.GetProperty("testsPassed").GetBoolean();
        }
        var recordPassed = record.RootElement.GetProperty("testsPassed").GetBoolean();
        var statePassed = NightlyRunWorld.Json(w.LastRunPath) is { } state && state.GetProperty("testsPassed").GetBoolean();
        var rows = new NightlyCaseRows();
        rows.Check(!recordPassed && !statePassed && !summaryPassed, "C487 prerequisite settle summary testsPassed matches last-run",
            "exit=" + result.ExitCode + " record=" + recordPassed + " state=" + statePassed + " summary=" + summaryPassed + " path=" + summaryPath);
        rows.ShouldAllPass(1);
    }

    private sealed record LintRun(int ExitCode, bool TestsPassed, bool CoverageComplete, string[] Reasons, string Launches, string Output);

    /// <summary>
    /// New-C1341NpmFixture and Write-C1391LintSeams, in-process since W2-nightly S17 (the entry scripts/nightly-tests.ps1 is
    /// deleted): a clone with the policy, a stub per policy project and a client directory; npm.cmd under a "Program Files"
    /// directory first on PATH (NightlySelectionWorld.NpmWorld); a launcher that records each launch's file and argv and fails
    /// "run lint". Then NightlyTests.Run for the client suite under the profile, read back from its summary; the exit is the
    /// command's.
    /// </summary>
    private static LintRun RunLintFixture(string profile)
    {
        using var world = NightlySelectionWorld.NpmWorld(out _, out _);
        world.Behaviour = launch => NightlyTestsWorld.Result(Regex.IsMatch(string.Join(" ", launch.Arguments), "(^| )run lint($| )") ? 2 : 0, "");
        var result = world.Run(o =>
        {
            o.Suites = ["client"];
            o.Profile = profile;
            o.RunId = "c1391-" + profile + "-" + Guid.NewGuid().ToString("N")[..8];
        });
        var launches = string.Join("\n", world.Launcher.Launches.Select(l => JsonSerializer.Serialize(new { file = l.FileName, args = l.Arguments })));
        var summary = NightlyTestsWorld.Summary(result);
        if (summary.ValueKind != JsonValueKind.Object) return new LintRun(result.ProcessExitCode, false, false, [], launches, world.Fixture.Out + "\n" + world.Fixture.Error);
        return new LintRun(result.ProcessExitCode, summary.GetProperty("testsPassed").GetBoolean(), summary.GetProperty("coverageComplete").GetBoolean(),
            NightlyTestsWorld.SummaryReasons(result), launches, world.Fixture.Out + "\n" + world.Fixture.Error);
    }
    /// <summary>
    /// W2-nightly S12 (was the scripts/test-nightly-tests.ps1 case): nightly keeps dotnet and the client suite after lint
    /// fails; every other profile stops.
    /// </summary>
    [Test]
    public void C1391_LintGate()
    {
        var nightly = RunLintFixture("nightly");
        var nightlySln = Regex.IsMatch(nightly.Launches, @"Antiphon\.sln");
        var nightlySuite = nightly.Launches.Contains("\"test-client\"", StringComparison.Ordinal);
        var nightlyReason = nightly.Reasons.Contains("client-lint-failed", StringComparer.Ordinal);
        var nightlyPrereq = nightly.Reasons.Contains("prerequisite-failed:client lint", StringComparer.Ordinal);
        var nightlyOk = nightly.ExitCode != 0 && !nightly.TestsPassed && !nightly.CoverageComplete && nightlyReason && !nightlyPrereq && nightlySln && nightlySuite;

        var rc = RunLintFixture("rc");
        var rcSln = Regex.IsMatch(rc.Launches, @"Antiphon\.sln");
        var rcSuite = rc.Launches.Contains("\"test-client\"", StringComparison.Ordinal);
        var rcReason = rc.Reasons.Contains("prerequisite-failed:client lint", StringComparer.Ordinal);
        var rcNightlyReason = rc.Reasons.Contains("client-lint-failed", StringComparer.Ordinal);
        var rcOk = rc.ExitCode != 0 && !rc.TestsPassed && rcReason && !rcNightlyReason && !rcSln && !rcSuite;
        var rows = new NightlyCaseRows();
        rows.Check(nightlyOk && rcOk, "C1391 nightly lint continues and rc lint stops",
            "nightly=" + nightlyOk + " exit=" + nightly.ExitCode + " reason=" + nightlyReason + " prereq=" + nightlyPrereq + " sln=" + nightlySln + " suite=" + nightlySuite
            + " reasons=" + string.Join(",", nightly.Reasons) + " rc=" + rcOk + " rcExit=" + rc.ExitCode + " rcReason=" + rcReason + " rcSln=" + rcSln + " rcSuite=" + rcSuite
            + " rcReasons=" + string.Join(",", rc.Reasons) + (nightlyOk && rcOk ? "" : "\n" + nightly.Output + "\n" + rc.Output));
        rows.ShouldAllPass(1);
    }
}
