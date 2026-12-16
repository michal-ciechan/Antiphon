using Antiphon.FakeLlmApi;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;
using SessionRunnerSettings = Antiphon.SessionRunner.SessionRunnerSettings;

namespace Antiphon.Tests.Agents;

/// <summary>
/// CARD-0168 S3 A-tier: real <c>codex exec</c> against FakeLlmApi via the five <c>-c</c>
/// provider overrides in <see cref="RealCliStubEnv.ForCodex"/>. Opt-in:
/// <c>ANTIPHON_REAL_CLI_STUB_TESTS=1</c>. Always <c>[Explicit]</c>.
/// Oracle is stub receipt of a per-run nonce — never the CLI exit code alone.
/// <para>Herdr/Codex extraction slice 18: moved here from Antiphon.Tests (namespace, attributes and gates unchanged).
/// Its former <c>B_agent_launch_projects_project_endpoint_and_hits_stub</c> tested our endpoint projection, not the CLI,
/// so it stays in Antiphon.Tests on FakeCodex as <c>CodexProviderEndpointProjectionTests</c>.</para>
/// </summary>
[Explicit]
[Category("RealCliStubProxy")]
[NotInParallel("RealCliStubProxy")]
[ParallelLimiter<ProcessSpawnLimit>]
[Category("Integration")]
public class CodexRealCliStubProxyCanaryTests
{
    private const int PerTestBudgetSeconds = 120;

    [Test]
    [Timeout(PerTestBudgetSeconds * 1000)]
    public async Task Exec_turn_hits_stub_with_injected_bearer_and_nonce_and_scripted_reply(
        CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        RealCliStubGate.SkipIfNotEligible(AgentKind.Codex);

        var nonce = $"STUBCANARY-{Guid.NewGuid():N}";
        var reply = $"STUBREPLY-{Guid.NewGuid():N}";
        var syntheticKey = $"stub-codex-{Guid.NewGuid():N}";
        RealCliStubEnv.CodexLaunchOverlay? overlay = null;

        try
        {
            await using var stub = await FakeLlmApiServer.StartAsync(new FakeLlmApiOptions { Codex = true });
            stub.Script.SetDefault(StubEndpointKeys.CodexResponses, new ScriptedTextTurn(reply));

            overlay = RealCliStubEnv.ForCodex(stub.BaseUrl, syntheticKey);
            overlay.Args.Count.ShouldBe(10); // five (-c, value) pairs
            overlay.Env["OPENAI_API_KEY"].ShouldBe(syntheticKey);
            var launchHome = overlay.Env["CODEX_HOME"];
            Path.GetFullPath(launchHome).ShouldBe(launchHome);
            overlay.WriteFixtureMarker(nonce);
            File.ReadAllText(Path.Combine(launchHome, "fixture-owner.txt")).ShouldBe(nonce);

            var codex = HeadedCodexGate.ResolveOrThrow();
            var (app, launchArgs) = HeadedCodexGate.BuildLaunch(codex);
            var args = new List<string>(launchArgs)
            {
                "exec",
                "--skip-git-repo-check",
            };
            args.AddRange(overlay.Args);
            args.Add($"Reply with exactly this token and nothing else is needed: {nonce}");

            var result = await RealCliStubProcess.RunAsync(
                app, args, overlay.Env, TimeSpan.FromSeconds(PerTestBudgetSeconds - 10));

        var chatHit = await stub.Requests.WaitForAsync(
            r => r.Method == "POST"
                 && r.Path == "/v1/responses"
                 && r.Body.Contains(nonce, StringComparison.Ordinal),
            TimeSpan.FromSeconds(5));
        chatHit.ShouldNotBeNull(
            "Stub never saw the nonce on POST /v1/responses — Codex -c redirect failed; " +
            "do not trust CLI output.");

        chatHit!.Headers.ShouldContainKey("Authorization");
        chatHit.Headers["Authorization"].ShouldBe([$"Bearer {syntheticKey}"]);

        RecordModelListReads(stub, syntheticKey);

        result.ExitCode.ShouldBe(0, result.Combined);
        result.Combined.ShouldContain(reply);
            stub.Requests.All.ShouldAllBe(r => r.ListenPort == stub.ListenPort);
            // CARD-2521: codex-cli 0.170.0 warns "Refusing to create helper binaries under temporary dir" for a
            // per-test CODEX_HOME; 0.177.4 no longer prints it. The warning is not the subject (the nonce is), so it is
            // recorded, never asserted: what this row requires is that the temporary home warns rather than fails.
            var helperWarning = result.Combined.Contains(
                "Refusing to create helper binaries under temporary dir", StringComparison.Ordinal);
            Console.WriteLine($"temporary-dir helper warning seen={helperWarning} (recorded, not asserted)");
        }
        finally
        {
            CleanupExecFixture(overlay);
        }
    }

    internal static void CleanupExecFixture(RealCliStubEnv.CodexLaunchOverlay? overlay) => overlay?.Dispose();

    /// <summary>
    /// CARD-2502: the provider model list is recorded, not required. codex-cli 0.170.0 and 0.177.4 read no
    /// <c>GET /v1/models</c> from the provider (measured 2026-12-15: <c>codex exec</c> and an interactive turn on Linux,
    /// the interactive TUI on Windows in Review 925f943b); the nonce on <c>POST /v1/responses</c> proves the redirect.
    /// Any read a CLI does make must still carry the synthetic Bearer.
    /// </summary>
    internal static void RecordModelListReads(FakeLlmApiServer stub, string syntheticKey)
    {
        var models = stub.Requests.All.Where(r => r.Method == "GET" && r.Path == "/v1/models").ToList();
        Console.WriteLine($"GET /v1/models seen {models.Count} time(s) (recorded, not asserted)");
        models.ShouldAllBe(
            r => r.Headers.ContainsKey("Authorization")
                 && r.Headers["Authorization"].SequenceEqual(new[] { $"Bearer {syntheticKey}" }),
            "a model-list read carries the synthetic Bearer");
    }

    [Test]
    [Timeout(PerTestBudgetSeconds * 1000)]
    public async Task Scripted_400_on_models_fails_closed_and_reconnect_loop_is_bounded(
        CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        RealCliStubGate.SkipIfNotEligible(AgentKind.Codex);

        var nonce = $"STUBCANARY-{Guid.NewGuid():N}";
        var syntheticKey = $"stub-codex-{Guid.NewGuid():N}";
        await using var stub = await FakeLlmApiServer.StartAsync(new FakeLlmApiOptions { Codex = true });
        // Probe-observed on an older CLI: models 400 → reconnect-looping POST /v1/responses. codex-cli 0.170.0 and
        // 0.177.4 read no provider model list (CARD-2502), so the models 400 only answers a read a later CLI may make;
        // the fail-closed subject is the 400 on the turn itself, so a loop cannot "succeed" into a real-looking turn.
        stub.Script.SetDefault(StubEndpointKeys.CodexModels, new ScriptedError(400));
        stub.Script.SetDefault(StubEndpointKeys.CodexResponses, new ScriptedError(400));

        using var overlay = RealCliStubEnv.ForCodex(stub.BaseUrl, syntheticKey);
        var codex = HeadedCodexGate.ResolveOrThrow();
        var (app, launchArgs) = HeadedCodexGate.BuildLaunch(codex);
        var args = new List<string>(launchArgs) { "exec", "--skip-git-repo-check" };
        args.AddRange(overlay.Args);
        args.Add($"This prompt contains nonce {nonce} and must fail closed.");

        var result = await RealCliStubProcess.RunAsync(
            app, args, overlay.Env, TimeSpan.FromSeconds(PerTestBudgetSeconds - 10));

        // The turn must have hit the stub with its nonce (redirect proven) before we talk about fail-closed.
        var turnHit = await stub.Requests.WaitForAsync(
            r => r.Method == "POST"
                 && r.Path == "/v1/responses"
                 && r.Body.Contains(nonce, StringComparison.Ordinal),
            TimeSpan.FromSeconds(5));
        turnHit.ShouldNotBeNull(
            "Fail-closed pin requires the stub to SEE the nonce on POST /v1/responses — otherwise redirect is unproven.");
        turnHit!.Headers["Authorization"].ShouldBe([$"Bearer {syntheticKey}"]);
        RecordModelListReads(stub, syntheticKey);

        result.ExitCode.ShouldNotBe(0, result.Combined);

        // Bounded reconnect loop: investigation saw looping /v1/responses after models 400 on an older CLI.
        // Assert it stops (process exited) and the attempt count stays within budget.
        var responseHits = stub.Requests.All
            .Where(r => r.Method == "POST" && r.Path == "/v1/responses")
            .ToList();
        responseHits.Count.ShouldBeLessThanOrEqualTo(20,
            $"Reconnect storm: {responseHits.Count} /v1/responses hits after models 400 — " +
            "loop did not bound itself within the test budget.");

        stub.Requests.All.ShouldAllBe(r => r.ListenPort == stub.ListenPort);
    }

    /// <summary>
    /// CARD-0168 S6 B-runner: <see cref="SessionRunnerRuntime.StartAsync"/> with a hand-built
    /// <see cref="RunnerLaunchRequest"/> (PtyHost + modern ConPTY) carrying
    /// <see cref="RealCliStubEnv.ForCodex"/> args/env. Zero CARD-0167 dependency — the runner
    /// already takes Exe/Args/Env verbatim. Oracle is stub receipt of the nonce + Bearer, then
    /// a clean kill.
    /// </summary>
    [Test]
    [Timeout(PerTestBudgetSeconds * 1000)]
    public async Task B_runner_launch_hits_stub_and_kills_clean(CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        RealCliStubGate.SkipIfNotEligible(AgentKind.Codex);

        var nonce = $"STUBCANARY-{Guid.NewGuid():N}";
        var reply = $"STUBREPLY-{Guid.NewGuid():N}";
        var syntheticKey = $"stub-codex-{Guid.NewGuid():N}";
        var tempRoot = Path.Combine(Path.GetTempPath(), $"codex-brunner-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        var cwd = Path.Combine(tempRoot, "cwd");
        Directory.CreateDirectory(cwd);

        await using var stub = await FakeLlmApiServer.StartAsync(new FakeLlmApiOptions { Codex = true });
        stub.Script.SetDefault(StubEndpointKeys.CodexResponses, new ScriptedTextTurn(reply));

        using var overlay = RealCliStubEnv.ForCodex(stub.BaseUrl, syntheticKey);
        var codex = HeadedCodexGate.ResolveOrThrow();
        var (app, launchArgs) = HeadedCodexGate.BuildLaunch(codex);
        var args = new List<string>(launchArgs)
        {
            "exec",
            "--skip-git-repo-check",
        };
        args.AddRange(overlay.Args);
        args.Add($"Reply with exactly this token and nothing else is needed: {nonce}");

        await using var runtime = new SessionRunnerRuntime(
            Options.Create(new SessionRunnerSettings
            {
                SessionLogPath = Path.Combine(tempRoot, "logs"),
                PtyHostLingerHours = 0.02,
                PtyBackend = "modern",
            }),
            NullLogger<SessionRunnerRuntime>.Instance);

        var sessionId = Guid.NewGuid();
        try
        {
            var started = await runtime.StartAsync(
                new RunnerLaunchRequest(
                    sessionId,
                    app,
                    args,
                    overlay.Env,
                    cwd,
                    120,
                    30,
                    Backend: SessionBackends.PtyHost),
                CancellationToken.None);
            started.Status.ShouldBe("Running");

            var chatHit = await stub.Requests.WaitForAsync(
                r => r.Method == "POST"
                     && r.Path == "/v1/responses"
                     && r.Body.Contains(nonce, StringComparison.Ordinal),
                TimeSpan.FromSeconds(PerTestBudgetSeconds - 20));
            chatHit.ShouldNotBeNull(
                "Stub never saw the nonce on POST /v1/responses through SessionRunnerRuntime — " +
                "ForCodex -c redirect failed; do not trust launch status.");
            chatHit!.Headers.ShouldContainKey("Authorization");
            chatHit.Headers["Authorization"].ShouldBe([$"Bearer {syntheticKey}"]);

            RecordModelListReads(stub, syntheticKey);

            stub.Requests.All.ShouldAllBe(r => r.ListenPort == stub.ListenPort);

            var killed = await runtime.KillAsync(sessionId, TimeSpan.FromSeconds(10), CancellationToken.None);
            killed.Status.ShouldBe("Exited");
        }
        finally
        {
            try { await runtime.KillAsync(sessionId, TimeSpan.FromSeconds(5), CancellationToken.None); }
            catch { /* teardown */ }
        }
    }
}
