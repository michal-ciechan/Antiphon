using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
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
    [Arguments(false)]
    [Arguments(true)]
    public async Task Missing_session_after_second_restart_reports_prior_sidecar_retirement(bool captureThrows)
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
            var captureAttempts = 0;
            var trace = new HerdrRestartTrace(runner, fake, logs, sessionId, beforeCapture: () =>
            {
                captureAttempts++;
                if (captureThrows)
                    throw new InvalidOperationException("Injected trace capture failure");
            });

            await Should.NotThrowAsync(() => trace.RestartAsync("first restart"),
                "diagnostic capture cannot interrupt a successful restart");
            var retired = (await runner.ListAsync(CancellationToken.None)).ShouldHaveSingleItem();
            retired.Status.ShouldBe("Exited");
            retired.ExitReason.ShouldBe(AgentExitReason.HerdrRestartPresumedDead);
            File.Exists(HerdrPaneSidecar.PathFor(logs, sessionId)).ShouldBeFalse();
            HerdrLastPane.TryLoad(HerdrLastPane.PathFor(logs, sessionId)).ShouldNotBeNull();

            await trace.RestartAsync("second restart");
            // Keep the real pane first and make the diagnostic tail large enough to truncate.
            fake.SeedTab(workspace.WorkspaceId, new string('\u754c', 10_000));
            var error = await Should.ThrowAsync<KeyNotFoundException>(() => trace.GetAsync());
            error.Message.ShouldBe($"Session '{sessionId}' was not found.");
            error.InnerException.ShouldBeNull();
            error.StackTrace.ShouldNotBeNull().ShouldContain("SessionRunnerRuntime.GetAsync");
            captureAttempts.ShouldBe(1, "capture runs only for the failed lookup");

            var output = TestContext.Current!.Output.GetStandardOutput();
            if (captureThrows)
            {
                output.ShouldNotContain("Herdr restart trace");
                return;
            }

            output.ShouldContain("Herdr restart trace");
            var diagnostic = output[output.IndexOf("Herdr restart trace", StringComparison.Ordinal)..].TrimEnd();
            diagnostic.ShouldContain("first restart completed");
            diagnostic.ShouldContain("second restart completed");
            diagnostic.ShouldContain("runner=[] sidecar=missing");
            diagnostic.ShouldContain("last-pane=HerdrRestartPresumedDead");
            diagnostic.ShouldContain("PredictionMarkets/Orch/Standing (w1:p1)");
            diagnostic.ShouldEndWith("[truncated]");
            System.Text.Encoding.UTF8.GetByteCount(diagnostic).ShouldBeLessThanOrEqualTo(4096);
        }
        finally
        {
            Directory.Delete(logs, recursive: true);
        }
    }

    private sealed class HerdrRestartTrace(
        DirectSessionRunnerClient runner, FakeHerdrServer fake, string logs, Guid sessionId,
        Action? beforeCapture = null)
    {
        private readonly List<string> _transitions = [];

        public async Task RestartAsync(string phase)
        {
            await CaptureAsync($"{phase} before");
            var requestCount = fake.Requests.Count;
            await runner.SimulateRunnerRestartAsync();
            await CaptureAsync($"{phase} after");
            var methods = fake.Requests.Skip(requestCount).Select(r => r.GetProperty("method").GetString());
            _transitions.Add($"{phase} RPCs=[{string.Join(", ", methods)}]");
        }

        public async Task<SessionRunnerSessionDto> GetAsync()
        {
            try
            {
                return await runner.GetAsync(sessionId, CancellationToken.None);
            }
            catch (KeyNotFoundException ex)
            {
                await CaptureAsync("lookup failed");
                var panes = fake.Workspaces.SelectMany(w => w.Tabs.SelectMany(t => t.Panes.Select(p =>
                    $"{w.Label}/{t.Label}/{p.Label ?? p.Title ?? "unlabelled"} ({p.PaneId})")));
                var connectionFaults = fake.ConnectionFaults.TakeLast(4).Select(DescribeFault);
                throw new KeyNotFoundException(
                    $"{ex.Message}{Environment.NewLine}{string.Join(Environment.NewLine, _transitions)}{Environment.NewLine}"
                    + $"panes=[{string.Join(", ", panes)}] listener-fault={DescribeFault(fake.ListenerFault)} "
                    + $"connection-faults=[{string.Join(", ", connectionFaults)}]", ex);
            }
        }

        private async Task CaptureAsync(string phase)
        {
            beforeCapture?.Invoke();
            var sessions = await runner.ListAsync(CancellationToken.None);
            var entries = sessions.Select(s => $"{s.SessionId:D}:{s.Status}:{s.ExitReason}(generation={s.AcceptedStartedAt:O})");
            var path = HerdrPaneSidecar.PathFor(logs, sessionId);
            var sidecar = HerdrPaneSidecar.TryLoad(path);
            var active = sidecar is null
                ? File.Exists(path) ? "unreadable" : "missing"
                : $"{sidecar.WorkspaceLabel}/{sidecar.TabLabel}/{sidecar.PaneId}(child={sidecar.ChildPid}, generation={sidecar.AcceptedStartedAt:O})";
            var lastPane = HerdrLastPane.TryLoad(logs, sessionId);
            _transitions.Add($"{phase}: runner=[{string.Join(", ", entries)}] sidecar={active} "
                + $"last-pane={lastPane?.ExitReason ?? "missing"} ({lastPane?.PaneId}, generation={lastPane?.AcceptedStartedAt:O})");
        }

        private static string DescribeFault(Exception? fault) => fault is null
            ? "none"
            : $"{fault.GetType().Name}(0x{fault.HResult:X8})";
    }
}
