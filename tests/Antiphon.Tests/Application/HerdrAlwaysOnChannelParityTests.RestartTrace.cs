using Antiphon.Server.Application.Dtos;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.SessionRunner.Tests;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

public partial class HerdrAlwaysOnChannelParityTests
{
    [Test]
    public async Task Missing_session_after_second_restart_reports_prior_sidecar_retirement()
    {
        var logs = Directory.CreateTempSubdirectory("antiphon-herdr-restart-").FullName;
        try
        {
            await using var fake = new FakeHerdrServer();
            var pane = fake.SeedDetectedAgent("w1:p1", HerdrAgentKinds.Grok, "Standing");
            var workspace = fake.Workspaces.Single();
            workspace.Label = "PredictionMarkets";
            workspace.Tabs.Single().Label = "Orch";
            fake.SetPaneProcessInfo(pane.PaneId, shellPid: 1);
            fake.ClearDetectedAgent(pane.PaneId);
            var sessionId = Guid.NewGuid();
            new HerdrPaneSidecar
            {
                SessionId = sessionId,
                WorkspaceKey = "none",
                WorkspaceId = pane.WorkspaceId,
                WorkspaceLabel = workspace.Label,
                TabId = pane.TabId,
                TabLabel = workspace.Tabs.Single().Label,
                PaneId = pane.PaneId,
                AgentKind = HerdrAgentKinds.Grok,
                // No real process belongs to this restored, empty pane.
                LaunchedAtUtc = DateTime.UtcNow,
            }.SaveAtomic(HerdrPaneSidecar.PathFor(logs, sessionId));

            fake.Start();
            await fake.WaitUntilListeningAsync();
            var client = new HerdrClient(Options.Create(new HerdrSettings
            {
                Enabled = true,
                SocketPath = fake.EndpointPath,
            }));
            await using var runner = new DirectSessionRunnerClient(logs, herdrClient: client);
            var trace = new HerdrRestartTrace(runner, sessionId);

            await trace.RestartAsync("first restart");
            (await runner.ListAsync(CancellationToken.None)).ShouldHaveSingleItem().Status.ShouldBe("Exited");
            File.Exists(HerdrPaneSidecar.PathFor(logs, sessionId)).ShouldBeFalse();
            HerdrLastPane.TryLoad(HerdrLastPane.PathFor(logs, sessionId)).ShouldNotBeNull();

            await trace.RestartAsync("second restart");
            var error = await Should.ThrowAsync<KeyNotFoundException>(() => trace.GetAsync());
            error.Message.ShouldContain($"first restart after: runner=[{sessionId:D}:Exited:HerdrRestartPresumedDead");
            error.Message.ShouldContain("second restart after: runner=[] sidecar=missing");
            error.Message.ShouldContain("PredictionMarkets/Orch/Standing (w1:p1)");
        }
        finally
        {
            Directory.Delete(logs, recursive: true);
        }
    }

    private sealed class HerdrRestartTrace(DirectSessionRunnerClient runner, Guid sessionId)
    {
        public Task RestartAsync(string phase) => runner.SimulateRunnerRestartAsync();

        public Task<SessionRunnerSessionDto> GetAsync() => runner.GetAsync(sessionId, CancellationToken.None);
    }
}
