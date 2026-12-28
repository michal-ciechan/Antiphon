using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Antiphon.Checkpoints;
using Antiphon.Nightly;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Tests.Scripts.Nightly;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// Ordinary builds carry a constant SourceRevisionId so a new commit changes no compile input.
/// Only a build whose binary is deployed and compared to a SHA passes -p:SourceRevisionId.
/// </summary>
[Category("Unit")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class SourceRevisionStampContractTests
{
    private const string ProbeSha = "0123456789abcdef0123456789abcdef01234567";

    private static readonly Regex DeployInvocation = new(
        @"dotnet\s+(build|pack|publish)\b(?<args>[^\r\n;]*)",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    [Test]
    public void Ordinary_builds_never_read_git_for_the_stamp()
    {
        var props = XDocument.Parse(DockerStackDocuments.Read("Directory.Build.props"));
        props.Descendants("Target").ShouldBeEmpty("a props target would run in every project");
        props.Descendants("Exec").ShouldBeEmpty();
        var revision = props.Descendants("SourceRevisionId").ShouldHaveSingleItem();
        revision.Value.ShouldBe("unknown");
        ((string?)revision.Attribute("Condition")).ShouldBe("'$(SourceRevisionId)' == ''");
        // obj/<name>.sourcelink.json carries the HEAD SHA and is a compile input.
        var sourceLink = props.Descendants("EnableSourceLink").ShouldHaveSingleItem();
        sourceLink.Value.ShouldBe("false");
        sourceLink.Attribute("Condition").ShouldBeNull();
        XDocument.Parse(DockerStackDocuments.Read("Directory.Build.targets"))
            .Descendants("SourceRevisionId").ShouldBeEmpty();
    }

    // Unit 39 of 2026-11-22-remaining-ps1-to-csharp.md: the census was scripts/test-source-revision-stamp.ps1 (deleted); it is
    // SourceRevisionStampAudit in the core now, read with the core's PowerShell reader. The stamped builds are C# (units 10, 30,
    // 36, 37: NightlyWatchdogDeploy, DaemonSupervisor, PhoneHomeRunnerStart, DevAspire and the dev stack, pinned by their tests),
    // so every remaining PowerShell surface must build nothing unstamped; scripts/run-daemon.ps1, a launcher, is still scanned.
    [Test]
    public void Deployed_builds_stamp_head()
    {
        var surfaces = SourceRevisionStampAudit.Surfaces(DockerStackDocuments.RepoRoot);
        surfaces.ShouldContain("scripts/run-daemon.ps1");
        surfaces.ShouldAllBe(surface => SourceRevisionStampAudit.SurfaceName.IsMatch(Path.GetFileName(surface)));
        SourceRevisionStampAudit.Audit(DockerStackDocuments.RepoRoot).ShouldBeEmpty("unstamped PowerShell product builds");
    }

    [Test]
    [Arguments("comment", "dotnet build server # -p:SourceRevisionId=$sourceRevision")]
    [Arguments("quoted", "Invoke-Expression \"dotnet publish server\"")]
    [Arguments("child", "Start-Process pwsh -ArgumentList \"-Command\", \"dotnet publish server\"")]
    [Arguments("detached", "Start-Process dotnet -ArgumentList \"publish server\"")]
    [Arguments("forwarded", "& \"./build-slot.ps1\" -Label fixture -- dotnet build -p:SourceRevisionId=$sourceRevision")]
    [Arguments("logged", "dotnet pack server; Write-Host \"-p:SourceRevisionId=$sourceRevision\"")]
    [Arguments("literal", "dotnet build server '-p:SourceRevisionId=$sourceRevision'")]
    [Arguments("splat", "$buildArgs = @(\"build\", \"server\"); if ($false) { $buildArgs += \"-p:SourceRevisionId=$sourceRevision\" }; dotnet @buildArgs")]
    public void PowerShell_census_rejects_stamp_decoys(string decoy, string text) =>
        SourceRevisionStampAudit.Unstamped(text).Count.ShouldBe(1, decoy);

    [Test]
    public void PowerShell_census_accepts_the_stamped_forms()
    {
        const string accepted = """
            dotnet build server "-p:SourceRevisionId=$sourceRevision"
            Invoke-Expression 'dotnet publish server -p:SourceRevisionId=$sourceRevision'
            $buildArgs = @('build', 'server')
            $buildArgs += "-p:SourceRevisionId=$sourceRevision"
            dotnet @buildArgs
            Start-Process dotnet -ArgumentList @('publish', 'server', "-p:SourceRevisionId=$sourceRevision")
            & './build-slot.ps1' -Label fixture -- dotnet build "-p:SourceRevisionId=$sourceRevision"
            Open-Tab 'server' 'server' 'dotnet run "-p:SourceRevisionId=$sourceRevision"'
            if ($false) { dotnet build example }
            Write-Host "dotnet build example"
            dotnet run --no-build
            """;
        SourceRevisionStampAudit.Unstamped(accepted).ShouldBeEmpty();
        SourceRevisionStampAudit.Builds(accepted).Count.ShouldBe(6, "six real fixture builds");
    }

    [Test]
    public void PowerShell_census_refuses_text_it_cannot_read() =>
        Should.Throw<InvalidDataException>(() => SourceRevisionStampAudit.Builds("dotnet build \"unterminated"));

    [Test]
    public void Docker_and_package_builds_stamp_source_revision()
    {
        var unstamped = new List<string>();
        foreach (var relative in PackagingSurfaces())
        {
            var text = DockerStackDocuments.Read(relative);
            foreach (Match match in DeployInvocation.Matches(text))
            {
                if (match.Index > 0 && match.Value.Length > 0 && text[match.Index - 1] is '\'' or '"' or '`')
                    continue;
                var invocation = match.Value.Trim();
                // EchoGateway restores the already-published packages. It is not an Antiphon deploy binary.
                if (invocation.Contains("samples/EchoGateway", StringComparison.Ordinal))
                    continue;
                if (!invocation.Contains("SourceRevisionId", StringComparison.Ordinal))
                    unstamped.Add(relative + ": " + invocation);
            }
        }

        unstamped.ShouldBeEmpty("a deploy build without SourceRevisionId ships an unstamped binary");
    }

    [Test]
    public void Restart_apphost_refuses_an_unstamped_server()
    {
        // Unit 31 of 2026-11-22-remaining-ps1-to-csharp.md: the restart is the restart-apphost command (scripts/restart-apphost.ps1
        // is its launcher); AppHostRestartTests.A_different_loaded_sha_is_exit_5_with_the_lock_kept_and_the_child_left_running runs it.
        var restart = DockerStackDocuments.Read("scripts/lib/Antiphon.Nightly/AppHostRestart.cs");
        // CARD-0427: the relaunch is the logon task, whose autostart-apphost runs the stamped dev-aspire below; the restart never
        // starts a launch of its own (AppHostRestartTaskHandoffTests.Relaunch_starts_the_apphost_task_and_never_the_cli runs it).
        // Whatever launched, exit 5 refuses a server whose /api/version does not name the intended SHA.
        restart.ShouldNotContain("StartCli(");
        DockerStackDocuments.Read("scripts/lib/Antiphon.Nightly/AppHostAutostart.cs").ShouldContain("devAspire(new DevAspireOptions");
        restart.ShouldContain("return 5;");
        restart.ShouldContain("server build unverified");
        var verified = restart.IndexOf("if (dashUrl != null && backendHealthy && verified)", StringComparison.Ordinal);
        var success = restart.IndexOf("return 0;", verified, StringComparison.Ordinal);
        verified.ShouldBeGreaterThanOrEqualTo(0);
        success.ShouldBeGreaterThan(verified);

        var common = DockerStackDocuments.Read("scripts/lib/Antiphon.Nightly/AppHostCommon.cs");
        common.ShouldContain("public static AppHostLoadedIdentity LoadedIdentity(AppHostHttpAnswer probe)");
        common.ShouldContain("new AppHostLoadedIdentity(false, sha, \"malformed\")");
        common.ShouldContain("\"^[0-9a-fA-F]{40}$|^[0-9a-fA-F]{64}$\"");

        // Unit 37: dev-aspire is C# (DevAspire.cs; unit 44 deleted the dev-aspire.ps1 launcher). Its detached wrapper builds the AppHost project
        // in its own directory, stamped with the HEAD dev-aspire read; DevAspireTests pins the argv and the HEAD refusal.
        var aspire = DockerStackDocuments.Read("scripts/lib/Antiphon.Nightly/DevAspire.cs");
        aspire.ShouldContain("Command = new[] { \"dotnet\", \"build\", \"-p:SourceRevisionId=\" + options.SourceRevision },");
        aspire.ShouldContain("WorkingDirectory = appHostDir,");
        aspire.ShouldContain("refusing an unstamped AppHost build.");
        var appHost = DockerStackDocuments.Read("Antiphon.AppHost/Antiphon.AppHost.csproj");
        appHost.ShouldContain("ProjectReference");
        appHost.ShouldContain("Antiphon.Server.csproj");
    }

    [Test]
    public async Task Checkpoint_nightly_and_land_builds_are_unstamped()
    {
        const string launcher = "scripts/lib/antiphon-cli.ps1";
        var launcherSource = DockerStackDocuments.Read(launcher);
        launcherSource.ShouldContain("@('build', $project", customMessage: launcher);
        launcherSource.ShouldNotContain("SourceRevisionId", customMessage: launcher);

        using var nightly = NightlySelectionWorld.NpmWorld(out _, out _);
        var nightlyBuild = CaptureCleanNightlyBuild(nightly);
        nightlyBuild.Arguments[1].ShouldBe("Antiphon.sln");
        AssertUnstampedNightlyBuild(nightlyBuild);

        var landBuild = await CaptureLandBuild(nightly);
        landBuild.ShouldNotContain(arg => arg.StartsWith("-maxcpucount", StringComparison.OrdinalIgnoreCase));
        AssertUnstampedBuild(landBuild, "land verification");

        AssertUnstampedBuild(LandAuditTool.BuildArguments("probe.csproj", "out", "artifacts"), "land graph audit");
        var properties = BuildStep.PropertyArguments([]);
        AssertUnstampedBuild(BuildStep.BuildArguments("probe.csproj", properties, maxCpuCount: 1), "checkpoint");
    }

    [Test]
    public void Selected_nightly_build_is_unstamped()
    {
        using var nightly = NightlySelectionWorld.NpmWorld(out _, out _);
        File.Copy(Path.Combine(DockerStackDocuments.RepoRoot, "Antiphon.sln"),
            Path.Combine(nightly.Clone, "Antiphon.sln"));
        // CARD-2607: the impact document is retained beside the bound attempt and digest-bound in its selection.
        var selection = NightlySelectionWorld.SelectionFixture(nightly.Fixture, mode: "Impact", impactJson: """
            { "ok": true, "mode": "release-uncapped", "schema": 1, "complete": true, "classes": ["Antiphon.Tests.Infrastructure.SourceRevisionStampContractTests"] }
            """);
        // Stop at the build invocation so the fixture needs no compiled suite hosts.
        nightly.Behaviour = launch => launch.FileName == "git"
            ? new NightlyLaunchResult
            {
                ExitCode = 0,
                StandardOutputText = launch.Arguments.Contains("rev-parse") ? NightlyTestsWorld.Sha : "",
            }
            : NightlyTestsWorld.Result(IsDotnetBuild(launch) ? 1 : 0);
        var result = nightly.Run(options =>
        {
            options.Suites = ["antiphon"];
            options.RcBuildMode = "selected";
            options.ReleaseRoot = selection.ReleaseRoot!;
            options.CandidateId = selection.CandidateId!;
            options.RunId = selection.RunId!;
            options.Profile = selection.Profile!;
            options.ExpectedSha = selection.CandidateSha!;
            options.GitRef = selection.CandidateRef!;
            options.TimingRoot = selection.TimingRoot!;
            options.SelectionMode = selection.SelectionMode!;
            options.SelectionAttemptPath = selection.SelectionAttemptPath!;
            options.SelectionAttemptDigest = selection.SelectionAttemptDigest!;
            options.SelectionPath = selection.SelectionPath!;
            options.SelectionDigest = selection.SelectionDigest!;
            options.ImpactSelectionPath = selection.ImpactSelectionPath!;
        });
        var build = nightly.Launcher.Launches.Where(IsDotnetBuild)
            .ShouldHaveSingleItem($"{result.Refusal} {result.Error} {nightly.Fixture.Error}");
        build.Arguments[1].ShouldBe(Path.Combine(nightly.Logs, "rc-preparation.slnf"));
        File.Exists(build.Arguments[1]).ShouldBeTrue();
        build.Arguments.ShouldContain("-nodeReuse:false");
        AssertUnstampedNightlyBuild(build);
    }

    [Test]
    public async Task Cpu_capped_land_build_is_unstamped()
    {
        using var nightly = NightlySelectionWorld.NpmWorld(out _, out _);
        var build = await CaptureLandBuild(nightly, new CappedBuildSlotGate());
        build.ShouldContain("-maxcpucount:2");
        AssertUnstampedBuild(build, "CPU-capped land verification");
    }

    private static NightlyLaunch CaptureCleanNightlyBuild(NightlyTestsWorld nightly)
    {
        // Stop at the recorded build so the fixture needs no compiled suite hosts.
        nightly.Behaviour = launch => NightlyTestsWorld.Result(IsDotnetBuild(launch) ? 1 : 0);
        nightly.Run(options =>
        {
            options.RcBuildMode = "clean";
            options.Suites = ["antiphon"];
        });
        return nightly.Launcher.Launches.Where(IsDotnetBuild)
            .ShouldHaveSingleItem(nightly.Fixture.Error.ToString());
    }

    private static void AssertUnstampedNightlyBuild(NightlyLaunch nightlyBuild)
    {
        AssertUnstampedBuild(nightlyBuild.Arguments, "nightly prerequisite");
        nightlyBuild.Environment?.Keys.ShouldNotContain(name => name.Equals("SourceRevisionId", StringComparison.OrdinalIgnoreCase));
    }

    private static async Task<string[]> CaptureLandBuild(NightlyTestsWorld nightly, IBuildSlotGate? buildSlots = null)
    {
        var landLaunches = new List<(string FileName, string[] Arguments)>();
        var verification = await AgentTaskLandService.VerifyWithObserverAsync(nightly.Clone, filter: null,
            observer: null, ct: CancellationToken.None, buildSlots: buildSlots,
            runProcess: (_, _, _, file, args) =>
            {
                landLaunches.Add((file, args));
                return Task.FromResult(new AgentTaskLandService.ProcessResult(true, "", ""));
            },
            artifactsPath: nightly.Fixture.PathOf("land-artifacts"));
        verification.Ok.ShouldBeTrue(verification.Tail);
        var landBuild = landLaunches.ShouldHaveSingleItem();
        landBuild.FileName.ShouldBe("dotnet");
        return landBuild.Arguments;
    }

    private sealed class CappedBuildSlotGate : IBuildSlotGate
    {
        public Task<BuildSlotHold> AcquireAsync(string label, Action<string> report, CancellationToken ct) =>
            Task.FromResult(new BuildSlotHold(BuildSlotHoldOutcome.Granted, Guid.NewGuid(), 2, TimeSpan.Zero));

        public Task ReleaseAsync(BuildSlotHold hold, Action<string> report, CancellationToken ct) => Task.CompletedTask;
    }

    private static bool IsDotnetBuild(NightlyLaunch launch) =>
        string.Equals(Path.GetFileNameWithoutExtension(launch.FileName), "dotnet", StringComparison.OrdinalIgnoreCase)
        && launch.Arguments.FirstOrDefault() == "build";

    private static void AssertUnstampedBuild(IReadOnlyList<string> arguments, string owner)
    {
        arguments.FirstOrDefault().ShouldBe("build", customMessage: owner);
        arguments.ShouldNotContain(argument => argument.Contains("SourceRevisionId", StringComparison.OrdinalIgnoreCase), owner);
    }

    [Test]
    [NotInParallel("source-revision-builds")]
    [Timeout(300_000)]
    public void Two_heads_produce_identical_assembly_inputs()
    {
        var props = DockerStackDocuments.Read("Directory.Build.props");
        var root = Path.Combine(Path.GetTempPath(), "antiphon-sha-stamp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var left = WriteProbeRepo(Path.Combine(root, "left"), props, "left-head");
            var right = WriteProbeRepo(Path.Combine(root, "right"), props, "right-head");
            var leftInfo = BuildProbe(left, sourceRevision: null);
            var rightInfo = BuildProbe(right, sourceRevision: null);
            leftInfo.Entry.ShouldBe(rightInfo.Entry, "two HEADs must not change the entry AssemblyInfo");
            leftInfo.Referenced.ShouldBe(rightInfo.Referenced, "two HEADs must not change the referenced AssemblyInfo");
            leftInfo.Entry.ShouldContain("+unknown");
            leftInfo.Referenced.ShouldContain("+unknown");
            leftInfo.SourceLink.ShouldBe(rightInfo.SourceLink, "sourcelink inputs must not carry HEAD");

            var stamped = BuildProbe(left, ProbeSha);
            stamped.Referenced.ShouldContain("+" + ProbeSha, customMessage: "a global -p:SourceRevisionId must reach the referenced project");
            stamped.Entry.ShouldContain("+" + ProbeSha);
        }
        finally
        {
            if (Directory.Exists(root))
                ReadOnlyDirectory.Delete(root);
        }
    }

    private static IEnumerable<string> PackagingSurfaces()
    {
        var root = DockerStackDocuments.RepoRoot;
        yield return "Dockerfile";

        foreach (var path in Directory.EnumerateFiles(Path.Combine(root, "docker"), "Dockerfile", SearchOption.AllDirectories))
            yield return Path.GetRelativePath(root, path).Replace('\\', '/');

        var workflows = Path.Combine(root, ".github", "workflows");
        if (Directory.Exists(workflows))
        {
            foreach (var path in Directory.EnumerateFiles(workflows, "publish-*.yml"))
                yield return Path.GetRelativePath(root, path).Replace('\\', '/');
        }
    }

    private static string WriteProbeRepo(string directory, string props, string marker)
    {
        Directory.CreateDirectory(Path.Combine(directory, "app"));
        Directory.CreateDirectory(Path.Combine(directory, "svc"));
        File.WriteAllText(Path.Combine(directory, "Directory.Build.props"), props);
        File.WriteAllText(Path.Combine(directory, "marker.txt"), marker);
        File.WriteAllText(Path.Combine(directory, "svc", "Svc.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
              </PropertyGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(directory, "svc", "Class1.cs"), """
            public static class StampProbe { public static int Value => 1; }
            """);
        File.WriteAllText(Path.Combine(directory, "app", "App.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
              </PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="..\svc\Svc.csproj" />
              </ItemGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(directory, "app", "Program.cs"), """
            Console.WriteLine(StampProbe.Value);
            """);
        Run("git", "init", directory).Code.ShouldBe(0);
        Run("git", "add -A", directory).Code.ShouldBe(0);
        var commit = Run("git", "-c commit.gpgsign=false commit -m " + marker, directory);
        commit.Code.ShouldBe(0, commit.Text);
        return directory;
    }

    private static ProbeBuild BuildProbe(string directory, string? sourceRevision)
    {
        var args = "build app/App.csproj -p:UseAppHost=false --nologo -v:q";
        if (sourceRevision is not null)
            args += " -p:SourceRevisionId=" + sourceRevision;
        var built = Run("dotnet", args, directory);
        built.Code.ShouldBe(0, built.Text);
        return new ProbeBuild(
            ReadGenerated(directory, "app", "*.AssemblyInfo.cs"),
            ReadGenerated(directory, "svc", "*.AssemblyInfo.cs"),
            ReadGenerated(directory, "app", "*.sourcelink.json") + ReadGenerated(directory, "svc", "*.sourcelink.json"));
    }

    private static string ReadGenerated(string directory, string project, string pattern)
    {
        var obj = Path.Combine(directory, project, "obj");
        if (!Directory.Exists(obj))
            return "";
        var files = Directory.GetFiles(obj, pattern, SearchOption.AllDirectories).OrderBy(path => path, StringComparer.Ordinal).ToArray();
        if (files.Length == 0)
            return "";
        return string.Join("\n", files.Select(File.ReadAllText));
    }

    private static (int Code, string Text) Run(string file, string args, string cwd)
    {
        var start = new ProcessStartInfo(file, args)
        {
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.Environment["ANTIPHON_LINUX_COMPILER_POLICY"] = "0";
        start.Environment["DOTNET_NOLOGO"] = "1";
        start.Environment["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1";
        start.Environment["NUGET_XMLDOC_MODE"] = "skip";
        start.Environment["GIT_AUTHOR_NAME"] = "stamp-probe";
        start.Environment["GIT_AUTHOR_EMAIL"] = "stamp-probe@antiphon.local";
        start.Environment["GIT_COMMITTER_NAME"] = "stamp-probe";
        start.Environment["GIT_COMMITTER_EMAIL"] = "stamp-probe@antiphon.local";
        using var process = Process.Start(start);
        process.ShouldNotBeNull();
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        if (!process.WaitForExit(180_000))
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            return (124, "timeout\n" + stdout + stderr);
        }

        var text = stdout + stderr;
        if (text.Length > 4000)
            text = text[^4000..];
        return (process.ExitCode, text);
    }

    private readonly record struct ProbeBuild(string Entry, string Referenced, string SourceLink);
}
