using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Antiphon.SessionRunner.Contracts;
using Antiphon.SessionRunner.Tests.TestHelpers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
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
    private static readonly DateTimeOffset Start = new(2026, 12, 10, 0, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task wrong_epoch_warns_once_per_socket_even_when_a_restart_reuses_the_epoch()
    {
        var clock = new FakeTimeProvider(Start);
        var logs = new List<string>();
        var (service, _) = Harness(clock, logs);
        using var owner = service;
        foreach (var kind in new[] { PhoneHomeFrameKind.HeartbeatAck, PhoneHomeFrameKind.Request })
        {
            using var socket = new PhoneHomeTestWebSocket();
            var id = Guid.NewGuid();
            socket.Enqueue(new PhoneHomeFrame(kind, 8, id, Payload: JsonSerializer.SerializeToElement("private-body")));
            socket.Enqueue(new PhoneHomeFrame(PhoneHomeFrameKind.EventWindow, 0, id));
            socket.Enqueue(new PhoneHomeFrame(PhoneHomeFrameKind.HeartbeatAck, 1, Guid.NewGuid()));
            socket.CompleteIncoming();
            clock.Advance(TimeSpan.FromSeconds(15));

            await service.ReceiveLoopAsync(new PhoneHomeConnectionWriter(socket, 4096), 1, CancellationToken.None);

            service.HeartbeatCreditUtc.ShouldBe(clock.GetUtcNow());
            socket.Sent.ShouldBeEmpty();
            var warning = logs.ShouldHaveSingleItem();
            warning.ShouldContain("[Warning]");
            warning.ShouldContain("expected=1");
            warning.ShouldContain("received=8");
            warning.ShouldContain($"kind={kind}");
            warning.ShouldNotContain("private-body");
            warning.ShouldNotContain(id.ToString());
            logs.Clear();
        }
    }

    [Test]
    public async Task silent_socket_ends_when_the_clock_passes_the_deadline()
    {
        var clock = new FakeTimeProvider(Start);
        var logs = new List<string>();
        var aborted = 0;
        var (service, _) = Harness(clock, logs);
        var socket = new PhoneHomeTestWebSocket { OnAbort = () => Interlocked.Increment(ref aborted) };
        using var cts = new CancellationTokenSource();
        var run = service.RunConnectedAsync(
            socket, epoch: 3, options: null, heartbeatDeadline: TimeSpan.FromSeconds(60), cts.Token);
        try
        {
            (await Until(() => service.DeadlineWaitsStarted >= 1
                && socket.Sent.Any(frame => frame.Kind == PhoneHomeFrameKind.Heartbeat))).ShouldBeTrue();
            clock.Advance(TimeSpan.FromSeconds(60));
            await run.WaitAsync(TimeSpan.FromSeconds(5));
            run.Status.ShouldBe(TaskStatus.RanToCompletion);
            EndLines(logs).ShouldContain(line => line.Contains("loop=liveness", StringComparison.Ordinal));
            aborted.ShouldBeGreaterThan(0);
        }
        finally
        {
            cts.Cancel();
            try { await run.WaitAsync(TimeSpan.FromSeconds(5)); } catch { /* shutdown */ }
        }
    }

    [Test]
    public async Task slow_ack_inside_the_bound_keeps_the_socket()
    {
        var clock = new FakeTimeProvider(Start);
        var logs = new List<string>();
        var (service, _) = Harness(clock, logs);
        await SilenceStillEnds(service, clock, epoch: 3, atSeconds: 30, new PhoneHomeFrame(
            PhoneHomeFrameKind.Event, 3, Guid.Empty, EventName: "session"));
        await SilenceStillEnds(service, clock, epoch: 5, atSeconds: 30, new PhoneHomeFrame(
            PhoneHomeFrameKind.HeartbeatAck, Epoch: 99, Guid.NewGuid()));

        var socket = new PhoneHomeTestWebSocket();
        var run = service.RunConnectedAsync(
            socket, epoch: 7, options: null, heartbeatDeadline: TimeSpan.FromSeconds(60), CancellationToken.None);
        (await Until(() => service.DeadlineWaitsStarted >= 1)).ShouldBeTrue();

        clock.Advance(TimeSpan.FromSeconds(45));
        var accepted = service.AcceptedFrames;
        socket.Enqueue(new PhoneHomeFrame(PhoneHomeFrameKind.HeartbeatAck, 7, Guid.NewGuid()));
        (await Until(() => service.AcceptedFrames > accepted || run.IsCompleted)).ShouldBeTrue();
        run.IsCompleted.ShouldBeFalse();
        service.HeartbeatCreditUtc.ShouldBe(clock.GetUtcNow());

        var waits = service.DeadlineWaitsStarted;
        clock.Advance(TimeSpan.FromSeconds(45));
        (await Until(() => service.DeadlineWaitsStarted > waits || run.IsCompleted)).ShouldBeTrue();
        run.IsCompleted.ShouldBeFalse();
        accepted = service.AcceptedFrames;
        socket.Enqueue(new PhoneHomeFrame(PhoneHomeFrameKind.HeartbeatAck, 7, Guid.NewGuid()));
        (await Until(() => service.AcceptedFrames > accepted || run.IsCompleted)).ShouldBeTrue();
        run.IsCompleted.ShouldBeFalse();
        service.HeartbeatCreditUtc.ShouldBe(clock.GetUtcNow());

        waits = service.DeadlineWaitsStarted;
        clock.Advance(TimeSpan.FromSeconds(59));
        (await Until(() => service.DeadlineWaitsStarted > waits || run.IsCompleted)).ShouldBeTrue();
        run.IsCompleted.ShouldBeFalse();
        clock.Advance(TimeSpan.FromSeconds(1));
        await run.WaitAsync(TimeSpan.FromSeconds(5));
        run.Status.ShouldBe(TaskStatus.RanToCompletion);
        EndLines(logs).ShouldContain(line => line.Contains("loop=liveness", StringComparison.Ordinal));
    }

    [Test]
    public async Task advertised_deadline_reconnects_and_the_second_socket_stays_up()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], EnvironmentName = "Testing" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        await using var app = builder.Build();
        var accepted = 0;
        var acks = 0;
        app.UseWebSockets();
        app.MapGet("/api/session-runners/{runnerId}/connect", async (HttpContext http) =>
        {
            using var socket = await http.WebSockets.AcceptWebSocketAsync();
            var index = Interlocked.Increment(ref accepted);
            try
            {
                while (socket.State == WebSocketState.Open && !http.RequestAborted.IsCancellationRequested)
                {
                    var frame = await PhoneHomeFraming.ReadFrameAsync(socket, 64 * 1024, http.RequestAborted);
                    if (frame is null)
                        break;
                    if (index > 1 && frame.Kind == PhoneHomeFrameKind.Heartbeat)
                    {
                        await PhoneHomeFraming.WriteFrameAsync(socket,
                            new PhoneHomeFrame(PhoneHomeFrameKind.HeartbeatAck, frame.Epoch, frame.RequestId),
                            64 * 1024, http.RequestAborted);
                        Interlocked.Increment(ref acks);
                    }
                }
            }
            catch (OperationCanceledException) { /* the runner aborted or the host stopped */ }
            catch (WebSocketException) { /* the runner aborted the first socket */ }
        });
        await app.StartAsync();
        var clock = new RecordingClock(Start);
        var logs = new List<string>();
        var gate = new PhoneHomeAdoptionGate();
        gate.SignalReady();
        var tickets = new DeadlineTicketHandler();
        var settings = RunnableSettings(app.Urls.Single());
        using var service = new PhoneHomeConnectionService(
            Options.Create(settings),
            gate,
            new PhoneHomeCommandDispatcher(new IdleSurface(), settings),
            Runtime(),
            new SingleHandlerFactory(tickets),
            clock,
            new ListLogger<PhoneHomeConnectionService>(logs))
        {
            ReconnectRandom = new BoundaryRandom(upper: false),
        };
        try
        {
            await service.StartAsync(CancellationToken.None);
            (await Until(() => service.RegistrationAttempts == 1 && service.DeadlineWaitsStarted >= 1)).ShouldBeTrue();
            clock.Advance(TimeSpan.FromSeconds(60));
            var jitter = await clock.WaitForDelayAsync(due => due > TimeSpan.Zero && due < TimeSpan.FromSeconds(2));
            clock.Advance(jitter);
            (await Until(() => Volatile.Read(ref accepted) >= 2 && Volatile.Read(ref acks) >= 1)).ShouldBeTrue();
            tickets.Epochs.Count.ShouldBeGreaterThanOrEqualTo(2);
            tickets.Epochs[0].ShouldNotBe(tickets.Epochs[1]);
            service.RegistrationAttempts.ShouldBe(2);
            var ends = EndLines(logs);
            ends.Count.ShouldBe(1);
            ends[0].ShouldContain("loop=liveness");
            clock.Advance(TimeSpan.FromSeconds(30));
            service.RegistrationAttempts.ShouldBe(2);
            EndLines(logs).Count.ShouldBe(1);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
            await app.StopAsync();
        }
    }

    [Test]
    public async Task omitted_deadline_does_not_abort_a_silent_socket()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], EnvironmentName = "Testing" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        await using var app = builder.Build();
        var heartbeats = 0;
        app.UseWebSockets();
        app.MapGet("/api/session-runners/{runnerId}/connect", async (HttpContext http) =>
        {
            using var socket = await http.WebSockets.AcceptWebSocketAsync();
            try
            {
                while (socket.State == WebSocketState.Open && !http.RequestAborted.IsCancellationRequested)
                {
                    var frame = await PhoneHomeFraming.ReadFrameAsync(socket, 64 * 1024, http.RequestAborted);
                    if (frame is null)
                        break;
                    if (frame.Kind == PhoneHomeFrameKind.Heartbeat)
                        Interlocked.Increment(ref heartbeats);
                }
            }
            catch (OperationCanceledException) { /* shutdown */ }
            catch (WebSocketException) { /* shutdown */ }
        });
        await app.StartAsync();
        var clock = new FakeTimeProvider(Start);
        var settings = RunnableSettings(app.Urls.Single());
        var service = new PhoneHomeConnectionService(
            Options.Create(settings),
            new PhoneHomeAdoptionGate(),
            new PhoneHomeCommandDispatcher(new IdleSurface(), settings),
            Runtime(),
            new SingleHandlerFactory(new OmittedDeadlineHandler()),
            clock,
            NullLogger<PhoneHomeConnectionService>.Instance);
        using var cts = new CancellationTokenSource();
        var run = service.RunConnectionAsync(cts.Token);
        try
        {
            (await Until(() => Volatile.Read(ref heartbeats) >= 1)).ShouldBeTrue();
            clock.Advance(TimeSpan.FromSeconds(60));
            (await CompletedWithin(run, TimeSpan.FromSeconds(5))).ShouldBeFalse();
        }
        finally
        {
            cts.Cancel();
            try { await run.WaitAsync(TimeSpan.FromSeconds(5)); } catch { /* shutdown */ }
            await app.StopAsync();
        }

        await UnarmedStaysUp(null);
        await UnarmedStaysUp(TimeSpan.Zero);
    }

    [Test]
    public async Task abort_releases_unread_events_and_does_not_resend_them()
    {
        var clock = new FakeTimeProvider(Start);
        var logs = new List<string>();
        var (service, runtime) = Harness(clock, logs);
        var first = new PhoneHomeTestWebSocket();
        var hold = first.HoldNextSend();
        using var firstCts = new CancellationTokenSource();
        var run = service.RunConnectedAsync(
            first, epoch: 4, options: null, heartbeatDeadline: TimeSpan.FromSeconds(60), firstCts.Token);
        await hold.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        (await Until(() => service.DeadlineWaitsStarted >= 1)).ShouldBeTrue();
        runtime.EventHubForTest.Publish("session", new { generation = "before", n = 1 });
        runtime.EventHubForTest.Publish("session", new { generation = "before", n = 2 });
        clock.Advance(TimeSpan.FromSeconds(60));
        await run.WaitAsync(TimeSpan.FromSeconds(5));
        run.Status.ShouldBe(TaskStatus.RanToCompletion);

        var second = new PhoneHomeTestWebSocket
        {
            AfterSend = (socket, frame, _) =>
            {
                if (frame.Kind == PhoneHomeFrameKind.Heartbeat)
                    socket.Enqueue(new PhoneHomeFrame(PhoneHomeFrameKind.HeartbeatAck, frame.Epoch, frame.RequestId));
                return Task.CompletedTask;
            },
        };
        using var secondCts = new CancellationTokenSource();
        var secondRun = service.RunConnectedAsync(
            second, epoch: 8, options: null, heartbeatDeadline: TimeSpan.FromSeconds(60), secondCts.Token);
        try
        {
            (await Until(() => second.Sent.Any(frame => frame.Kind == PhoneHomeFrameKind.Heartbeat))).ShouldBeTrue();
            runtime.EventHubForTest.Publish("session", new { generation = "after" });
            (await Until(() => second.Sent.Any(frame => frame.Kind == PhoneHomeFrameKind.Event && PayloadContains(frame, "after")))).ShouldBeTrue();
            second.Sent.ShouldNotContain(frame => frame.Kind == PhoneHomeFrameKind.Event && PayloadContains(frame, "before"));
        }
        finally
        {
            secondCts.Cancel();
            try { await secondRun.WaitAsync(TimeSpan.FromSeconds(5)); } catch { /* shutdown */ }
        }
    }

    private static async Task SilenceStillEnds(
        PhoneHomeConnectionService service, FakeTimeProvider clock, long epoch, int atSeconds, PhoneHomeFrame frame)
    {
        var socket = new PhoneHomeTestWebSocket();
        var run = service.RunConnectedAsync(
            socket, epoch, options: null, heartbeatDeadline: TimeSpan.FromSeconds(60), CancellationToken.None);
        (await Until(() => service.DeadlineWaitsStarted >= 1)).ShouldBeTrue();
        clock.Advance(TimeSpan.FromSeconds(atSeconds));
        var accepted = service.AcceptedFrames;
        socket.Enqueue(frame);
        (await Until(() => service.AcceptedFrames > accepted || run.IsCompleted)).ShouldBeTrue();
        run.IsCompleted.ShouldBeFalse();
        clock.Advance(TimeSpan.FromSeconds(60 - atSeconds));
        await run.WaitAsync(TimeSpan.FromSeconds(5));
        run.Status.ShouldBe(TaskStatus.RanToCompletion);
    }

    private static async Task UnarmedStaysUp(TimeSpan? deadline)
    {
        var clock = new FakeTimeProvider(Start);
        var (service, _) = Harness(clock, []);
        var socket = new PhoneHomeTestWebSocket();
        using var cts = new CancellationTokenSource();
        var run = service.RunConnectedAsync(socket, epoch: 3, options: null, heartbeatDeadline: deadline, cts.Token);
        try
        {
            (await Until(() => socket.Sent.Any(frame => frame.Kind == PhoneHomeFrameKind.Heartbeat))).ShouldBeTrue();
            clock.Advance(TimeSpan.FromSeconds(60));
            (await CompletedWithin(run, TimeSpan.FromSeconds(5))).ShouldBeFalse();
            service.DeadlineWaitsStarted.ShouldBe(0);
        }
        finally
        {
            cts.Cancel();
            try { await run.WaitAsync(TimeSpan.FromSeconds(5)); } catch { /* shutdown */ }
        }
    }

    private static bool PayloadContains(PhoneHomeFrame frame, string text) =>
        frame.Payload?.GetRawText().Contains(text, StringComparison.Ordinal) == true;

    private static async Task<bool> CompletedWithin(Task task, TimeSpan bound)
    {
        var finished = await Task.WhenAny(task, Task.Delay(bound));
        return finished == task;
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
        var runtime = Runtime();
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

    private static SessionRunnerRuntime Runtime() =>
        new(Options.Create(new SessionRunnerSettings
        {
            SessionLogPath = Path.Combine(Path.GetTempPath(), "c2398-runtime-" + Guid.NewGuid().ToString("N")),
        }), NullLogger<SessionRunnerRuntime>.Instance);

    private static PhoneHomeSettings RunnableSettings(string origin)
    {
        var root = Path.Combine(Path.GetTempPath(), "c2398-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var secret = Path.Combine(root, "secret");
        File.WriteAllText(secret, "test-secret");
        return new PhoneHomeSettings
        {
            Enabled = true,
            RunnerId = "grok-linux",
            ServerOrigin = origin,
            SecretPath = secret,
            StoreIdPath = Path.Combine(root, "store-id"),
            AllowedCwd = "/work",
            Capacity = 1,
            CapacityStatePath = Path.Combine(root, "capacity"),
        };
    }

    private sealed class ThrowingHttp : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new InvalidOperationException("This witness does not register.");
    }

    private sealed class SingleHandlerFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class OmittedDeadlineHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var json = JsonSerializer.Serialize(
                new PhoneHomeRegistrationResponse(
                    "ticket", DateTimeOffset.UtcNow.AddMinutes(5), Guid.NewGuid(), Guid.NewGuid(), 1),
                PhoneHomeFraming.Json);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class DeadlineTicketHandler : HttpMessageHandler
    {
        private long _epoch = 10;
        public List<long> Epochs { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var epoch = Interlocked.Increment(ref _epoch);
            lock (Epochs)
                Epochs.Add(epoch);
            var json = JsonSerializer.Serialize(
                new PhoneHomeRegistrationResponse(
                    "ticket", DateTimeOffset.UtcNow.AddMinutes(5), Guid.NewGuid(), Guid.NewGuid(), epoch,
                    HeartbeatDeadlineSeconds: 60),
                PhoneHomeFraming.Json);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            });
        }
    }

    /// <summary>Records every delay the product asks the test clock for, and still fires it.</summary>
    private sealed class RecordingClock : FakeTimeProvider
    {
        private readonly Channel<TimeSpan> _delays = Channel.CreateUnbounded<TimeSpan>();

        public RecordingClock(DateTimeOffset start) : base(start) { }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            _delays.Writer.TryWrite(dueTime);
            return timer;
        }

        public async Task<TimeSpan> WaitForDelayAsync(Func<TimeSpan, bool> match)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (true)
            {
                var due = await _delays.Reader.ReadAsync(deadline.Token);
                if (match(due))
                    return due;
            }
        }
    }

    private sealed class BoundaryRandom(bool upper) : Random
    {
        public override long NextInt64(long minValue, long maxValue) => upper ? maxValue - 1 : minValue;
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
