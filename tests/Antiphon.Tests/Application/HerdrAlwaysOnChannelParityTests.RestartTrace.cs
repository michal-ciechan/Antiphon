using System.Buffers;
using System.Text;
using System.Text.Unicode;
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
            var capturesDuringRestarts = captureAttempts;
            // Keep the real pane first and make the diagnostic tail large enough to truncate.
            fake.SeedDetectedAgent("w2:p1", HerdrAgentKinds.Grok, new string('\u754c', 10_000));
            var error = await Should.ThrowAsync<KeyNotFoundException>(() => trace.GetAsync());
            error.Message.ShouldBe($"Session '{sessionId}' was not found.");
            error.InnerException.ShouldBeNull();
            error.StackTrace.ShouldNotBeNull().ShouldContain("SessionRunnerRuntime.GetAsync");
            capturesDuringRestarts.ShouldBe(0);
            captureAttempts.ShouldBe(1, "capture runs only for the failed lookup");

            var output = TestContext.Current!.Output.GetStandardOutput();
            if (captureThrows)
            {
                output.ShouldNotContain("Herdr restart trace");
                return;
            }

            output.ShouldContain("Herdr restart trace");
            var diagnostic = output[output.IndexOf("Herdr restart trace", StringComparison.Ordinal)..];
            diagnostic.ShouldContain("first restart completed");
            diagnostic.ShouldContain("second restart completed");
            diagnostic.ShouldContain("runner=[] sidecar=missing");
            diagnostic.ShouldContain("last-pane=HerdrRestartPresumedDead");
            diagnostic.ShouldContain("PredictionMarkets/Orch/Standing (w1:p1)");
            diagnostic.TrimEnd().ShouldEndWith("[truncated]");
            Encoding.UTF8.GetByteCount(diagnostic).ShouldBeLessThanOrEqualTo(4096);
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
        private const int MaxOutputBytes = 4 * 1024;
        private readonly string[] _completedRestarts = new string[3];
        private int _completedCount;
        private (string Status, AgentExitReason ExitReason, DateTime? Generation)? _lastLookup;

        public async Task RestartAsync(string phase)
        {
            await runner.SimulateRunnerRestartAsync();
            if (_completedCount < _completedRestarts.Length)
                _completedRestarts[_completedCount++] = phase;
        }

        public async Task<SessionRunnerSessionDto> GetAsync()
        {
            SessionRunnerSessionDto session;
            try
            {
                session = await runner.GetAsync(sessionId, CancellationToken.None);
            }
            catch (KeyNotFoundException)
            {
                try
                {
                    beforeCapture?.Invoke();
                    var sessions = await runner.ListAsync(CancellationToken.None);
                    TestContext.Current?.Output.WriteLine(Format(sessions));
                }
                catch (Exception)
                {
                    // The diagnostic is best effort, including test-output writes.
                }

                throw;
            }

            _lastLookup = (session.Status, session.ExitReason, session.AcceptedStartedAt);
            return session;
        }

        private string Format(IReadOnlyList<SessionRunnerSessionDto> sessions)
        {
            const string truncated = " [truncated]";
            Span<byte> utf8 = stackalloc byte[MaxOutputBytes - truncated.Length - Environment.NewLine.Length];
            var written = 0;
            foreach (var part in Describe(sessions))
            {
                var status = Utf8.FromUtf16(part, utf8[written..], out _, out var bytesWritten);
                written += bytesWritten;
                if (status == OperationStatus.DestinationTooSmall)
                    return Encoding.UTF8.GetString(utf8[..written]) + truncated;
            }

            return Encoding.UTF8.GetString(utf8[..written]);
        }

        private IEnumerable<string> Describe(IReadOnlyList<SessionRunnerSessionDto> sessions)
        {
            yield return $"Herdr restart trace for {sessionId:D}{Environment.NewLine}";
            for (var i = 0; i < _completedCount; i++)
                yield return $"{_completedRestarts[i]} completed{Environment.NewLine}";
            if (_lastLookup is { } last)
                yield return $"prior lookup={last.Status}:{last.ExitReason}(generation={last.Generation:O}){Environment.NewLine}";

            yield return "lookup failed: runner=[";
            var separator = "";
            foreach (var session in sessions)
            {
                yield return $"{separator}{session.SessionId:D}:{session.Status}:{session.ExitReason}(generation={session.AcceptedStartedAt:O})";
                separator = ", ";
            }

            var path = HerdrPaneSidecar.PathFor(logs, sessionId);
            var sidecar = HerdrPaneSidecar.TryLoad(path);
            yield return "] sidecar=";
            if (sidecar is null)
            {
                yield return File.Exists(path) ? "unreadable" : "missing";
            }
            else
            {
                yield return sidecar.WorkspaceLabel ?? "";
                yield return "/";
                yield return sidecar.TabLabel ?? "";
                yield return $"/{sidecar.PaneId}(child={sidecar.ChildPid}, generation={sidecar.AcceptedStartedAt:O})";
            }

            var lastPane = HerdrLastPane.TryLoad(logs, sessionId);
            yield return $" last-pane={lastPane?.ExitReason ?? "missing"} ({lastPane?.PaneId}, generation={lastPane?.AcceptedStartedAt:O})";

            var methods = fake.Requests.TakeLast(12).Select(r => r.GetProperty("method").GetString());
            var connectionFaults = fake.ConnectionFaults.TakeLast(4).Select(DescribeFault);
            yield return $"{Environment.NewLine}recent RPCs=[{string.Join(", ", methods)}] listener-fault={DescribeFault(fake.ListenerFault)} "
                + $"recent connection-faults=[{string.Join(", ", connectionFaults)}]{Environment.NewLine}panes=[";

            separator = "";
            foreach (var workspace in fake.Workspaces)
            foreach (var tab in workspace.Tabs)
            foreach (var pane in tab.Panes)
            {
                yield return separator;
                yield return workspace.Label;
                yield return "/";
                yield return tab.Label;
                yield return "/";
                yield return pane.Label ?? pane.Title ?? "unlabelled";
                yield return $" ({pane.PaneId})";
                separator = ", ";
            }

            yield return "]";
        }

        private static string DescribeFault(Exception? fault) => fault is null
            ? "none"
            : $"{fault.GetType().Name}(0x{fault.HResult:X8})";
    }
}
