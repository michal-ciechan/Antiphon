using Antiphon.FakeLlmApi;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.Pty;
using Antiphon.TestSupport;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Agents;

/// <summary>
/// CARD-0167 S6 on the fake (Herdr/Codex extraction slice 18): project endpoint -> AgentControlService -> production
/// runner adapter -> FakeCodex -> stub. This was <c>CodexRealCliStubProxyCanaryTests.B_agent_launch_projects_project_endpoint_and_hits_stub</c>,
/// an opt-in real-CLI method whose subject is our side: the project-scoped endpoint projected into the Codex launch
/// (the <c>-c model_providers.antiphon.*</c> arguments and the key in the child env, never argv), checked before the
/// child is created. FakeCodex reads those arguments and that env_key exactly as the real CLI does (the Codex contract
/// suite in Antiphon.Agents.Codex.Tests proves the provider round trip against both), so the stub receiving the
/// nonce with the synthetic Bearer proves the projection is consumable. Main suite: no real CLI, no opt-in.
/// </summary>
[Category("Integration")]
[NotInParallel("AgentControl")]
[ParallelLimiter<ProcessSpawnLimit>]
public class CodexProviderEndpointProjectionTests
{
    [Test]
    [Timeout(120_000)]
    public async Task Agent_launch_projects_the_project_endpoint_and_the_fake_codex_hits_the_stub(
        CancellationToken cancellationToken)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var root = Directory.CreateTempSubdirectory("c0167-codex-agent-").FullName;
        try
        {
            var nonce = $"STUBCANARY-{Guid.NewGuid():N}";
            var syntheticKey = $"stub-codex-{Guid.NewGuid():N}";
            await using var stub = await FakeLlmApiServer.StartAsync(new FakeLlmApiOptions { Codex = true });
            stub.Script.SetDefault(StubEndpointKeys.CodexResponses, new ScriptedTextTurn("STUBREPLY"));
            using var overlay = RealCliStubEnv.ForCodex(stub.BaseUrl, syntheticKey);
            var app = TestAppHostPath.Require("fakecodex", AppContext.BaseDirectory);
            var settings = new AgentRegistrySettings
            {
                DefaultDefinition = "codex-fake",
                Definitions = { ["codex-fake"] = new AgentDefinition
                {
                    Kind = "Codex", Exe = app,
                    ArgsTemplate = ["--dangerously-bypass-approvals-and-sandbox"],
                } },
            };
            await using var runner = new DirectSessionRunnerClient(
                Path.Combine(root, "runner-logs"), ptyBackend: OperatingSystem.IsWindows() ? "modern" : null,
                codexTranscript: true);
            // Refuse before process creation unless the production endpoint projection is complete.
            runner.BeforeStart = () =>
            {
                var request = runner.StartRequests.Last();
                ProviderEndpointCanaryHarness.AssertProjection(
                    AgentKind.Codex, stub.BaseUrl, syntheticKey, request.Env, request.Args);
                request.Env["CODEX_HOME"].ShouldBe(overlay.Env["CODEX_HOME"]);
                var expected = overlay.Args.Where(arg => arg != "-c")
                    .Select(arg => arg.Replace("model_providers.stub.", "model_providers.antiphon.", StringComparison.Ordinal)
                        .Replace("model_provider=stub", "model_provider=antiphon", StringComparison.Ordinal)
                        .Replace("name=\"Stub\"", "name=\"Antiphon endpoint\"", StringComparison.Ordinal));
                foreach (var arg in expected)
                    request.Args.ShouldContain(arg);
            };
            await using var harness = ProviderEndpointCanaryHarness.Build(root, schema.ConnectionString,
                AgentKind.Codex, [], services =>
                {
                    services.AddSingleton<IOptionsMonitor<AgentRegistrySettings>>(
                        new ProviderEndpointCanaryHarness.RegistryOptions(settings));
                    services.AddSingleton<ISessionRunnerClient>(runner);
                    services.AddSingleton<IAgentProtocolAdapterFactory>(
                        new AgentProtocolAdapterFactory(Options.Create(settings), runner));
                });
            var runtime = harness.Provider.GetRequiredService<AgentSessionRuntime>();
            RealCliStubBServerHarness.StartEventBridge(runner, runtime);
            var (agentId, _) = await ProviderEndpointCanaryHarness.SeedAsync(
                schema.ConnectionString, root, AgentKind.Codex, stub.BaseUrl, syntheticKey,
                new Dictionary<string, string> { ["CODEX_HOME"] = overlay.Env["CODEX_HOME"] }, cancellationToken);
            var started = await harness.Control.StartAsync(agentId,
                new StartAgentRequest(Fresh: true, Prompt: $"Reply with exactly {nonce}"), cancellationToken);
            started.PersistentSessionId.ShouldNotBeNull();
            await harness.LaunchQueue.WaitForIdleAsync(TimeSpan.FromSeconds(90), cancellationToken);
            var chat = await stub.Requests.WaitForAsync(r => r.Method == "POST" && r.Path == "/v1/responses"
                && r.Body.Contains(nonce, StringComparison.Ordinal), TimeSpan.FromSeconds(15));
            chat.ShouldNotBeNull("the agent turn must reach the stub with its nonce");
            (chat!.Headers.TryGetValue("Authorization", out var bearer)
                && bearer.SequenceEqual(new[] { $"Bearer {syntheticKey}" })).ShouldBeTrue("synthetic bearer on chat");
            // CARD-2502: the model-list read is recorded, not required. FakeCodex reads it at startup but codex-cli
            // 0.170.0 and 0.177.4 do not, so requiring it would pin a fake-only behaviour; any read carries the Bearer.
            var models = stub.Requests.All.Where(r => r.Method == "GET" && r.Path == "/v1/models").ToList();
            Console.WriteLine($"GET /v1/models seen {models.Count} time(s) (recorded, not asserted)");
            models.ShouldAllBe(r => r.Headers.ContainsKey("Authorization")
                && r.Headers["Authorization"].SequenceEqual(new[] { $"Bearer {syntheticKey}" }), "synthetic bearer on models");
            stub.Requests.All.ShouldAllBe(r => r.ListenPort == stub.ListenPort);
            await runtime.CatchUpTranscriptAsync(Guid.Parse(started.PersistentSessionId!), cancellationToken);
            await harness.Control.StopAsync(agentId, cancellationToken);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { Console.Error.WriteLine($"Retained Codex projection fixture: {root}"); }
            catch (UnauthorizedAccessException) { Console.Error.WriteLine($"Retained Codex projection fixture: {root}"); }
        }
    }
}
