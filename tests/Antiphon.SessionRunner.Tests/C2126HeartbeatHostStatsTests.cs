using System.Text.Json.Nodes;
using Antiphon.SessionRunner.Contracts;
using Antiphon.SessionRunner.Tests.TestHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests;

/// <summary>CARD-2126. A phone-home heartbeat carries the runner's host-stats snapshot.</summary>
[Category("Unit")]
[Timeout(60_000)] // Hang guard. The heartbeat assertions are the deadline.
public sealed class C2126HeartbeatHostStatsTests
{
    private static readonly DateTimeOffset Frozen = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task heartbeat_carries_disks_when_the_snapshot_has_at_and_current()
    {
        var source = new Scripted(Snapshot(Frozen));
        var payload = await Send(source);
        payload["hostStats"].ShouldNotBeNull();
        payload["hostStats"]!["current"]!["disks"]!.AsArray()
            .Select(disk => disk!["path"]!.GetValue<string>())
            .ShouldContain("/work");
        source.Calls.ShouldBe(1);
    }

    [Test]
    public async Task heartbeat_omits_host_stats_when_the_snapshot_has_no_at()
    {
        var missingAt = await Send(new Scripted(Snapshot(at: null)));
        missingAt["hostStats"].ShouldBeNull();
        missingAt["capacity"]!.GetValue<int>().ShouldBe(1);

        var noSource = await Send(null);
        noSource["hostStats"].ShouldBeNull();
        noSource["capacity"]!.GetValue<int>().ShouldBe(1);
    }

    private static async Task<JsonObject> Send(IHostStatsSource? source)
    {
        var settings = Settings();
        var service = new PhoneHomeConnectionService(
            Options.Create(settings),
            new PhoneHomeAdoptionGate(),
            new PhoneHomeCommandDispatcher(new IdleSurface(), settings, hostStats: source),
            new SessionRunnerRuntime(
                Options.Create(new SessionRunnerSettings
                {
                    SessionLogPath = Path.Combine(Path.GetTempPath(), "c2126-runtime-" + Guid.NewGuid().ToString("N")),
                }),
                NullLogger<SessionRunnerRuntime>.Instance),
            new IdleClients(),
            new FakeTimeProvider(Frozen),
            NullLogger<PhoneHomeConnectionService>.Instance);
        var socket = new PhoneHomeTestWebSocket();
        var writer = new PhoneHomeConnectionWriter(socket, PhoneHomeProtocol.DefaultMaxMessageUtf8Bytes);
        await service.SendHeartbeatAsync(writer, 1, CancellationToken.None);
        var frame = socket.Sent.ShouldHaveSingleItem();
        frame.Kind.ShouldBe(PhoneHomeFrameKind.Heartbeat);
        return JsonNode.Parse(frame.Payload!.Value.GetRawText())!.AsObject();
    }

    private static PhoneHomeSettings Settings()
    {
        var root = Path.Combine(Path.GetTempPath(), "c2126-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "secret"), "test-secret");
        return new PhoneHomeSettings
        {
            Enabled = true,
            RunnerId = "server2",
            ServerOrigin = "http://127.0.0.1:1",
            SecretPath = Path.Combine(root, "secret"),
            StoreIdPath = Path.Combine(root, "store-id"),
            AllowedCwd = "/work",
            Capacity = 1,
            CapacityStatePath = Path.Combine(root, "capacity"),
        };
    }

    private static RunnerHostStatsDto Snapshot(DateTimeOffset? at) =>
        new(at, 5, 15, 24,
            new RunnerHostCurrentDto(
                null, null, null, null, null, null, null, null, null,
                [new RunnerHostDiskDto("/work", 10L << 30, 100L << 30)],
                null, []),
            new Dictionary<string, RunnerHostWindowRollups>(),
            null);

    private sealed class Scripted(RunnerHostStatsDto snapshot) : IHostStatsSource
    {
        public int Calls { get; private set; }

        public RunnerHostStatsDto Snapshot()
        {
            Calls++;
            return snapshot;
        }

        public RunnerHostSeriesDto Series(string metric, string window) =>
            new(metric, window, snapshot.IntervalSeconds, []);
    }

    private sealed class IdleClients : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new IdleHandler(), disposeHandler: true);

        private sealed class IdleHandler : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request, CancellationToken cancellationToken) =>
                throw new NotSupportedException();
        }
    }

    private sealed class IdleSurface : IPhoneHomeRuntimeSurface
    {
        public RunnerCapabilitiesDto Capabilities() =>
            new("InboxConhost", "inbox", "test", false, Features: [], VerificationCustodyBackend: null);

        public string Health() => "Healthy";
        public IReadOnlyList<RunnerSessionDto> List() => [];
        public Task<RunnerSessionDto> GetAsync(Guid sessionId, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<RunnerSessionDto> StartAsync(RunnerLaunchRequest request, CancellationToken ct) =>
            throw new NotSupportedException();
        public RunnerBufferDto GetBuffer(Guid sessionId) => throw new NotSupportedException();
        public Task<RunnerSnapshotDto> GetSnapshotAsync(Guid sessionId, CancellationToken ct) =>
            throw new NotSupportedException();
        public RunnerTranscriptDto GetTranscript(Guid sessionId) => throw new NotSupportedException();
        public Task SendInputAsync(Guid sessionId, string input, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<RunnerConditionalInputResult> SendConditionalInputAsync(
            Guid sessionId, RunnerConditionalInputRequest request, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task ClearLiveBufferAsync(Guid sessionId, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task ResizeAsync(Guid sessionId, int cols, int rows, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<RunnerKillGenerationResult> KillGenerationAsync(
            Guid sessionId, DateTime expectedAcceptedStartedAt, CancellationToken ct) =>
            throw new NotSupportedException();
        public int OwnedSessionCount => 0;
    }
}
