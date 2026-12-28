using System.Net;
using System.Text.Json;
using SessionRunnerSettings = Antiphon.SessionRunner.SessionRunnerSettings;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.SessionRunner.Tests;
using Antiphon.SessionRunner.Tests.TestHelpers;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration"), Timeout(10_000)]
public sealed class HerdrRunnerObservationTests
{
    private const string Remote = "runner-a";
    private static readonly DateTimeOffset T = new(2026, 12, 17, 1, 2, 3, TimeSpan.Zero);
    private static readonly TimeSpan Join = TimeSpan.FromSeconds(5);
    private static readonly RunnerBuildDto Build = new("test", "build2456", T.UtcDateTime, T.UtcDateTime);
    private static JsonSerializerOptions Json => PhoneHomeFraming.Json;
    private static JsonElement Wire(object value) => JsonSerializer.SerializeToElement(value, Json);
    private static void Absent(JsonElement row) => row.TryGetProperty("herdr", out _).ShouldBeFalse();
    private static JsonElement Sample(JsonElement row, string version, int protocol, DateTimeOffset time,
        params string[] missing)
    {
        row.TryGetProperty("herdr", out var sample).ShouldBeTrue("expected validated Herdr " + version);
        Names(sample, "version", "protocol", "observedAtUtc", "profile");
        sample.GetProperty("version").GetString().ShouldBe(version);
        sample.GetProperty("protocol").GetInt32().ShouldBe(protocol);
        sample.GetProperty("observedAtUtc").GetDateTimeOffset().ShouldBe(time);
        var profile = sample.GetProperty("profile");
        profile.GetProperty("unverified").GetBoolean().ShouldBe(protocol == 23);
        profile.GetProperty("replaysClosedPanes").GetBoolean().ShouldBe(protocol == 20);
        profile.GetProperty("unsupportedMethods").EnumerateArray().Select(m => m.GetString()).ShouldBe(missing);
        return profile;
    }

    private static void Names(JsonElement node, params string[] names) =>
        node.EnumerateObject().Select(p => p.Name).Order().ShouldBe(names.Order());

    private static void Advertised(JsonElement profile)
    {
        Names(profile, "unverified", "replaysClosedPanes", "unsupportedMethods", "capabilities");
        var flags = profile.GetProperty("capabilities");
        Names(flags, "liveHandoff", "detachedServerDaemon", "surfaceInterest", "healthCheck",
            "sshAgentRegistration", "endpointProtocolGeneration");
        flags.GetProperty("endpointProtocolGeneration").GetInt32().ShouldBe(1);
        foreach (var flag in flags.EnumerateObject().Where(p => p.Name != "endpointProtocolGeneration"))
            flag.Value.GetBoolean().ShouldBeTrue(flag.Name);
    }

    [Test]
    public async Task Probes_once_with_a_deadline(CancellationToken ct)
    {
        await using var fake = new FakeHerdrServer { Profile = FakeHerdrProfile.V095 };
        fake.Start();
        await fake.WaitUntilListeningAsync();
        foreach (var mode in new[] { "idle", "disabled", "observed", "late", "deadline", "stop", "malformed", "refused", "drop" })
        {
            await using var world = new World(fake, enabled: mode != "disabled");
            fake.PingProtocol = mode == "refused" ? 19 : 22;
            fake.TransformResult = mode == "malformed" ? (_, _) => "{}" : null;
            if (mode == "observed") await world.Client.ConnectAndValidateAsync(ct);
            var before = fake.Requests.Count;
            var ping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fake.BeforeRequest = name => { if (name == "ping") ping.TrySetResult(); };
            var gate = mode is "late" or "deadline" or "stop" or "drop" ? fake.GateMethod("ping") : null;
            var workers = world.Provider.GetServices<IHostedService>()
                .Where(x => x is not (HerdrEventPumpService or HerdrStatusPushService)).Cast<BackgroundService>().ToArray();
            try
            {
                foreach (var worker in workers) await worker.StartAsync(ct).WaitAsync(Join);
                if (gate is not null)
                {
                    await ping.Task.WaitAsync(Join);
                    world.Runtime.LiveSessionCount.ShouldBe(0);
                    Absent(world.Local());
                    world.Clock.Armed.ShouldBe(1);
                    var worker = workers.Single();
                    worker.ExecuteTask!.IsCompleted.ShouldBeFalse();
                    if (mode == "drop") gate.Drop();
                    if (mode == "late")
                    {
                        world.Clock.Advance(TimeSpan.FromMilliseconds(100));
                        gate.Release();
                    }
                    if (mode == "stop")
                    {
                        // Stop must cancel the in-flight ping without the deadline's help.
                        using var stop = new CancellationTokenSource(Join);
                        await worker.StopAsync(stop.Token);
                        world.Clock.Advance(TimeSpan.FromSeconds(1));
                        world.Clock.Fired.ShouldBeFalse();
                    }
                    if (mode == "deadline")
                    {
                        world.Clock.Advance(TimeSpan.FromSeconds(1));
                        world.Clock.Fired.ShouldBeTrue();
                    }
                }
                foreach (var worker in workers) await worker.ExecuteTask!.WaitAsync(Join);
                (fake.Requests.Count - before).ShouldBe(mode is "observed" or "disabled" ? 0 : 1, mode);
                world.Clock.Armed.ShouldBe(0);
                if (mode is "idle" or "observed" or "late")
                    Sample(world.Local(), "0.9.5", 22, world.Clock.GetUtcNow());
                else Absent(world.Local());
            }
            finally
            {
                gate?.Release();
                foreach (var worker in workers) await worker.StopAsync(CancellationToken.None).WaitAsync(Join);
            }
            if (mode is "malformed" or "refused" or "drop" or "deadline" or "stop")
            {
                fake.PingProtocol = 22;
                fake.TransformResult = null;
                await world.Client.ConnectAndValidateAsync(ct);
                Sample(world.Local(), "0.9.5", 22, world.Clock.GetUtcNow());
            }
        }

        // The Unix transport's connect hook can also model a denied Windows pipe,
        // without changing permissions on a real endpoint.
        if (!OperatingSystem.IsWindows())
        {
            await using var world = new World(fake);
            var probe = world.Provider.GetServices<IHostedService>().OfType<HerdrDiscoveryService>().Single();
            var saved = HerdrTransport.PendingConnectOverride.Value;
            var attempts = 0;
            try
            {
                HerdrTransport.PendingConnectOverride.Value = _ =>
                {
                    attempts++;
                    throw new UnauthorizedAccessException("Herdr endpoint access denied");
                };
                await probe.StartAsync(ct).WaitAsync(Join);
                await Should.NotThrowAsync(() => probe.ExecuteTask!.WaitAsync(Join));
                attempts.ShouldBe(1);
                Absent(world.Local());
            }
            finally
            {
                HerdrTransport.PendingConnectOverride.Value = saved;
                await probe.StopAsync(CancellationToken.None).WaitAsync(Join);
            }
            await world.Client.ConnectAndValidateAsync(ct);
            Sample(world.Local(), "0.9.5", 22, world.Clock.GetUtcNow());
        }
    }

    private sealed record Legacy(string Version, string[] SessionBackends);
    private sealed record OldHeartbeat(int Capacity);

    [Test]
    public async Task Reports_only_validated_observations(CancellationToken ct)
    {
        await using var fake = new FakeHerdrServer { Profile = FakeHerdrProfile.V095 };
        fake.Start();
        await fake.WaitUntilListeningAsync();
        await using var w = new World(fake);
        var localBefore = w.Local();
        var remoteBefore = Wire(w.Adapter.Capabilities());
        await w.RegisterAsync(ct);
        var registrationBefore = w.Http.Body.GetProperty("capabilities");
        Absent(registrationBefore);
        Absent(localBefore);
        Absent(remoteBefore);
        Absent(Wire(localBefore.Deserialize<RunnerCapabilitiesDto>(Json)!));
        Absent(Wire(Wire(new { capacity = 2 }).Deserialize<PhoneHomeCapacityHeartbeat>(Json)!));
        await w.Client.ConnectAndValidateAsync(ct);
        Advertised(Sample(w.Local(), "0.9.5", 22, T));
        var local = w.Local();
        var request = await w.RegisterAsync(ct);
        var registration = w.Http.Body.GetProperty("capabilities");
        foreach (var (current, old) in new[] { (local, localBefore), (registration, registrationBefore), (Wire(w.Adapter.Capabilities()), remoteBefore) })
        {
            Advertised(Sample(current, "0.9.5", 22, T));
            current.GetProperty("features").GetRawText().ShouldBe(old.GetProperty("features").GetRawText());
            current.GetProperty("build").GetRawText().ShouldBe(old.GetProperty("build").GetRawText());
            current.Deserialize<Legacy>(Json)!.Version.ShouldBe("build2456");
        }
        local.Deserialize<Legacy>(Json)!.SessionBackends.ShouldBe(new[] { SessionBackends.PtyHost, SessionBackends.Herdr });
        registration.Deserialize<Legacy>(Json)!.SessionBackends.ShouldBe(new[] { SessionBackends.PtyHost });
        request.Capacity.ShouldBe(2);
        fake.Requests.Count.ShouldBe(1);

        w.Desktop.Capabilities = local.Deserialize<RunnerCapabilitiesDto>(Json);
        await using var connection = await w.ConnectAsync(request, new());
        Advertised(Sample(await w.RowAsync(Remote, ct), "0.9.5", 22, T));
        Advertised(Sample(await w.RowAsync("desktop", ct), "0.9.5", 22, T));
        w.Desktop.ReadCapabilitiesAsync = _ => throw new HttpRequestException();
        Sample(await w.RowAsync("desktop", ct), "0.9.5", 22, T);
        w.Clock.Advance(TimeSpan.FromSeconds(181));
        Absent(await w.RowAsync("desktop", ct));
        w.Desktop.ReadCapabilitiesAsync = null;
        Sample(await w.RowAsync("desktop", ct), "0.9.5", 22, T);
        w.Desktop.ReadCapabilitiesAsync = _ => throw new JsonException();
        Absent(await w.RowAsync("desktop", ct));
        fake.Requests.Count.ShouldBe(1);

        fake.PingProtocol = 23;
        w.Client.Settings.AllowUnverifiedProtocol = false;
        await Should.ThrowAsync<HerdrProtocolMismatchException>(() => w.Client.ConnectAndValidateAsync(ct));
        Sample(w.Local(), "0.9.5", 22, T);
        w.Client.Settings.AllowUnverifiedProtocol = true;
        await w.Client.ConnectAndValidateAsync(ct);
        var at = w.Clock.GetUtcNow();
        w.Clock.Advance(TimeSpan.FromTicks(1));
        fake.FailMethod("agent.list", "unknown_method");
        await Should.ThrowAsync<HerdrApiException>(() => w.Client.AgentListAsync(ct));
        Advertised(Sample(w.Local(), "0.9.5", 23, at, "agent.list"));

        fake.Profile = FakeHerdrProfile.V082;
        await w.Client.ConnectAndValidateAsync(ct);
        Names(Sample(w.Local(), "0.8.2", 20, w.Clock.GetUtcNow()), "unverified", "replaysClosedPanes", "unsupportedMethods");
        fake.TransformResult = (_, _) => """{"type":"pong","protocol":20,"version":"0.8.2","capabilities":{}}""";
        await w.Client.ConnectAndValidateAsync(ct);
        var empty = Sample(w.Local(), "0.8.2", 20, w.Clock.GetUtcNow()).GetProperty("capabilities");
        Names(empty, "liveHandoff", "detachedServerDaemon", "surfaceInterest", "healthCheck", "sshAgentRegistration");
        foreach (var flag in empty.EnumerateObject()) flag.Value.GetBoolean().ShouldBeFalse();

        fake.TransformResult = null;
        foreach (var token in new[] { "/private/0.9.5", "0.9.5\n", new string('1', 65) })
        {
            await using var fresh = new World(fake);
            fake.Profile = FakeHerdrProfile.V095 with { Version = token };
            await fresh.Client.ConnectAndValidateAsync(ct);
            Absent(fresh.Local());
            Absent(Wire(fresh.Adapter.Capabilities()));
        }
    }

    [Test]
    public async Task Projects_the_live_heartbeat(CancellationToken ct)
    {
        await using var fake = new FakeHerdrServer();
        fake.Start();
        await fake.WaitUntilListeningAsync();
        await using var w = new World(fake);
        await w.Client.ConnectAndValidateAsync(ct);
        w.Desktop.Capabilities = w.Local().Deserialize<RunnerCapabilitiesDto>(Json);
        var registration = await w.RegisterAsync(ct);
        w.Directory.Register(registration);
        Absent(await w.RowAsync(Remote, ct));
        using var receiver = new PhoneHomeTestWebSocket
        {
            AfterSend = (socket, frame, _) =>
            {
                if (frame.Operation == PhoneHomeOperation.Health)
                    socket.Enqueue(frame with { Kind = PhoneHomeFrameKind.Result, Payload = Wire("Healthy") });
                return Task.CompletedTask;
            },
        };
        using var sender = new PhoneHomeTestWebSocket
        {
            AfterSend = (_, frame, _) => { receiver.Enqueue(frame); return Task.CompletedTask; },
        };
        var writer = new PhoneHomeConnectionWriter(sender, PhoneHomeProtocol.DefaultMaxMessageUtf8Bytes);
        await using var live = await w.ConnectAsync(registration, receiver);
        var loop = live.ReceiveLoopAsync(ct);
        var epoch = live.Epoch;
        async Task BarrierAsync()
        {
            var health = await new PhoneHomeRunnerClient(live).GetHealthAsync(ct).WaitAsync(Join);
            health.ShouldBe("\"Healthy\"");
            live.Capacity.ShouldBe(2);
        }
        async Task AssertBAsync(params string[] missing)
        {
            await BarrierAsync();
            Advertised(Sample(await w.RowAsync(Remote, ct), "0.9.5", 22, T.AddSeconds(1), missing));
            Sample(await w.RowAsync("desktop", ct), "0.8.2", 20, T);
            Absent(await w.RowAsync("runner-b", ct));
        }

        try
        {
            Sample(await w.RowAsync(Remote, ct), "0.8.2", 20, T);
            await w.Service.SendHeartbeatAsync(writer, epoch, ct);
            var older = sender.Sent.Single();
            older.Payload!.Value.Deserialize<OldHeartbeat>(Json)!.Capacity.ShouldBe(2);
            await BarrierAsync();

            w.Clock.Advance(TimeSpan.FromMilliseconds(500));
            fake.Profile = FakeHerdrProfile.V095 with { Version = "/private/0.9.5" };
            await w.Client.ConnectAndValidateAsync(ct);
            await w.Service.SendHeartbeatAsync(writer, epoch + 1, ct);
            await BarrierAsync();
            Sample(await w.RowAsync(Remote, ct), "0.8.2", 20, T);
            await w.Service.SendHeartbeatAsync(writer, epoch, ct);
            Absent(sender.Sent.Last().Payload!.Value);
            await BarrierAsync();
            var unknown = await w.RowAsync(Remote, ct);
            unknown.GetProperty("available").GetBoolean().ShouldBeTrue();
            Absent(unknown);

            w.Clock.Advance(TimeSpan.FromMilliseconds(500));
            fake.Profile = FakeHerdrProfile.V095;
            await w.Client.ConnectAndValidateAsync(ct);
            await w.Service.SendHeartbeatAsync(writer, epoch, ct);
            await AssertBAsync();

            var hold = sender.HoldNextSend();
            var busy = w.Service.SendHeartbeatAsync(writer, epoch, ct);
            await hold.Entered.Task.WaitAsync(Join);
            Task? pending = null;
            try
            {
                foreach (var method in new[] { "workspace.list", "agent.list" })
                {
                    fake.FailMethod(method, "unknown_method");
                    await Should.ThrowAsync<HerdrApiException>(() => w.Client.SendRequestAsync(method, new { }, ct));
                }
                pending = w.Service.SendHeartbeatAsync(writer, epoch, ct);
                pending.IsCompleted.ShouldBeFalse();
                await AssertBAsync();
            }
            finally
            {
                hold.Release.TrySetResult();
                await Task.WhenAll(busy, pending ?? Task.CompletedTask).WaitAsync(Join);
            }
            string[] missing = ["agent.list", "workspace.list"];
            await AssertBAsync(missing);
            receiver.Enqueue(older with { RequestId = Guid.NewGuid() });
            await AssertBAsync(missing);

            w.Clock.Advance(TimeSpan.FromSeconds(1));
            fake.Profile = FakeHerdrProfile.V095 with { Version = "0.9.4" };
            await w.Client.ConnectAndValidateAsync(ct);
            await w.Service.SendHeartbeatAsync(writer, epoch + 1, ct);
            await AssertBAsync(missing);
            sender.FailNextSend(new IOException("fixture write failure"));
            await Should.ThrowAsync<IOException>(() => w.Service.SendHeartbeatAsync(writer, epoch, ct));
            await AssertBAsync(missing);
            await w.Service.SendHeartbeatAsync(writer, epoch, ct);
            await BarrierAsync();
            Sample(await w.RowAsync(Remote, ct), "0.9.4", 22, T.AddSeconds(2));
            sender.Overlaps.ShouldBe(0);
        }
        finally
        {
            receiver.CompleteIncoming();
            await loop.WaitAsync(Join);
            w.Directory.Disconnect(live, "closed");
        }

        Absent(await w.RowAsync(Remote, ct));
        await using var legacy = await w.ConnectAsync(registration with { Capabilities = null }, new());
        var row = await w.RowAsync(Remote, ct);
        row.GetProperty("available").GetBoolean().ShouldBeTrue();
        Absent(row);
        await using var replacement = await w.ConnectAsync(await w.RegisterAsync(ct), new());
        w.Directory.Disconnect(legacy, "superseded");
        Sample(await w.RowAsync(Remote, ct), "0.9.4", 22, T.AddSeconds(2));
        w.Clock.Advance(TimeSpan.FromSeconds(61));
        var stale = await w.RowAsync(Remote, ct);
        stale.GetProperty("stale").GetBoolean().ShouldBeTrue();
        Absent(stale);
        w.Directory.Disconnect(replacement, "closed");
        Absent(await w.RowAsync(Remote, ct));
    }

    private sealed class ProbeClock() : FakeTimeProvider(T)
    {
        public int Armed;
        public bool Fired;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime != TimeSpan.FromSeconds(1)) return base.CreateTimer(callback, state, dueTime, period);
            Interlocked.Increment(ref Armed);
            return new TimerLease(this, base.CreateTimer(s => { Fired = true; callback(s); }, state, dueTime, period));
        }

        private sealed class TimerLease(ProbeClock clock, ITimer timer) : ITimer
        {
            private int _disposed;
            public bool Change(TimeSpan dueTime, TimeSpan period) => timer.Change(dueTime, period);
            public void Dispose()
            {
                timer.Dispose();
                if (Interlocked.Exchange(ref _disposed, 1) == 0) Interlocked.Decrement(ref clock.Armed);
            }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    private sealed class Capture : HttpMessageHandler, IHttpClientFactory
    {
        public JsonElement Body;
        public HttpClient CreateClient(string name) => new(this, false);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            request.Method.ShouldBe(HttpMethod.Post);
            Body = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsByteArrayAsync(ct));
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        }
    }

    private sealed class World : IAsyncDisposable
    {
        private readonly DirectoryInfo _root = System.IO.Directory.CreateTempSubdirectory("c2456-");
        public ProbeClock Clock { get; } = new();
        public Capture Http { get; } = new();
        public PhoneHomeTestHost.RecordingLocalClient Desktop { get; } = new();
        public PhoneHomeRunnerDirectory Directory { get; }
        public ServiceProvider Provider { get; }
        public SessionRunnerRuntime Runtime { get; }
        public HerdrClient Client { get; }
        public PhoneHomeRuntimeAdapter Adapter { get; }
        public PhoneHomeConnectionService Service { get; }

        public World(FakeHerdrServer fake, bool enabled = true)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<TimeProvider>(Clock);
            services.AddHerdrRunner<SessionRunnerRuntime>(new ConfigurationBuilder().Build());
            services.Configure<HerdrSettings>(options =>
            {
                options.Enabled = enabled;
                options.ConnectTimeoutMs = 1000;
                options.SocketPath = fake.EndpointPath;
            });
            services.AddSingleton(sp => new SessionRunnerRuntime(
                Options.Create(new SessionRunnerSettings { SessionLogPath = _root.FullName }),
                NullLogger<SessionRunnerRuntime>.Instance, sp.GetRequiredService<HerdrClient>(), timeProvider: Clock));
            services.AddHerdrRunnerHostedServices();
            Provider = services.BuildServiceProvider();
            Client = Provider.GetRequiredService<HerdrClient>();
            Runtime = Provider.GetRequiredService<SessionRunnerRuntime>();
            Adapter = new PhoneHomeRuntimeAdapter(Runtime, Build);
            var settings = new PhoneHomeSettings
            {
                Enabled = true, RunnerId = Remote, ServerOrigin = "http://127.0.0.1:1", Capacity = 2,
                AllowedCwd = _root.FullName, CapacityStatePath = Path.Combine(_root.FullName, "capacity"),
                SecretPath = Path.Combine(_root.FullName, "test"), StoreIdPath = Path.Combine(_root.FullName, "store"),
            };
            File.WriteAllText(settings.SecretPath, Guid.NewGuid().ToString("N"));
            Service = new(Options.Create(settings), new PhoneHomeAdoptionGate(),
                new PhoneHomeCommandDispatcher(Adapter, settings), Runtime, Http, Clock, NullLogger<PhoneHomeConnectionService>.Instance);
            Directory = new PhoneHomeRunnerDirectory(Desktop, Options.Create(new PhoneHomeRunnerSettings
            {
                Enabled = true, HeartbeatDeadlineSeconds = 0, LeaseSeconds = 60,
                Runners = new() { [Remote] = Entry(), ["runner-b"] = Entry() },
            }), Provider.GetRequiredService<IServiceScopeFactory>(), Clock);
        }

        private static PhoneHomeRunnerEntry Entry() => new()
        {
            Enabled = true, AllowDelegatedTasks = true, HostWorkspaceRoot = @"C:\work", RunnerWorkspace = "/work",
            RunnerRepository = "/work/repo", CallbackOrigin = "https://example.test", MaxCapacity = 3,
            SharedSecret = Guid.NewGuid().ToString("N"),
        };

        public JsonElement Local() => Wire(Runtime.DescribeCapabilities(Build, [SessionBackends.PtyHost, SessionBackends.Herdr], []));
        public async Task<PhoneHomeRegistrationRequest> RegisterAsync(CancellationToken ct)
        {
            await Should.ThrowAsync<HttpRequestException>(() => Service.RunConnectionAsync(ct));
            return Http.Body.Deserialize<PhoneHomeRegistrationRequest>(Json)!;
        }

        public async Task<PhoneHomeLiveConnection> ConnectAsync(PhoneHomeRegistrationRequest request, PhoneHomeTestWebSocket socket)
        {
            var ticket = Directory.Register(request);
            var connection = await Directory.AcceptConnectAsync(Remote, ticket.Ticket, socket);
            Directory.MarkRecovered(connection);
            return connection;
        }

        public async Task<JsonElement> RowAsync(string id, CancellationToken ct) =>
            Wire((await SessionRunnerCatalogue.ListAsync(Directory, null, new DelegationSettings(), null, ct))
                .Single(row => row.RunnerId == id));

        public async ValueTask DisposeAsync()
        {
            Service.Dispose();
            Http.Dispose();
            await ((IHostedService)Directory).StopAsync(CancellationToken.None).WaitAsync(Join);
            await Provider.DisposeAsync();
            _root.Delete(true);
        }
    }
}
