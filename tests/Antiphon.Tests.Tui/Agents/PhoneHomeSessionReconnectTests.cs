using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Agents;

/// <summary>
/// CARD-0683. The server2 runner once answered 404 for sessions it had reported as running. A
/// runner's sessions belong to its process, not to its phone-home connection, so a dropped socket
/// must leave them in place for the next connection, and so must it leave a launch that is still
/// under way. The real registration, sockets, command dispatcher and session table run here.
/// </summary>
[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class PhoneHomeSessionReconnectTests
{
    [Test]
    [Timeout(120_000)]
    public async Task C0683_A_live_session_answers_the_same_after_the_socket_drops_and_reconnects(CancellationToken ct)
    {
        var line = new ConnectRequests();
        await using var host = await PhoneHomeTestHost.StartAsync(
            configureServices: services => services.AddSingleton<IStartupFilter>(line));
        var root = Directory.CreateTempSubdirectory("c683-reconnect-").FullName;
        var runtime = new SessionRunnerRuntime(
            Options.Create(new SessionRunnerSettings { SessionLogPath = Path.Combine(root, "sessions") }),
            NullLogger<SessionRunnerRuntime>.Instance);
        try
        {
            var sessionId = Guid.NewGuid();
            var generation = SessionGeneration.Normalize(DateTime.UtcNow.AddMinutes(-5));
            var child = new QuietChild();
            var session = new SessionRunnerRuntime.RunnerSession(
                sessionId, new SessionRunnerSettings { SessionLogPath = Path.Combine(root, "sessions") },
                new SessionRunnerEventHub(), NullLogger<SessionRunnerRuntime>.Instance);
            session.BindDialogChildForTest(child, generation, "ready");
            runtime.Track(session);

            var settings = new PhoneHomeSettings
            {
                Enabled = true,
                RunnerId = host.AllowedRunnerId,
                ServerOrigin = host.Http.BaseAddress!.ToString(),
                SecretPath = Path.Combine(root, "secret"),
                StoreIdPath = Path.Combine(root, "store"),
                CapacityStatePath = Path.Combine(root, "capacity"),
                LaunchGenerationsPath = Path.Combine(root, "generations"),
                AllowedCwd = "/work",
                HeartbeatSeconds = 1,
                ReconnectBackoffMs = 50,
                ReconnectBackoffMaxMs = 100,
            };
            await File.WriteAllTextAsync(settings.SecretPath, host.Secret, ct);
            var gate = new PhoneHomeAdoptionGate();
            gate.SignalReady();
            using var service = new PhoneHomeConnectionService(
                Options.Create(settings), gate,
                new PhoneHomeCommandDispatcher(
                    new PhoneHomeRuntimeAdapter(runtime, new RunnerBuildDto("test", null, DateTime.UtcNow, DateTime.UtcNow)),
                    settings),
                runtime, new PlainHttpFactory(), TimeProvider.System,
                NullLogger<PhoneHomeConnectionService>.Instance);
            await service.StartAsync(ct);
            try
            {
                var first = await host.WaitLiveAsync();
                host.Directory.MarkRecovered(first);
                var before = await host.Directory.Resolve(host.AllowedRunnerId).GetAsync(sessionId, ct);
                before.Status.ShouldBe("Running");
                before.AcceptedStartedAt.ShouldBe(generation);

                line.DropLatest();

                await ReconnectedAsync(host, first, ct);

                var after = await host.Directory.Resolve(host.AllowedRunnerId).GetAsync(sessionId, ct);
                after.SessionId.ShouldBe(sessionId);
                after.Status.ShouldBe("Running");
                after.AcceptedStartedAt.ShouldBe(generation, "the same generation, not a relaunch");
                after.StartedAt.ShouldBe(before.StartedAt);
                (await host.Directory.Resolve(host.AllowedRunnerId).ListAsync(ct))
                    .ShouldHaveSingleItem().SessionId.ShouldBe(sessionId);
                child.Kills.ShouldBe(0, "a dropped connection stops no child");
            }
            finally
            {
                await service.StopAsync(CancellationToken.None);
            }
        }
        finally
        {
            await runtime.DisposeAsync();
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    [Timeout(120_000)]
    public async Task C0683_A_launch_under_way_survives_the_socket_and_the_server_can_still_stop_it(CancellationToken ct)
    {
        var line = new ConnectRequests();
        await using var host = await PhoneHomeTestHost.StartAsync(
            configureServices: services => services.AddSingleton<IStartupFilter>(line));
        await using var runner = new PhoneHomeLaunchRunner();
        var gate = runner.HoldAfterHostStarted();
        using var service = runner.ConnectTo(host);
        await service.StartAsync(ct);
        try
        {
            var first = await host.WaitLiveAsync();
            host.Directory.MarkRecovered(first);
            var launch = host.Directory.Resolve(host.AllowedRunnerId).StartAsync(runner.SessionId, runner.Spec, ct);
            await gate.Entered.WaitAsync(ct);

            line.DropLatest();

            (await Should.ThrowAsync<PhoneHomeTransportException>(() => launch))
                .Code.ShouldBe(PhoneHomeProblemTypes.ConnectionClosedInFlight);
            // The launch is still held, so the reconnect did not wait for it.
            await ReconnectedAsync(host, first, ct);
            var client = host.Directory.Resolve(host.AllowedRunnerId);
            var starting = await client.GetAsync(runner.SessionId, ct);
            starting.Status.ShouldBe("Starting");
            starting.AcceptedStartedAt.ShouldBe(runner.Generation);

            var resend = client.StartAsync(runner.SessionId, runner.Spec, ct);
            gate.Release();

            var acked = await resend;
            acked.Status.ShouldBe("Running");
            acked.HostPid.ShouldBe(starting.HostPid, "the first launch answers; no second one starts");
            runner.Runtime.StartCoreSessionRegistrations.ShouldBe(1);

            // What the server's deferred kill intent sends when it gave up on the launch meanwhile.
            var killed = await client.KillGenerationAsync(runner.SessionId, runner.Generation, ct);
            killed.Outcome.ShouldBe(KillGenerationOutcomes.Killed);
            (await client.GetAsync(runner.SessionId, ct)).Status.ShouldBe("Exited");
        }
        finally
        {
            gate.Release();
            await service.StopAsync(CancellationToken.None);
        }
    }

    [Test]
    [Timeout(120_000)]
    public async Task C0683_The_runners_stop_ends_a_launch_whose_connection_is_gone(CancellationToken ct)
    {
        var line = new ConnectRequests();
        await using var host = await PhoneHomeTestHost.StartAsync(
            configureServices: services => services.AddSingleton<IStartupFilter>(line));
        await using var runner = new PhoneHomeLaunchRunner();
        var gate = runner.HoldAfterHostStarted();
        using var service = runner.ConnectTo(host);
        await service.StartAsync(ct);
        try
        {
            var first = await host.WaitLiveAsync();
            host.Directory.MarkRecovered(first);
            var launch = host.Directory.Resolve(host.AllowedRunnerId).StartAsync(runner.SessionId, runner.Spec, ct);
            await gate.Entered.WaitAsync(ct);
            var hostPid = (await runner.GetAsync()).HostPid.ShouldNotBeNull();
            line.DropLatest();
            await Should.ThrowAsync<PhoneHomeTransportException>(() => launch);
            await ReconnectedAsync(host, first, ct);

            var stop = service.StopAsync(CancellationToken.None);
            gate.Release();
            await stop.WaitAsync(ct);

            // Nothing is awaited here: the stop itself returned after the launch had cleaned up.
            runner.Runtime.List().ShouldBeEmpty();
            await runner.ShouldHoldNothingAsync(hostPid);
        }
        finally
        {
            gate.Release();
            await service.StopAsync(CancellationToken.None);
        }
    }

    [Test]
    [Timeout(120_000)]
    public async Task C0683_A_request_queued_behind_a_launch_does_not_hold_up_the_reconnect(CancellationToken ct)
    {
        var line = new ConnectRequests();
        await using var host = await PhoneHomeTestHost.StartAsync(
            configureServices: services => services.AddSingleton<IStartupFilter>(line));
        await using var runner = new PhoneHomeLaunchRunner();
        var gate = await runner.HoldAtTheSessionGateAsync();
        using var service = runner.ConnectTo(host);
        try
        {
            var (first, launch, resize) = await LaunchWithAQueuedResizeAsync(host, runner, service, ct);

            line.DropLatest();

            await Should.ThrowAsync<PhoneHomeTransportException>(() => launch);
            await Should.ThrowAsync<PhoneHomeTransportException>(() => resize);
            // The launch is still held, and the resize still behind it.
            await ReconnectedAsync(host, first, ct).WaitAsync(TimeSpan.FromSeconds(15), ct);
            var resend = host.Directory.Resolve(host.AllowedRunnerId).StartAsync(runner.SessionId, runner.Spec, ct);
            gate.Release();
            gate = null;
            (await resend).Status.ShouldBe("Running");
            runner.Runtime.StartCoreSessionRegistrations.ShouldBe(1);
        }
        finally
        {
            gate?.Release();
            await service.StopAsync(CancellationToken.None);
        }
    }

    [Test]
    [Timeout(120_000)]
    public async Task C0683_A_request_queued_behind_a_launch_does_not_hold_up_the_runners_stop(CancellationToken ct)
    {
        await using var host = await PhoneHomeTestHost.StartAsync();
        await using var runner = new PhoneHomeLaunchRunner();
        var gate = await runner.HoldAtTheSessionGateAsync();
        using var service = runner.ConnectTo(host);
        try
        {
            var (_, launch, resize) = await LaunchWithAQueuedResizeAsync(host, runner, service, ct);

            // Nobody releases the launch: only the stop itself can end it.
            await service.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15), ct);

            runner.Runtime.List().ShouldBeEmpty();
            runner.GenerationIsRecorded.ShouldBeFalse("no process existed, so the next runner may start it");
            await Should.ThrowAsync<PhoneHomeTransportException>(() => launch);
            await Should.ThrowAsync<PhoneHomeTransportException>(() => resize);
        }
        finally
        {
            gate.Release();
            await service.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>The last connection joins its requests, so a launch must not wait for that to hear of the stop.</summary>
    [Test]
    [Timeout(120_000)]
    public async Task C0683_The_runners_stop_ends_a_launch_before_the_last_connection_has_ended(CancellationToken ct)
    {
        await using var host = await PhoneHomeTestHost.StartAsync();
        var probe = new DeafProbe();
        await using var runner = new PhoneHomeLaunchRunner(probe: probe);
        var gate = await runner.HoldAtTheSessionGateAsync();
        using var service = runner.ConnectTo(host);
        try
        {
            await service.StartAsync(ct);
            host.Directory.MarkRecovered(await host.WaitLiveAsync());
            var client = host.Directory.Resolve(host.AllowedRunnerId);
            var launch = client.StartAsync(runner.SessionId, runner.Spec, ct);
            await runner.AcceptedAsync();
            var asked = client.GetProviderAuthAsync("claude", ct);
            await probe.Entered.Task.WaitAsync(ct);

            var stop = service.StopAsync(CancellationToken.None);

            await PhoneHomeLaunchRunner.UntilAsync(() => !runner.GenerationIsRecorded, "the launch ended");
            stop.IsCompleted.ShouldBeFalse("the connection still waits for the probe");
            probe.Answer.SetResult();
            await stop.WaitAsync(ct);
            await Should.ThrowAsync<PhoneHomeTransportException>(() => launch);
            await Should.ThrowAsync<PhoneHomeTransportException>(() => asked);
        }
        finally
        {
            probe.Answer.TrySetResult();
            gate.Release();
            await service.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>A request that does not hear the end of its connection.</summary>
    private sealed class DeafProbe : IProviderAuthProbe
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<RunnerProviderAuthDto> ProbeAsync(string provider, CancellationToken ct)
        {
            Entered.TrySetResult();
            await Answer.Task;
            return new RunnerProviderAuthDto(provider, true, "test", null, DateTimeOffset.UtcNow, null);
        }
    }

    /// <summary>A launch that holds the runner's mutation lock, and a resize of another session behind it.</summary>
    private static async Task<(PhoneHomeLiveConnection Connection, Task Launch, Task Resize)> LaunchWithAQueuedResizeAsync(
        PhoneHomeTestHost host, PhoneHomeLaunchRunner runner, PhoneHomeConnectionService service, CancellationToken ct)
    {
        await service.StartAsync(ct);
        var connection = await host.WaitLiveAsync();
        host.Directory.MarkRecovered(connection);
        var client = host.Directory.Resolve(host.AllowedRunnerId);
        var launch = client.StartAsync(runner.SessionId, runner.Spec, ct);
        await runner.AcceptedAsync();
        var resize = client.ResizeAsync(Guid.NewGuid(), 100, 30, ct);
        await PhoneHomeLaunchRunner.UntilAsync(() => service.InFlight == 2, "the resize reached the runner");
        return (connection, launch, resize);
    }

    /// <summary>The runner reconnects by itself; the server gives each registration a higher epoch.</summary>
    private static async Task ReconnectedAsync(PhoneHomeTestHost host, PhoneHomeLiveConnection before, CancellationToken ct)
    {
        PhoneHomeLiveConnection? next = before;
        while (next is not { SocketOpen: true } || next.Epoch <= before.Epoch)
        {
            await Task.Delay(20, ct);
            next = host.Directory.SnapshotLive();
        }

        host.Directory.MarkRecovered(next);
    }

    /// <summary>Holds the runner's connect request, so the test can cut its TCP connection with no close frame.</summary>
    private sealed class ConnectRequests : IStartupFilter
    {
        private HttpContext? _latest;

        public void DropLatest() => Volatile.Read(ref _latest).ShouldNotBeNull().Abort();

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (HttpContext context, RequestDelegate rest) =>
            {
                if (context.Request.Path.Value?.EndsWith("/connect", StringComparison.Ordinal) == true)
                    Volatile.Write(ref _latest, context);
                await rest(context);
            });
            next(app);
        };
    }

    internal sealed class PlainHttpFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private sealed class QuietChild : ISessionChild
    {
        private int _kills;
        public int Kills => Volatile.Read(ref _kills);
        public Task<ChildStarted> LaunchAsync(RunnerLaunchRequest request, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task WriteAsync(string input, CancellationToken ct) => Task.CompletedTask;
        public Task ResizeAsync(int cols, int rows, CancellationToken ct) => Task.CompletedTask;
        public Task<bool> KillAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref _kills);
            return Task.FromResult(true);
        }
        public Task<ChildScreen?> ReadScreenAsync(CancellationToken ct) => Task.FromResult<ChildScreen?>(null);
        public event Action<ChildExit>? Exited { add { } remove { } }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
