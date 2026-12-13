using Antiphon.PtyHost.Protocol;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests;

[Category("Unit")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class CodexLaunchRefusalTests
{
    [Test]
    public void Refusal_maps_to_409_with_its_code()
    {
        foreach (var code in new[]
                 {
                     CodexLaunchProblemTypes.CommandLineTooLong,
                     CodexLaunchProblemTypes.LauncherUnavailable,
                     CodexLaunchProblemTypes.LauncherUnsupported,
                 })
        {
            var result = CodexLaunchProblemMapper.Map(new CodexLaunchException(code, $"Session {Guid.NewGuid():D}: {code}: detail"));
            var problem = result.ShouldBeOfType<ProblemHttpResult>();
            problem.StatusCode.ShouldBe(409);
            problem.ProblemDetails.Type.ShouldBe(code);
        }
    }

    [Test]
    public async Task Verified_old_cli_refuses_gpt_6_2_before_launch()
    {
        using var fixture = new CodexCliVersionTestFixture { Mode = "version-old" };
        await using var fixtureRuntime = fixture.Runtime;
        await fixture.Refresh();
        var probe = (CodexCliVersionProbe)fixture.Probe!;
        probe.Snapshot.CodexCliVersion.ShouldBe("0.156.1");

        await using var herdr = new FakeHerdrServer { LaunchScriptAgentKind = HerdrAgentKinds.Codex };
        herdr.Start();
        await herdr.WaitUntilListeningAsync();
        var settings = BuildSettings();
        settings.SessionLogPath = fixture.Root;
        await using var runtime = new SessionRunnerRuntime(
            Options.Create(settings),
            NullLogger<SessionRunnerRuntime>.Instance,
            new HerdrClient(new HerdrSettings
            {
                Enabled = true,
                Session = herdr.Session,
                SocketPath = herdr.EndpointPath,
                LaunchDetectTimeoutMs = 5_000,
            }),
            new PowershellProcessProbe(),
            codexCliProbe: probe);
        var launch = new RunnerLaunchRequest(
            Guid.NewGuid(), fixture.Executable, ["--model", "gpt-6.2-sol"],
            new Dictionary<string, string>(), fixture.Root, 120, 30,
            Backend: SessionBackends.Herdr, TranscriptFormat: TranscriptFormats.Codex,
            Herdr: new HerdrLaunchOptions("c959-floor", "c959-floor", fixture.Root, "c959-floor",
                AgentKind: HerdrAgentKinds.Codex));

        var refusal = await Should.ThrowAsync<CodexLaunchException>(() =>
            runtime.StartAsync(launch, CancellationToken.None));
        refusal.Code.ShouldBe("codex_cli_model_unsupported");
        refusal.Message.ShouldContain("0.169.1");
        runtime.List().ShouldBeEmpty();
        herdr.Requests.ShouldBeEmpty();
        fixture.Starts.Count.ShouldBe(1);
    }

    [Test]
    public async Task Verified_0_170_cli_refuses_gpt_6_3_astra_before_launch()
    {
        // CARD-2437: the whole fleet ran codex-cli 0.170.0 on 2026-12-13, whose bundled catalog has no
        // gpt-6.3-astra row. A verified 0.170.0 launcher must refuse the slug before Herdr is contacted.
        using var fixture = new CodexCliVersionTestFixture { Mode = "version-0170" };
        await using var fixtureRuntime = fixture.Runtime;
        await fixture.Refresh();
        var probe = (CodexCliVersionProbe)fixture.Probe!;
        probe.Snapshot.CodexCliVersion.ShouldBe("0.170.0");

        await using var herdr = new FakeHerdrServer { LaunchScriptAgentKind = HerdrAgentKinds.Codex };
        herdr.Start();
        await herdr.WaitUntilListeningAsync();
        var settings = BuildSettings();
        settings.SessionLogPath = fixture.Root;
        await using var runtime = new SessionRunnerRuntime(
            Options.Create(settings),
            NullLogger<SessionRunnerRuntime>.Instance,
            new HerdrClient(new HerdrSettings
            {
                Enabled = true,
                Session = herdr.Session,
                SocketPath = herdr.EndpointPath,
                LaunchDetectTimeoutMs = 5_000,
            }),
            new PowershellProcessProbe(),
            codexCliProbe: probe);
        var launch = new RunnerLaunchRequest(
            Guid.NewGuid(), fixture.Executable, ["--model", "gpt-6.3-astra"],
            new Dictionary<string, string>(), fixture.Root, 120, 30,
            Backend: SessionBackends.Herdr, TranscriptFormat: TranscriptFormats.Codex,
            Herdr: new HerdrLaunchOptions("c2437-floor", "c2437-floor", fixture.Root, "c2437-floor",
                AgentKind: HerdrAgentKinds.Codex));

        var refusal = await Should.ThrowAsync<CodexLaunchException>(() =>
            runtime.StartAsync(launch, CancellationToken.None));
        refusal.Code.ShouldBe("codex_cli_model_unsupported");
        refusal.Message.ShouldContain("gpt-6.3-astra requires Codex CLI 0.177.3 or newer");
        refusal.Message.ShouldContain("The selected launcher is on 0.170.0");
        runtime.List().ShouldBeEmpty();
        herdr.Requests.ShouldBeEmpty();
        fixture.Starts.Count.ShouldBe(1);
    }

    [Test]
    public async Task Gpt_6_3_astra_floor_is_exact_and_leaves_the_6_2_slugs_alone()
    {
        static RunnerLaunchRequest Launch(CodexCliVersionTestFixture fixture, params string[] args) => new(
            Guid.NewGuid(), fixture.Executable, args, new Dictionary<string, string>(), fixture.Root, 120, 30,
            TranscriptFormat: TranscriptFormats.Codex);

        using (var fleet = new CodexCliVersionTestFixture { Mode = "version-0170" })
        {
            await using var fleetRuntime = fleet.Runtime;
            var probe = (CodexCliVersionProbe)fleet.Probe!;
            // No observation yet: unknown evidence fails open, as it always has.
            Should.NotThrow(() => probe.RequireSupportedModel(Launch(fleet, "--model", "gpt-6.3-astra")));

            await fleet.Refresh();
            probe.Snapshot.CodexCliVersion.ShouldBe("0.170.0");
            Should.NotThrow(() => probe.RequireSupportedModel(Launch(fleet, "--model", "gpt-6.2-astra")));
            Should.NotThrow(() => probe.RequireSupportedModel(Launch(fleet, "--model", "gpt-6.2-sol")));
            Should.NotThrow(() => probe.RequireSupportedModel(Launch(fleet, "--model", "gpt-5.6-luna")));
            foreach (var args in new[] { new[] { "--model", "gpt-6.3-astra" }, ["-m", "gpt-6.3-astra"], ["--model=gpt-6.3-astra"] })
            {
                var refusal = Should.Throw<CodexLaunchException>(() => probe.RequireSupportedModel(Launch(fleet, args)));
                refusal.Code.ShouldBe(CodexLaunchProblemTypes.CliModelUnsupported, string.Join(" ", args));
                refusal.Message.ShouldContain("0.177.3");
            }
            // Another transcript format is not a Codex launch.
            Should.NotThrow(() => probe.RequireSupportedModel(
                Launch(fleet, "--model", "gpt-6.3-astra") with { TranscriptFormat = null }));
        }

        using var floor = new CodexCliVersionTestFixture { Mode = "version-0177" };
        await using var floorRuntime = floor.Runtime;
        await floor.Refresh();
        var atFloor = (CodexCliVersionProbe)floor.Probe!;
        atFloor.Snapshot.CodexCliVersion.ShouldBe("0.177.3");
        Should.NotThrow(() => atFloor.RequireSupportedModel(Launch(floor, "--model", "gpt-6.3-astra")));
        Should.NotThrow(() => atFloor.RequireSupportedModel(Launch(floor, "--model", "gpt-6.2-astra")));
    }

    [Test]
    public async Task Pty_host_oversized_codex_launch_is_refused_before_a_session_is_registered()
    {
        using var layout = new CodexNpmLayout();
        var settings = BuildSettings();
        await using var runtime = new SessionRunnerRuntime(
            Options.Create(settings),
            NullLogger<SessionRunnerRuntime>.Instance);
        var sessionId = Guid.NewGuid();
        var sentinel = "C0497-R2-" + Guid.NewGuid().ToString("N");
        var portableExe = Path.Combine(layout.Root, "codex-native-test");
        if (!OperatingSystem.IsWindows())
        {
            File.WriteAllText(portableExe, "#!/bin/sh\nprintf 'C0497-R2:%s\\n' \"$#\"\nwhile read line; do :; done\n");
            File.SetUnixFileMode(portableExe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        var request = new RunnerLaunchRequest(
            sessionId,
            OperatingSystem.IsWindows() ? layout.ShimPath : portableExe,
            ["--no-alt-screen", "-c", "developer_instructions=" + sentinel + new string('X', 40_000)],
            new Dictionary<string, string>(),
            layout.Root,
            120,
            30,
            TranscriptFormat: TranscriptFormats.Codex,
            CommandLineBudgetChars: 30_000);

        if (OperatingSystem.IsWindows())
        {
            var ex = await Should.ThrowAsync<CodexLaunchException>(() =>
                runtime.StartAsync(request, CancellationToken.None));
            ex.Code.ShouldBe(CodexLaunchProblemTypes.CommandLineTooLong);
            ex.Message.ShouldNotContain(sentinel);
            runtime.List().ShouldBeEmpty();
            runtime.StartCoreSessionRegistrations.ShouldBe(0);
            await Should.ThrowAsync<KeyNotFoundException>(() => runtime.GetAsync(sessionId, CancellationToken.None));
            File.Exists(PtyHostManifest.PathFor(settings.PtyHostManifestDir, sessionId)).ShouldBeFalse();
            File.Exists(Path.Combine(settings.SessionLogPath, $"{sessionId:N}.ansi.log")).ShouldBeFalse();
        }
        else
        {
            var started = await runtime.StartAsync(request, CancellationToken.None);
            started.Status.ShouldBe("Running");
            runtime.Get(sessionId).SessionId.ShouldBe(sessionId);
            runtime.StartCoreSessionRegistrations.ShouldBe(1);
            await runtime.KillAsync(sessionId, TimeSpan.FromSeconds(5), CancellationToken.None);
        }
        DeleteLogRoot(settings.SessionLogPath);
    }

    [Test]
    public async Task Pty_host_oversized_codex_launch_is_refused_before_herdr_is_contacted()
    {
        using var layout = new CodexNpmLayout();
        var settings = BuildSettings();
        await using var fake = new FakeHerdrServer();
        fake.LaunchScriptAgentKind = HerdrAgentKinds.Codex;
        fake.Start();
        await fake.WaitUntilListeningAsync();
        await using var runtime = new SessionRunnerRuntime(
            Options.Create(settings),
            NullLogger<SessionRunnerRuntime>.Instance,
            new HerdrClient(new HerdrSettings { Enabled = true, Session = fake.Session, SocketPath = fake.EndpointPath, LaunchDetectTimeoutMs = 5_000 }),
            new PowershellProcessProbe());
        var sessionId = Guid.NewGuid();
        var sentinel = "C0497-R2H-" + Guid.NewGuid().ToString("N");
        var request = new RunnerLaunchRequest(
            sessionId,
            OperatingSystem.IsWindows() ? layout.ShimPath : TestShell.ShellPath,
            ["--no-alt-screen", "-c", "developer_instructions=" + sentinel + new string('X', 40_000)],
            new Dictionary<string, string>(),
            settings.SessionLogPath,
            120,
            30,
            Backend: SessionBackends.Herdr,
            TranscriptFormat: TranscriptFormats.Codex,
            Herdr: new HerdrLaunchOptions(
                WorkspaceKey: $"codex-{sessionId:N}"[..32],
                WorkspaceLabel: "card0497-codex",
                WorkspaceCwd: settings.SessionLogPath,
                PaneTitle: "card0497-codex",
                AgentKind: HerdrAgentKinds.Codex),
            CommandLineBudgetChars: 30_000);

        if (OperatingSystem.IsWindows())
        {
            var ex = await Should.ThrowAsync<CodexLaunchException>(() =>
                runtime.StartAsync(request, CancellationToken.None));
            ex.Code.ShouldBe(CodexLaunchProblemTypes.CommandLineTooLong);
            ex.Message.ShouldNotContain(sentinel);
            fake.Requests.ShouldBeEmpty();
            fake.LastLaunchScriptContent.ShouldBeNull();
            runtime.List().ShouldBeEmpty();
            runtime.StartCoreSessionRegistrations.ShouldBe(0);
            File.Exists(HerdrLaunchScript.PathFor(settings.SessionLogPath, sessionId)).ShouldBeFalse();
            File.Exists(HerdrPaneSidecar.PathFor(settings.SessionLogPath, sessionId)).ShouldBeFalse();
            File.Exists(HerdrLastPane.PathFor(settings.SessionLogPath, sessionId)).ShouldBeFalse();
        }
        else
        {
            var started = await runtime.StartAsync(request, CancellationToken.None);
            started.Status.ShouldBe("Running");
            runtime.Get(sessionId).SessionId.ShouldBe(sessionId);
            fake.LastLaunchScriptContent.ShouldContain(sentinel);
            runtime.StartCoreSessionRegistrations.ShouldBe(1);
            await runtime.KillAsync(sessionId, TimeSpan.FromSeconds(5), CancellationToken.None);
        }
        DeleteLogRoot(settings.SessionLogPath);
    }

    private static SessionRunnerSettings BuildSettings() => new()
    {
        SessionLogPath = Path.Combine(Path.GetTempPath(), $"antiphon-c0497-refuse-{Guid.NewGuid():N}"),
        PtyHostLingerHours = 0.02,
    };

    private static void DeleteLogRoot(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Best-effort.
        }
    }
}
