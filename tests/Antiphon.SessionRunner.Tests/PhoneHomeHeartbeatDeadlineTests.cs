using System.Net.WebSockets;
using Antiphon.SessionRunner.Contracts;
using Antiphon.SessionRunner.Tests.TestHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests;

/// <summary>CARD-2398. An armed phone-home socket ends on the test clock when no ack arrives.</summary>
[Category("Unit")]
public class PhoneHomeHeartbeatDeadlineTests
{
    [Test]
    public async Task silent_socket_ends_when_the_clock_passes_the_deadline()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 10, 0, 0, 0, TimeSpan.Zero));
        var logs = new List<string>();
        var aborted = 0;
        var (service, _) = Harness(clock, logs);
        var socket = new PhoneHomeTestWebSocket { OnAbort = () => Interlocked.Increment(ref aborted) };
        using var cts = new CancellationTokenSource();
        var run = service.RunConnectedAsync(
            socket, epoch: 3, options: null, heartbeatDeadline: TimeSpan.FromSeconds(60), cts.Token);
        try
        {
            (await Until(() => socket.Sent.Any(frame => frame.Kind == PhoneHomeFrameKind.Heartbeat))).ShouldBeTrue();
            clock.Advance(TimeSpan.FromSeconds(60));
            await run.WaitAsync(TimeSpan.FromSeconds(5));
            run.Status.ShouldBe(TaskStatus.RanToCompletion);
            EndLines(logs).ShouldContain(line => line.Contains("loop=liveness", StringComparison.Ordinal));
            aborted.ShouldBeGreaterThan(0);
        }
        finally
        {
            cts.Cancel();
            try { await run.WaitAsync(TimeSpan.FromSeconds(5)); } catch { /* the red witness is still blocked in ReadFrameAsync */ }
        }
    }

    private static List<string> EndLines(List<string> logs)
    {
        lock (logs)
            return logs.Where(line => line.Contains("Phone-home connection ended", StringComparison.Ordinal)).ToList();
    }

    private static async Task<bool> Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
                return true;
            await Task.Delay(5);
        }

        return condition();
    }

    private static (PhoneHomeConnectionService Service, SessionRunnerRuntime Runtime) Harness(
        TimeProvider clock, List<string> logs)
    {
        var settings = new PhoneHomeSettings
        {
            Enabled = true,
            RunnerId = "grok-linux",
            ServerOrigin = "http://127.0.0.1:1",
            AllowedCwd = "/work",
            Capacity = 1,
            CapacityStatePath = Path.Combine(Path.GetTempPath(), "c2398-" + Guid.NewGuid().ToString("N"), "capacity"),
        };
        var runtime = new SessionRunnerRuntime(
            Options.Create(new SessionRunnerSettings
            {
                SessionLogPath = Path.Combine(Path.GetTempPath(), "c2398-runtime-" + Guid.NewGuid().ToString("N")),
            }),
            NullLogger<SessionRunnerRuntime>.Instance);
        var service = new PhoneHomeConnectionService(
            Options.Create(settings),
            new PhoneHomeAdoptionGate(),
            new PhoneHomeCommandDispatcher(new IdleSurface(), settings),
            runtime,
            new ThrowingHttp(),
            clock,
            new ListLogger<PhoneHomeConnectionService>(logs));
        return (service, runtime);
    }

    private sealed class ThrowingHttp : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new InvalidOperationException("This witness does not register.");
    }

    private sealed class IdleSurface : IPhoneHomeRuntimeSurface
    {
        public RunnerCapabilitiesDto Capabilities() =>
            new("InboxConhost", "inbox", "test", false, Features: [], VerificationCustodyBackend: null);
        public string Health() => "Healthy";
        public IReadOnlyList<RunnerSessionDto> List() => [];
        public Task<RunnerSessionDto> GetAsync(Guid sessionId, CancellationToken ct) => throw new KeyNotFoundException();
        public Task<RunnerSessionDto> StartAsync(RunnerLaunchRequest request, CancellationToken ct) =>
            Task.FromResult(new RunnerSessionDto(request.SessionId, 1, DateTime.UtcNow, "Running", null, "", 0));
        public RunnerBufferDto GetBuffer(Guid sessionId) => new(sessionId, "", 0);
        public Task<RunnerSnapshotDto> GetSnapshotAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult(new RunnerSnapshotDto(sessionId, "", "", 0, DateTime.UtcNow));
        public RunnerTranscriptDto GetTranscript(Guid sessionId) => new(sessionId, [], 0);
        public Task SendInputAsync(Guid sessionId, string input, CancellationToken ct) => Task.CompletedTask;
        public Task<RunnerConditionalInputResult> SendConditionalInputAsync(
            Guid sessionId, RunnerConditionalInputRequest request, CancellationToken ct) =>
            Task.FromResult(new RunnerConditionalInputResult(sessionId, ConditionalInputOutcomes.Unsupported, null, null));
        public Task ClearLiveBufferAsync(Guid sessionId, CancellationToken ct) => Task.CompletedTask;
        public Task ResizeAsync(Guid sessionId, int cols, int rows, CancellationToken ct) => Task.CompletedTask;
        public Task<RunnerKillGenerationResult> KillGenerationAsync(
            Guid sessionId, DateTime expectedAcceptedStartedAt, CancellationToken ct) =>
            Task.FromResult(new RunnerKillGenerationResult(sessionId, false, KillGenerationOutcomes.Missing, null));
        public int OwnedSessionCount => 0;
    }
}
