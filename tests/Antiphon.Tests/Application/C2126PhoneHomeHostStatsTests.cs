using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.SessionRunner.Tests.TestHelpers;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>CARD-2126. A phone-home heartbeat is the sample WorkspaceDiskPressure reads.</summary>
[Category("Unit")]
[Timeout(10_000)]
public sealed class C2126PhoneHomeHostStatsTests
{
    private static readonly DateTimeOffset Frozen = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task heartbeat_sample_is_stored_and_the_hold_reads_it()
    {
        var world = World();
        var pressure = world.Pressure;
        var sample = DiskSample(Frozen);
        await using var connection = await world.ConnectAsync();
        var socket = world.Socket;
        var loop = connection.ReceiveLoopAsync(CancellationToken.None);
        socket.Enqueue(Heartbeat(connection.Epoch, sample));
        socket.CompleteIncoming();
        await loop;

        pressure.Read("server2").ShouldNotBeNull();
        pressure.Read("server2")!.Hold.ShouldBeTrue();
        socket.Sent.ShouldNotContain(frame => frame.Operation == PhoneHomeOperation.HostStats);
    }

    private static PhoneHomeFrame Heartbeat(long epoch, RunnerHostStatsDto sample)
    {
        var node = new JsonObject
        {
            ["capacity"] = 1,
            ["hostStats"] = JsonSerializer.SerializeToNode(sample, PhoneHomeFraming.Json),
        };
        return new PhoneHomeFrame(
            PhoneHomeFrameKind.Heartbeat, epoch, Guid.NewGuid(),
            Payload: JsonSerializer.SerializeToElement(node, PhoneHomeFraming.Json));
    }

    private static RunnerHostStatsDto DiskSample(DateTimeOffset? at)
    {
        var sample = HostStatsCacheTests.Sample(at ?? Frozen);
        var disks = new RunnerHostDiskDto[]
        {
            new("/", 10L << 30, 100L << 30),
            new("/tmp", 10L << 30, 100L << 30),
            new("/work", 10L << 30, 100L << 30),
        };
        return sample with
        {
            At = at,
            Current = sample.Current! with { Disks = disks },
        };
    }

    private static World World()
    {
        var clock = new FakeTimeProvider(Frozen);
        var cache = new HostStatsCache(new HostStatsSettings(), clock);
        var pressure = new WorkspaceDiskPressure(cache, Options.Create(new WorkspaceDiskAlarmSettings
        {
            Enabled = true,
            HoldFreeGiB = 20,
            IncludeRootAndTemp = true,
            SampleFreshMinutes = 15,
            Runners = new Dictionary<string, string>(StringComparer.Ordinal) { ["server2"] = "/work" },
        }), clock);
        var settings = new PhoneHomeRunnerSettings
        {
            Enabled = true,
            AllowedRunnerId = "server2",
            AllowDelegatedTasks = true,
            HostWorkspaceRoot = @"C:\src\Antiphon",
            CallbackOrigin = "https://antiphon.desktop.codeperf.net",
            SharedSecret = "x",
            HeartbeatDeadlineSeconds = 0,
        };
        var directory = new PhoneHomeRunnerDirectory(
            new RefusingSessionRunnerClient(),
            Options.Create(settings),
            new NoScopeFactory(),
            clock,
            hostStats: cache);
        return new World(directory, cache, pressure, clock);
    }

    private sealed class World(
        PhoneHomeRunnerDirectory directory, HostStatsCache cache, WorkspaceDiskPressure pressure, FakeTimeProvider clock)
    {
        public PhoneHomeRunnerDirectory Directory { get; } = directory;
        public HostStatsCache Cache { get; } = cache;
        public WorkspaceDiskPressure Pressure { get; } = pressure;
        public FakeTimeProvider Clock { get; } = clock;
        public PhoneHomeTestWebSocket Socket { get; } = new();

        public async Task<PhoneHomeLiveConnection> ConnectAsync()
        {
            var boot = Guid.NewGuid();
            var store = Guid.NewGuid();
            var ticket = Directory.Register(new PhoneHomeRegistrationRequest(
                PhoneHomeProtocol.Version, "server2", boot, store, "linux", 1, null));
            return await Directory.AcceptConnectAsync("server2", ticket.Ticket, Socket);
        }
    }

    private sealed class NoScopeFactory : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => throw new NotSupportedException("registration takes no scope");
    }
}
