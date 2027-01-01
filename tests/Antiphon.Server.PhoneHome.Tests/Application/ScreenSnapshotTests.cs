using System.Text.Json;
using Antiphon.Agents.Pty;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.Infrastructure;
using Antiphon.Tests.TestHelpers;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;
using RunnerSession = Antiphon.SessionRunner.SessionRunnerRuntime.RunnerSession;
using RunnerSettings = Antiphon.SessionRunner.SessionRunnerSettings;

namespace Antiphon.Tests.Application;

[Category("Integration")]
public sealed class ScreenSnapshotTests
{
    private static readonly DateTime Started = DateTime.UnixEpoch;

    [Test]
    public Task Ten_watchdog_scans_of_five_moving_screens_fit_the_socket_budget() =>
        ConnectedAsync(async (host, live, sessions, clock, logs, ct) =>
        {
            live.DispatchEligible = true; // This loopback host has no recovery pump.
            var client = new RunnerScopedSessionRunnerClient(host.Directory, host.AllowedRunnerId);
            var watchdog = new WatchdogService(new InMemoryWatchdogStore(), Runtime(client, host.App.Services),
                new WatchdogMatcher(), new WatchdogCooldownStore(), new MockEventBus(),
                Options.Create(new WatchdogSettings()), TimeProvider.System, NullLogger<WatchdogService>.Instance);
            var active = sessions.Select(s => new WatchdogActiveSession(s.SessionId, AgentKind.Raw, Started)).ToArray();
            for (var scan = 1; scan <= 10; scan++)
            {
                foreach (var session in sessions)
                    session.OutputForTest(scan + 1, $"\u001b[H\u001b[2KWorking {scan}");
                (await watchdog.RespondAsync(active, ct)).ShouldBe(0);
            }

            // Flush the real writer's counters. Only count Snapshot results, never the heartbeat.
            await live.RequestAsync(PhoneHomeOperation.Health, null, ct);
            clock.Advance(TimeSpan.FromHours(1));
            await live.RequestAsync(PhoneHomeOperation.Health, null, ct);
            await PhoneHomeHostedRunner.UntilAsync(() => logs.Entries.Any(e => e["Kinds"] != null), "hourly totals");
            var kinds = (string)logs.Entries.First(e => e["Kinds"] != null)["Kinds"]!;
            Console.WriteLine(kinds);
            var counts = kinds.Split(' ').Single(k => k.StartsWith("Snapshot=", StringComparison.Ordinal)).Split('/');
            counts[1].ShouldBe("50");
            long.Parse(counts[2]).ShouldBeInRange(150_000, 500_000);
            long.Parse(counts[3]).ShouldBeInRange(1, 99_999); // 100 s at the default scan interval
            sessions.Sum(s => s.LiveBufferMaterializations).ShouldBe(0);
        });

    [Test]
    public Task Phone_home_screen_then_full_keeps_each_validator_with_its_own_body() =>
        ConnectedAsync(async (host, live, sessions, _, _, ct) =>
        {
            var client = new PhoneHomeRunnerClient(live);
            await CheckReadsAsync(client, host.App.Services, sessions[0], ct);
        });

    [Test]
    public async Task An_older_runner_gets_the_original_request_and_can_reuse_its_full_reply()
    {
        await using var host = await PhoneHomeTestHost.StartAsync();
        await using var peer = await host.ConnectPeerAsync(capabilities: new RunnerCapabilitiesDto(
            "UnixPty", "unix", "test", false, Features: [RunnerCapabilityFeatures.PtyConditionalReadV1]));
        var id = Guid.NewGuid();
        peer.Reply = request => new PhoneHomeFrame(PhoneHomeFrameKind.Result, request.Epoch, request.RequestId,
            request.Operation, JsonSerializer.SerializeToElement(
                request.Payload!.Value.TryGetProperty("ifNoneMatch", out _) ? (object)new { notModified = true }
                    : new RunnerSnapshotDto(id, "history", "visible", 1, Started), PhoneHomeFraming.Json), Match: "legacy");
        var client = new PhoneHomeRunnerClient(await host.WaitLiveAsync());
        var screen = await Runtime(client, host.App.Services).TryGetLiveSnapshotAsync(id, CancellationToken.None);
        screen.ShouldNotBeNull();
        screen.RawOutput.ShouldBe("history");
        (await client.GetSnapshotAsync(id, CancellationToken.None)).RawOutput.ShouldBe("history");
        var requests = peer.Incoming.Where(f => f.Operation == PhoneHomeOperation.Snapshot).ToArray();
        requests.Length.ShouldBe(2);
        requests[0].Payload!.Value.EnumerateObject().Select(p => p.Name).ShouldBe(["sessionId"]);
        requests[1].Payload!.Value.GetProperty("ifNoneMatch").GetString().ShouldBe("legacy");
    }

    [Test]
    public async Task Desktop_http_preserves_recorded_dialog_and_readiness_decisions_and_separate_304s()
    {
        var root = Directory.CreateTempSubdirectory("screen-http-");
        try
        {
            var settings = new RunnerSettings { SessionLogPath = root.FullName };
            await using var runtime = new SessionRunnerRuntime(Options.Create(settings), NullLogger<SessionRunnerRuntime>.Instance);
            var session = Arm(runtime, settings);
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], EnvironmentName = "Test" });
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            builder.Services.AddSingleton(runtime);
            await using var app = builder.Build();
            app.MapSessionObservationRoutes();
            using var stop = new CancellationTokenSource(LoadTimeoutBounds.PhoneHomeSignalWait);
            await app.StartAsync(stop.Token);
            var origin = app.Urls.Single();
            new Uri(origin).Port.ShouldNotBe(17204);
            using var http = new HttpClient();
            var client = new SessionRunnerHttpClient(http, new HttpFactory(),
                Options.Create(new Antiphon.Server.Application.Settings.SessionRunnerSettings { BaseUrl = origin }));
            await CheckReadsAsync(client, app.Services, session, stop.Token);

            var path = $"sessions/{session.SessionId}/snapshot";
            using var screen = await http.GetAsync(path + "?screenOnly=true", stop.Token);
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.IfNoneMatch.Add(screen.Headers.ETag!);
            using var full = await http.SendAsync(request, stop.Token);
            full.StatusCode.ShouldBe(System.Net.HttpStatusCode.OK);
            full.Headers.ETag.ShouldNotBe(screen.Headers.ETag);
        }
        finally { root.Delete(recursive: true); }
    }

    private static async Task CheckReadsAsync(ISessionRunnerClient client, IServiceProvider services,
        RunnerSession session, CancellationToken ct)
    {
        var id = session.SessionId;
        var runtime = Runtime(client, services);
        var dialogs = new ProviderDialogObservationService(client);
        var sequence = 1;
        string[] captures =
        [
            ClaudeDialogFixture.CapturedPermissionFrame,
            ClaudeDialogFixture.ComposerScreen(),
            DockerStackDocuments.Read("tests/Antiphon.Agents.Pty.Tests/Fixtures/CodexStartup/v0160-idle.txt"),
            DockerStackDocuments.Read("tests/Antiphon.Agents.Pty.Tests/Fixtures/CodexStartup/v0160-running.txt"),
            DockerStackDocuments.Read("tests/Antiphon.Tests/Agents/Fixtures/grok-1.0.92/windows-dashboard-120x30.txt"),
        ];
        foreach (var capture in captures)
        {
            session.OutputForTest(++sequence, "\u001b[2J\u001b[H" + capture.ReplaceLineEndings("\r\n"));
            var copies = session.LiveBufferMaterializations;
            var screen = await runtime.TryGetLiveSnapshotAsync(id, ct);
            screen.ShouldNotBeNull();
            var full = await client.GetSnapshotAsync(id, ct);
            var again = await runtime.TryGetLiveSnapshotAsync(id, ct);
            var held = await client.GetSnapshotAsync(id, ct);
            full.RawOutput.Length.ShouldBeGreaterThan(250_000);
            held.ShouldBeSameAs(full);
            again.ShouldBe(screen);
            screen.RenderedScreen.ShouldBe(full.RenderedScreen);
            screen.LastSequence.ShouldBe(sequence);
            screen.AcceptedStartedAt.ShouldBe(full.AcceptedStartedAt);
            screen.Dialog.ShouldBe(full.Dialog);
            (await dialogs.ReadAsync(id, ct)).ShouldBe(full.Dialog);
            ClaudeDialogObservation.Observe(screen.RenderedScreen).ShouldBe(ClaudeDialogObservation.Observe(capture));
            CodexStartupScreen.Classify(full.RenderedScreen, full.RawOutput).Reason.ShouldBe(CodexStartupScreen.Classify(capture).Reason);
            GrokStartupScreen.Classify(full.RenderedScreen, full.RawOutput).Reason.ShouldBe(GrokStartupScreen.Classify(capture).Reason);
            screen.RawOutput.Length.ShouldBe(0);
            session.LiveBufferMaterializations.ShouldBe(copies + 1);
        }

        session.NoteInputForTest();
        (await dialogs.ReadAsync(id, ct))!.InputRevision.ShouldBe(1);
        session.LiveBufferMaterializations.ShouldBe(captures.Length);
    }

    private static AgentSessionRuntime Runtime(ISessionRunnerClient client, IServiceProvider services) =>
        new(client, new MockEventBus(), Options.Create(new AgentSessionSettings()),
            services.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System, NullLogger<AgentSessionRuntime>.Instance);

    private static RunnerSession Arm(SessionRunnerRuntime runtime, RunnerSettings settings)
    {
        // Isolate the snapshot traffic from the independent live event subscription.
        var session = new RunnerSession(Guid.NewGuid(), settings, new SessionRunnerEventHub(), NullLogger.Instance);
        session.ArmPtyReadForTest(Started, null, rows: 30);
        runtime.AdoptSessionForTests(session);
        var history = new byte[240_000];
        new Random(2926).NextBytes(history);
        var rows = Enumerable.Range(1, 28).Select(i => $"row {i:D2} " + new string('x', 104));
        session.OutputForTest(1, Convert.ToBase64String(history) + "\u001b[2J\u001b[H" + string.Join("\r\n", rows));
        return session;
    }

    private static async Task ConnectedAsync(Func<PhoneHomeTestHost, PhoneHomeLiveConnection, RunnerSession[],
        FakeTimeProvider, CapturingLoggerProvider, CancellationToken, Task> check)
    {
        await using var host = await PhoneHomeTestHost.StartAsync();
        var root = Directory.CreateTempSubdirectory("screen-phone-");
        try
        {
            var settings = new PhoneHomeSettings
            {
                Enabled = true, RunnerId = host.AllowedRunnerId, ServerOrigin = host.Http.BaseAddress!.ToString(),
                SecretPath = Path.Combine(root.FullName, "secret"), StoreIdPath = Path.Combine(root.FullName, "store"),
                CapacityStatePath = Path.Combine(root.FullName, "capacity"),
            };
            await File.WriteAllTextAsync(settings.SecretPath, host.Secret);
            var logs = new CapturingLoggerProvider();
            using var factory = LoggerFactory.Create(b => b.AddProvider(logs));
            var clock = new FakeTimeProvider();
            var options = new RunnerSettings { SessionLogPath = root.FullName };
            await using var runtime = new SessionRunnerRuntime(Options.Create(options), NullLogger<SessionRunnerRuntime>.Instance);
            var sessions = Enumerable.Range(0, 5).Select(_ => Arm(runtime, options)).ToArray();
            var adapter = new PhoneHomeRuntimeAdapter(runtime, new("test", null, DateTime.UtcNow, DateTime.UtcNow));
            using var service = new PhoneHomeConnectionService(Options.Create(settings), new PhoneHomeAdoptionGate(),
                new PhoneHomeCommandDispatcher(adapter, settings), runtime, new HttpFactory(), clock,
                factory.CreateLogger<PhoneHomeConnectionService>());
            using var stop = new CancellationTokenSource(LoadTimeoutBounds.PhoneHomeSignalWait);
            var connection = service.RunConnectionAsync(stop.Token);
            try
            {
                var live = await host.WaitLiveAsync(adoptedEpoch: () => service.Epoch);
                await check(host, live, sessions, clock, logs, stop.Token);
            }
            finally
            {
                stop.Cancel();
                await connection;
            }
        }
        finally { root.Delete(recursive: true); }
    }

    private sealed class HttpFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }
}
