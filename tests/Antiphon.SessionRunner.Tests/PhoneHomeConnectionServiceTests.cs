using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Antiphon.SessionRunner.Contracts;
using Antiphon.SessionRunner.Tests.TestHelpers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests;

[Category("Unit")]
public class PhoneHomeConnectionServiceTests
{
    [Test]
    public async Task Registration_sends_the_persisted_capacity_over_the_compose_default()
    {
        var path = Path.Combine(Path.GetTempPath(), "c654-capacity-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(path, "3");
        try
        {
            var registrationRequests = new List<int>();
            var capacities = new List<int>();
            var settings = Options.Create(new PhoneHomeSettings
            {
                Enabled = true, RunnerId = "grok-linux", ServerOrigin = "http://127.0.0.1:1",
                SecretPath = WriteTemp("secret"),
                StoreIdPath = Path.Combine(Path.GetTempPath(), "c654-store-" + Guid.NewGuid().ToString("N")),
                AllowedCwd = "/work", Capacity = 1, CapacityStatePath = path,
            });
            var runtime = new SessionRunnerRuntime(
                Options.Create(new SessionRunnerSettings
                {
                    SessionLogPath = Path.Combine(Path.GetTempPath(), "c654-runtime-" + Guid.NewGuid().ToString("N")),
                }), NullLogger<SessionRunnerRuntime>.Instance);
            var gate = new PhoneHomeAdoptionGate();
            var service = new PhoneHomeConnectionService(settings, gate,
                new PhoneHomeCommandDispatcher(new RecordingRuntime(), settings.Value), runtime,
                new SingleHandlerFactory(new RecordingHandler(registrationRequests, capacities)),
                TimeProvider.System, NullLogger<PhoneHomeConnectionService>.Instance);
            using var cts = new CancellationTokenSource();
            gate.SignalReady();
            var running = service.StartAsync(cts.Token);
            var deadline = DateTime.UtcNow.AddSeconds(3);
            while (DateTime.UtcNow < deadline && capacities.Count == 0)
                await Task.Delay(25);
            cts.Cancel();
            try { await running; } catch (OperationCanceledException) { }
            capacities.ShouldContain(3);
        }
        finally { File.Delete(path); }
    }

    [Test]
    public async Task Adoption_precedes_registration()
    {
        var gate = new PhoneHomeAdoptionGate();
        var registrationRequests = new List<int>();
        var handler = new RecordingHandler(registrationRequests);
        var settings = Options.Create(new PhoneHomeSettings
        {
            Enabled = true,
            RunnerId = "grok-linux",
            ServerOrigin = "http://127.0.0.1:1",
            SecretPath = WriteTemp("secret"),
            StoreIdPath = Path.Combine(Path.GetTempPath(), "c490-store-" + Guid.NewGuid().ToString("N")),
            AllowedCwd = "/work",
            Capacity = 1,
            CapacityStatePath = TestCapacityPath(),
        });
        var dispatcher = new PhoneHomeCommandDispatcher(new RecordingRuntime(), settings.Value);
        var runtime = new SessionRunnerRuntime(
            Options.Create(new SessionRunnerSettings
            {
                SessionLogPath = Path.Combine(Path.GetTempPath(), "c490-runtime-" + Guid.NewGuid().ToString("N")),
            }),
            NullLogger<SessionRunnerRuntime>.Instance);
        var service = new PhoneHomeConnectionService(
            settings,
            gate,
            dispatcher,
            runtime,
            new SingleHandlerFactory(handler),
            TimeProvider.System,
            NullLogger<PhoneHomeConnectionService>.Instance);
        using var cts = new CancellationTokenSource();
        var running = service.StartAsync(cts.Token);
        await Task.Delay(200);
        registrationRequests.Count.ShouldBe(0);
        gate.SignalReady();
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (DateTime.UtcNow < deadline && registrationRequests.Count == 0)
            await Task.Delay(50);
        registrationRequests.Count.ShouldBe(1);
        cts.Cancel();
        try { await running; } catch (OperationCanceledException) { /* expected */ }
    }

    [Test]
    public async Task Hub_overflow_disconnects_for_recovery()
    {
        var overflowNotified = false;
        var hub = new SessionRunnerEventHub();
        using var cts = new CancellationTokenSource();
        var reader = hub.SubscribeBounded(2, 100, () => overflowNotified = true, cts.Token);
        hub.Publish("a", new { n = 1 });
        hub.Publish("a", new { n = 2 });
        hub.Publish("a", new { n = 3 });
        overflowNotified.ShouldBeTrue();
        overflowNotified = false;
        using var cts2 = new CancellationTokenSource();
        hub.SubscribeBounded(8, 8, () => overflowNotified = true, cts2.Token);
        hub.Publish("b", new { payload = new string('x', 32) });
        overflowNotified.ShouldBeTrue();
        await Task.CompletedTask;
        _ = reader;
    }

    [Test]
    public async Task Draining_event_loop_accepts_more_than_max_pending_without_overflow()
    {
        const int max = 8;
        const int rounds = 40;
        var overflow = false;
        var hub = new SessionRunnerEventHub();
        using var cts = new CancellationTokenSource();
        var reader = hub.SubscribeBounded(max, 1_000_000, () => overflow = true, cts.Token);
        var lease = (ISessionRunnerEventLease)reader;
        var socket = new PhoneHomeTestWebSocket();
        var writer = new PhoneHomeConnectionWriter(socket, PhoneHomeProtocol.DefaultMaxMessageUtf8Bytes);
        var loop = Service(new RecordingRuntime()).EventLoopAsync(writer, 1, reader, cts.Token);

        for (var round = 0; round < rounds; round++)
        {
            var drained = await Until(() => lease.PendingEvents == 0 && !overflow);
            drained.ShouldBeTrue($"pending depth stuck at {lease.PendingEvents} after {socket.Sent.Count} sent events");
            for (var i = 0; i < max; i++)
                hub.Publish("session", new { n = round * max + i });
            var target = (round + 1) * max;
            var sent = await Until(() => socket.Sent.Count >= target || overflow);
            sent.ShouldBeTrue($"sent {socket.Sent.Count} of {target}");
            overflow.ShouldBeFalse();
        }

        var idle = await Until(() => lease.PendingEvents == 0 && lease.PendingBytes == 0);
        idle.ShouldBeTrue($"pending events {lease.PendingEvents} bytes {lease.PendingBytes}");
        socket.Sent.Count.ShouldBe(max * rounds);
        cts.Cancel();
        await EndsQuiet(loop);
    }

    [Test]
    public async Task Stalled_event_send_still_overflows()
    {
        var overflow = false;
        var hub = new SessionRunnerEventHub();
        using var cts = new CancellationTokenSource();
        var reader = hub.SubscribeBounded(2, 1_000_000, () => overflow = true, cts.Token);
        var lease = (ISessionRunnerEventLease)reader;
        var socket = new PhoneHomeTestWebSocket();
        var writer = new PhoneHomeConnectionWriter(socket, PhoneHomeProtocol.DefaultMaxMessageUtf8Bytes);
        var hold = socket.HoldNextSend();
        var loop = Service(new RecordingRuntime()).EventLoopAsync(writer, 1, reader, cts.Token);

        hub.Publish("session", new { n = 1 });
        await hold.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        socket.Sent.Count.ShouldBe(0);
        lease.PendingEvents.ShouldBe(1);

        hub.Publish("session", new { n = 2 });
        lease.PendingEvents.ShouldBe(2);
        hub.Publish("session", new { n = 3 });
        overflow.ShouldBeTrue();
        lease.PendingEvents.ShouldBe(2);

        hold.Release.TrySetResult();
        cts.Cancel();
        await EndsQuiet(loop);
    }

    [Test]
    public async Task Cancel_after_partial_read_releases_unread_reservations()
    {
        const int total = 4;
        var hub = new SessionRunnerEventHub();
        using var cts = new CancellationTokenSource();
        var reader = hub.SubscribeBounded(total, 1_000_000, () => { }, cts.Token);
        var lease = (ISessionRunnerEventLease)reader;
        var socket = new PhoneHomeTestWebSocket();
        var writer = new PhoneHomeConnectionWriter(socket, PhoneHomeProtocol.DefaultMaxMessageUtf8Bytes);
        var firstHold = socket.HoldNextSend();
        var secondHold = socket.HoldNextSend();
        var loop = Service(new RecordingRuntime()).EventLoopAsync(writer, 1, reader, cts.Token);

        for (var i = 0; i < total; i++)
            hub.Publish("session", new { n = i });

        await firstHold.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        lease.PendingEvents.ShouldBe(total);
        firstHold.Release.TrySetResult();
        (await Until(() => socket.Sent.Count >= 1 && lease.PendingEvents == total - 1)).ShouldBeTrue(
            $"sent {socket.Sent.Count} pending {lease.PendingEvents}");
        await secondHold.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        lease.PendingEvents.ShouldBe(total - 1);
        lease.PendingBytes.ShouldBeGreaterThan(0);

        cts.Cancel();
        await EndsQuiet(loop);
        lease.PendingEvents.ShouldBe(0);
        lease.PendingBytes.ShouldBe(0);
    }

    [Test]
    public async Task Held_command_does_not_block_receive_progress()
    {
        var held = new TaskCompletionSource<RunnerSessionDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        var runtime = new RecordingRuntime { StartHold = held };
        var dispatcher = new PhoneHomeCommandDispatcher(runtime, new PhoneHomeSettings
        {
            Enabled = true,
            AllowedCwd = "/work",
            Capacity = 1,
            CapacityStatePath = TestCapacityPath(),
        });
        var launch = dispatcher.DispatchAsync(
            new PhoneHomeFrame(
                PhoneHomeFrameKind.Request, 1, Guid.NewGuid(), PhoneHomeOperation.Launch,
                System.Text.Json.JsonSerializer.SerializeToElement(
                    new RunnerLaunchRequest(Guid.NewGuid(), "grok", [], new Dictionary<string, string>(), "/work", 80, 24),
                    PhoneHomeFraming.Json)),
            CancellationToken.None);
        var receiveProgressBeforeLaunchRelease = false;
        var health = await dispatcher.DispatchAsync(
            new PhoneHomeFrame(PhoneHomeFrameKind.Request, 1, Guid.NewGuid(), PhoneHomeOperation.Health),
            CancellationToken.None);
        health.Kind.ShouldBe(PhoneHomeFrameKind.Result);
        receiveProgressBeforeLaunchRelease = !launch.IsCompleted;
        receiveProgressBeforeLaunchRelease.ShouldBeTrue();
        held.SetResult(new RunnerSessionDto(Guid.NewGuid(), 1, DateTime.UtcNow, "Running", null, "", 0));
        var launched = await launch.WaitAsync(TimeSpan.FromSeconds(3));
        launched.Kind.ShouldBe(PhoneHomeFrameKind.Result);
    }

    // --- CARD-0631 D-2/D-3: the receive pump answers every request it accepted. ---

    [Test]
    public async Task Receive_loop_writes_error_frame_when_dispatch_throws()
    {
        const long epoch = 11;
        var runtime = new RecordingRuntime
        {
            // An OCE nobody asked for: it escapes the dispatcher's catch by design, so only the
            // receive pump's own backstop can answer it.
            GetFault = () => new OperationCanceledException("unrelated cancellation"),
        };
        var service = Service(runtime);
        var socket = new PhoneHomeTestWebSocket();
        var writer = new PhoneHomeConnectionWriter(socket, PhoneHomeProtocol.DefaultMaxMessageUtf8Bytes);
        using var cts = new CancellationTokenSource();
        var pump = service.ReceiveLoopAsync(writer, epoch, cts.Token);

        var get = Request(PhoneHomeOperation.Get, epoch, new { sessionId = Guid.NewGuid() });
        socket.Enqueue(get);
        (await Eventually(() => socket.Sent.Count >= 1)).ShouldBeTrue("the escaped dispatch must still produce a reply frame");
        (await Eventually(() => service.InFlight == 0)).ShouldBeTrue();
        socket.Sent.Count.ShouldBe(1);
        var error = socket.Sent[0];
        error.Kind.ShouldBe(PhoneHomeFrameKind.Error);
        error.ErrorCode.ShouldBe(PhoneHomeProblemTypes.RunnerInternalError);
        error.StatusCode.ShouldBe(500);
        error.Epoch.ShouldBe(epoch);
        error.RequestId.ShouldBe(get.RequestId);
        error.Operation.ShouldBe(PhoneHomeOperation.Get);
        error.ErrorDetail!.ShouldStartWith(nameof(OperationCanceledException));

        // The connection is still serving: the next request is answered normally.
        var health = Request(PhoneHomeOperation.Health, epoch);
        socket.Enqueue(health);
        (await Eventually(() => socket.Sent.Count >= 2)).ShouldBeTrue();
        socket.Sent[1].Kind.ShouldBe(PhoneHomeFrameKind.Result);
        socket.Sent[1].RequestId.ShouldBe(health.RequestId);
        (await Eventually(() => service.InFlight == 0)).ShouldBeTrue();

        socket.CompleteIncoming();
        await pump.WaitAsync(TimeSpan.FromSeconds(5));

        // Shutdown: the connection is cancelled while the handler waits. That is not a fault to
        // report - no synthetic Error - and the in-flight count still returns to zero.
        var held = new RecordingRuntime { GetHold = new TaskCompletionSource<RunnerSessionDto>(TaskCreationOptions.RunContinuationsAsynchronously) };
        var shutdownService = Service(held);
        var shutdownSocket = new PhoneHomeTestWebSocket();
        var shutdownWriter = new PhoneHomeConnectionWriter(shutdownSocket, PhoneHomeProtocol.DefaultMaxMessageUtf8Bytes);
        using var shutdownCts = new CancellationTokenSource();
        var shutdownPump = shutdownService.ReceiveLoopAsync(shutdownWriter, epoch, shutdownCts.Token);
        shutdownSocket.Enqueue(Request(PhoneHomeOperation.Get, epoch, new { sessionId = Guid.NewGuid() }));
        await held.GetEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        shutdownService.InFlight.ShouldBe(1);
        shutdownCts.Cancel();
        (await EndsCancelled(shutdownPump)).ShouldBeTrue("the pump ends by cancellation");
        (await Eventually(() => shutdownService.InFlight == 0)).ShouldBeTrue("the in-flight decrement must run after cancellation");
        held.GetFinished.ShouldBeTrue();
        shutdownSocket.State.ShouldBe(WebSocketState.Open);
        shutdownSocket.Sent.ShouldBeEmpty();
    }

    // --- CARD-0631 D-4: one connection, one writer. ---

    [Test]
    public async Task Concurrent_reply_and_heartbeat_never_drop_a_reply()
    {
        const long epoch = 5;
        var faulting = new RecordingRuntime { GetFault = () => new OperationCanceledException("unrelated cancellation") };
        var producers = new (string Name, Func<PhoneHomeConnectionService, PhoneHomeConnectionWriter, Guid, Task> Send, PhoneHomeFrameKind Kind, PhoneHomeConnectionService Service)[]
        {
            ("reply", (svc, w, id) => svc.DispatchAndReplyAsync(w, Request(PhoneHomeOperation.Health, epoch) with { RequestId = id }, epoch, CancellationToken.None),
                PhoneHomeFrameKind.Result, Service(new RecordingRuntime())),
            ("event", (svc, w, _) => w.SendEventsAsync(epoch, [RunnerServerSentEvent.Create("session", new { n = 1 })], CancellationToken.None),
                PhoneHomeFrameKind.Event, Service(new RecordingRuntime())),
            ("request-limit", (svc, w, id) => svc.SendRequestLimitAsync(w, epoch, Request(PhoneHomeOperation.Input, epoch) with { RequestId = id }, CancellationToken.None),
                PhoneHomeFrameKind.Error, Service(new RecordingRuntime())),
            ("fallback-error", (svc, w, id) => svc.DispatchAndReplyAsync(w, Request(PhoneHomeOperation.Get, epoch, new { sessionId = Guid.NewGuid() }) with { RequestId = id }, epoch, CancellationToken.None),
                PhoneHomeFrameKind.Error, Service(faulting)),
        };

        foreach (var (name, send, kind, service) in producers)
        {
            var socket = new PhoneHomeTestWebSocket();
            var writer = new PhoneHomeConnectionWriter(socket, PhoneHomeProtocol.DefaultMaxMessageUtf8Bytes);
            var hold = socket.HoldNextSend();
            var heartbeat = service.SendHeartbeatAsync(writer, epoch, CancellationToken.None);
            await hold.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var id = Guid.NewGuid();
            var producer = send(service, writer, id);
            // The producer's frame is ready synchronously; it must now be queued behind the
            // held heartbeat, not writing the socket beside it.
            producer.IsCompleted.ShouldBeFalse(name + " must wait for the held heartbeat");
            socket.Overlaps.ShouldBe(0, name);

            hold.Release.SetResult();
            await heartbeat.WaitAsync(TimeSpan.FromSeconds(5));
            await producer.WaitAsync(TimeSpan.FromSeconds(5));

            socket.Overlaps.ShouldBe(0, name);
            socket.PeakConcurrentSends.ShouldBe(1, name);
            socket.State.ShouldBe(WebSocketState.Open, name);
            var sent = socket.Sent;
            sent.Count.ShouldBe(2, name + " must send exactly the heartbeat and its own frame");
            sent[0].Kind.ShouldBe(PhoneHomeFrameKind.Heartbeat, name);
            sent[0].Payload!.Value.Deserialize<PhoneHomeCapacityHeartbeat>(PhoneHomeFraming.Json)!
                .Capacity.ShouldBe(1, name);
            sent[1].Kind.ShouldBe(kind, name);
            if (kind != PhoneHomeFrameKind.Event)
                sent[1].RequestId.ShouldBe(id, name + " reply must carry its own request id");
            sent[1].Epoch.ShouldBe(epoch, name);
        }

        // A failed send releases the gate: the next standalone send completes.
        var failing = new PhoneHomeTestWebSocket();
        var failingWriter = new PhoneHomeConnectionWriter(failing, PhoneHomeProtocol.DefaultMaxMessageUtf8Bytes);
        failing.FailNextSend(new WebSocketException(WebSocketError.ConnectionClosedPrematurely));
        await Should.ThrowAsync<WebSocketException>(() => failingWriter.SendAsync(Heartbeat(epoch), CancellationToken.None));
        var afterFailure = failingWriter.SendAsync(Heartbeat(epoch), CancellationToken.None);
        (await Task.WhenAny(afterFailure, Task.Delay(TimeSpan.FromSeconds(5)))).ShouldBe(afterFailure, "the gate must be released after a failed send");
        await afterFailure;
        failing.Sent.Count.ShouldBe(1);

        // A queued send is cancelled by its own token; the gate still serves the next sender.
        var queued = new PhoneHomeTestWebSocket();
        var queuedWriter = new PhoneHomeConnectionWriter(queued, PhoneHomeProtocol.DefaultMaxMessageUtf8Bytes);
        var queuedHold = queued.HoldNextSend();
        var first = queuedWriter.SendAsync(Heartbeat(epoch), CancellationToken.None);
        await queuedHold.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var queuedCts = new CancellationTokenSource();
        var cancelled = queuedWriter.SendAsync(Heartbeat(epoch), queuedCts.Token);
        queuedCts.Cancel();
        (await EndsCancelled(cancelled)).ShouldBeTrue("a queued send observes its own cancellation");
        queuedHold.Release.SetResult();
        await first.WaitAsync(TimeSpan.FromSeconds(5));
        var third = queuedWriter.SendAsync(Heartbeat(epoch), CancellationToken.None);
        (await Task.WhenAny(third, Task.Delay(TimeSpan.FromSeconds(5)))).ShouldBe(third);
        queued.Sent.Count.ShouldBe(2);
        queued.Overlaps.ShouldBe(0);

        // A reply queued on a connection that then ends never reaches the replacement socket.
        var old = new PhoneHomeTestWebSocket();
        var oldWriter = new PhoneHomeConnectionWriter(old, PhoneHomeProtocol.DefaultMaxMessageUtf8Bytes);
        var oldHold = old.HoldNextSend();
        var service2 = Service(new RecordingRuntime());
        var oldHeartbeat = service2.SendHeartbeatAsync(oldWriter, epoch, CancellationToken.None);
        await oldHold.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var oldConnection = new CancellationTokenSource();
        var staleReply = service2.DispatchAndReplyAsync(oldWriter, Request(PhoneHomeOperation.Health, epoch), epoch, oldConnection.Token);
        oldConnection.Cancel();
        await staleReply.WaitAsync(TimeSpan.FromSeconds(5));
        var replacement = new PhoneHomeTestWebSocket();
        _ = new PhoneHomeConnectionWriter(replacement, PhoneHomeProtocol.DefaultMaxMessageUtf8Bytes);
        oldHold.Release.SetResult();
        await oldHeartbeat.WaitAsync(TimeSpan.FromSeconds(5));
        old.Sent.Select(f => f.Kind).ShouldBe([PhoneHomeFrameKind.Heartbeat]);
        replacement.Sent.ShouldBeEmpty();
    }

    // --- CARD-0679 D-4: the runner names the loop that ended its connection. ---

    [Test]
    public async Task Connection_end_logs_the_loop_that_ended_and_its_fault()
    {
        const long epoch = 9;
        var logs = new List<string>();
        var (service, _) = Connected(logs);
        var socket = new PhoneHomeTestWebSocket();
        // The heartbeat is the connection's first send; nothing else is published or requested.
        socket.FailNextSend(new WebSocketException(WebSocketError.ConnectionClosedPrematurely));

        await service.RunConnectedAsync(socket, epoch, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        var ends = EndLines(logs);
        ends.Count.ShouldBe(1, string.Join(Environment.NewLine, logs));
        var end = ends[0];
        end.ShouldStartWith("[Information]");
        end.ShouldContain("epoch=9");
        end.ShouldContain("loop=heartbeat");
        end.ShouldContain(nameof(WebSocketException));
        end.ShouldContain("overflow=false");
        end.ShouldContain("pending=");
        end.ShouldContain("pendingBytes=");
        end.ShouldContain("inFlight=0");
        end.ShouldContain("lifetimeMs=");
    }

    [Test]
    public async Task Event_hub_overflow_end_names_the_events_loop_and_overflow_true()
    {
        const long epoch = 12;
        var logs = new List<string>();
        var (service, runtime) = Connected(logs, new PhoneHomeLimits(MaxPendingEvents: 2));
        var socket = new PhoneHomeTestWebSocket();
        var heartbeatHold = socket.HoldNextSend();

        var run = service.RunConnectedAsync(socket, epoch, CancellationToken.None);
        await heartbeatHold.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        for (var i = 0; i < 3; i++)
            runtime.EventHubForTest.Publish("session", new { n = i });

        var overflow = await Should.ThrowAsync<PhoneHomeTransportException>(() => run.WaitAsync(TimeSpan.FromSeconds(5)));
        overflow.Code.ShouldBe(PhoneHomeProblemTypes.EventOverflow);
        var ends = EndLines(logs);
        ends.Count.ShouldBe(1, string.Join(Environment.NewLine, logs));
        ends[0].ShouldStartWith("[Information]");
        ends[0].ShouldContain("epoch=12");
        ends[0].ShouldContain("loop=events");
        ends[0].ShouldContain("overflow=true");
    }

    // --- CARD-0716 D-4: registration and connect bounds, backoff cap, classified reconnects. ---

    [Test]
    public async Task Registration_that_never_answers_ends_within_the_registration_timeout()
    {
        var settings = RunnableSettings();
        Bind(settings, ("RegistrationTimeoutSeconds", "1"));
        var service = Service(new RecordingRuntime(), settings, new HangingHandler());

        await Should.ThrowAsync<TaskCanceledException>(() =>
            service.RunConnectionAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [Test]
    public async Task Reconnect_backoff_caps_at_five_seconds()
    {
        var clock = new ReconnectClock();
        var gate = new PhoneHomeAdoptionGate();
        gate.SignalReady();
        using var service = Service(new RecordingRuntime(), RunnableSettings(),
            new StatusHandler(HttpStatusCode.BadGateway), clock, gate, upperJitter: true);
        await service.StartAsync(CancellationToken.None);
        try
        {
            var expectedSeconds = new[] { 1, 2, 4, 5, 5 };
            for (var index = 0; index < expectedSeconds.Length; index++)
            {
                var delay = await clock.NextDelayAsync();
                delay.ShouldBe(TimeSpan.FromSeconds(expectedSeconds[index]));
                service.RegistrationAttempts.ShouldBe(index + 1);
                if (index + 1 < expectedSeconds.Length)
                    clock.Advance(delay);
            }
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Test]
    public async Task Registration_failure_line_names_the_status_attempt_and_backoff()
    {
        var clock = new ReconnectClock();
        var logs = new CapturingLogger<PhoneHomeConnectionService>();
        var gate = new PhoneHomeAdoptionGate();
        gate.SignalReady();
        using var service = Service(new RecordingRuntime(), RunnableSettings(),
            new StatusHandler(HttpStatusCode.BadGateway), clock, gate, logs);
        await service.StartAsync(CancellationToken.None);
        try
        {
            var delay = await clock.NextDelayAsync();
            logs.Warnings.Count.ShouldBe(1);
            logs.Warnings[0].Exception.ShouldBeNull();
            const string prefix = "Phone-home registration failed: reason=http_502 attempt=1 backoffMs=";
            logs.Warnings[0].Message.ShouldStartWith(prefix);
            var loggedMs = int.Parse(logs.Warnings[0].Message[prefix.Length..]);
            loggedMs.ShouldBeInRange(500, 1000);
            delay.ShouldBe(TimeSpan.FromMilliseconds(loggedMs));
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Test]
    [Arguments("1", false, 1_500)]
    [Arguments("1", true, 2_000)]
    [Arguments("malformed", false, 500)]
    [Arguments("malformed", true, 1_000)]
    public async Task Registration_retry_waits_for_retry_after_plus_jitter(string hint, bool upperJitter, int expectedMs)
    {
        var clock = new ReconnectClock();
        var gate = new PhoneHomeAdoptionGate();
        gate.SignalReady();
        using var service = Service(new RecordingRuntime(), RunnableSettings(),
            new StatusHandler(HttpStatusCode.ServiceUnavailable, hint), clock, gate, upperJitter: upperJitter);
        await service.StartAsync(CancellationToken.None);
        try
        {
            (await clock.NextDelayAsync()).ShouldBe(TimeSpan.FromMilliseconds(expectedMs));
            clock.Advance(TimeSpan.FromMilliseconds(expectedMs - 1));
            service.RegistrationAttempts.ShouldBe(1);
            clock.Advance(TimeSpan.FromMilliseconds(1));
            await clock.NextDelayAsync();
            service.RegistrationAttempts.ShouldBe(2);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    [Test]
    [Arguments("3600", false, 29_500)]
    [Arguments("3600", true, 30_000)]
    [Arguments("http-date", false, 29_500)]
    [Arguments("http-date", true, 30_000)]
    public async Task Oversized_retry_after_arms_a_timer_of_at_most_thirty_seconds(string hint, bool upperJitter, int expectedMs)
    {
        var clock = new ReconnectClock();
        var gate = new PhoneHomeAdoptionGate();
        gate.SignalReady();
        var header = hint == "http-date" ? clock.GetUtcNow().AddHours(1).ToString("R") : hint;
        using var service = Service(new RecordingRuntime(), RunnableSettings(),
            new StatusHandler(HttpStatusCode.ServiceUnavailable, header), clock, gate, upperJitter: upperJitter);
        await service.StartAsync(CancellationToken.None);
        try
        {
            (await clock.NextDelayAsync()).ShouldBe(TimeSpan.FromMilliseconds(expectedMs));
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Test]
    [Arguments(null)]
    [Arguments("1")]
    public async Task Configured_reconnect_backoff_cannot_exceed_the_total_ceiling(string? hint)
    {
        var settings = RunnableSettings();
        settings.ReconnectBackoffMs = settings.ReconnectBackoffMaxMs = 60_000;
        var clock = new ReconnectClock();
        var gate = new PhoneHomeAdoptionGate();
        gate.SignalReady();
        using var service = Service(new RecordingRuntime(), settings,
            new StatusHandler(HttpStatusCode.ServiceUnavailable, hint), clock, gate, upperJitter: true);
        await service.StartAsync(CancellationToken.None);
        try { (await clock.NextDelayAsync()).ShouldBe(TimeSpan.FromSeconds(30)); }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Test]
    public async Task First_retry_after_a_normal_websocket_close_waits_for_equal_jitter()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], EnvironmentName = "Testing" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        await using var app = builder.Build();
        app.UseWebSockets();
        app.MapGet("/api/session-runners/{runnerId}/connect", async (HttpContext http) =>
        {
            http.WebSockets.WebSocketRequestedProtocols.ShouldContain("antiphon.transcripts.v1");
            http.Request.Headers["Sec-WebSocket-Extensions"].ToString().ShouldContain("permessage-deflate");
            // An older server accepts without negotiating either extension.
            using var socket = await http.WebSockets.AcceptWebSocketAsync();
            var heartbeat = await PhoneHomeFraming.ReadFrameAsync(socket, 64 * 1024, http.RequestAborted);
            heartbeat!.Kind.ShouldBe(PhoneHomeFrameKind.Heartbeat);
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "complete", http.RequestAborted);
        });
        await app.StartAsync();
        try
        {
            var settings = RunnableSettings();
            settings.ServerOrigin = app.Urls.Single();
            var clock = new ReconnectClock();
            var gate = new PhoneHomeAdoptionGate();
            gate.SignalReady();
            using var registrationHandler = new TicketHandler();
            var logs = new CapturingLogger<PhoneHomeConnectionService>();
            using var service = Service(new RecordingRuntime(), settings, registrationHandler, clock, gate, logs,
                upperJitter: false);
            await service.StartAsync(CancellationToken.None);
            try
            {
                var delay = await clock.NextDelayAsync();
                if (delay == TimeSpan.FromSeconds(settings.HeartbeatSeconds))
                    delay = await clock.NextDelayAsync();
                delay.ShouldBe(TimeSpan.FromMilliseconds(500));
                logs.Warnings.ShouldBeEmpty();
                clock.Advance(TimeSpan.FromMilliseconds(499));
                service.RegistrationAttempts.ShouldBe(1);
                clock.Advance(TimeSpan.FromMilliseconds(1));
                await WaitUntilAsync(() => service.RegistrationAttempts == 2);
                service.RegistrationAttempts.ShouldBe(2);
            }
            finally { await service.StopAsync(CancellationToken.None); }
        }
        finally { await app.StopAsync(); }
    }

    [Test]
    public async Task Websocket_connect_that_hangs_ends_within_the_connect_timeout()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var settings = RunnableSettings();
            settings.ServerOrigin = $"http://127.0.0.1:{port}";
            Bind(settings, ("ConnectTimeoutSeconds", "1"));
            var service = Service(new RecordingRuntime(), settings, new TicketHandler());
            using var cts = new CancellationTokenSource();

            var run = service.RunConnectionAsync(cts.Token);
            // CARD-1669: the hanging peer is held until the assertion. An unrooted accepted socket is
            // finalised by any GC in the window and resets the connection (WebSocketException, not a
            // timeout); the forced collection makes that hazard part of every run. The delay lets the
            // upgrade request arrive unread and starts a fresh MoveNext frame, so only the field roots it.
            using var accepted = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(3));
            await Task.Delay(TimeSpan.FromMilliseconds(300));
            GC.Collect();
            GC.WaitForPendingFinalizers();

            await Should.ThrowAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(3)));
            cts.IsCancellationRequested.ShouldBeFalse();
        }
        finally
        {
            listener.Stop();
        }
    }

    [Test]
    public async Task Server_close_frame_ends_the_connection_cleanly_and_names_its_status()
    {
        const long epoch = 4;
        var logs = new List<string>();
        var (service, _) = Connected(logs);
        var socket = new PhoneHomeTestWebSocket();
        socket.EnqueueClose(WebSocketCloseStatus.EndpointUnavailable, "server_stopping");

        await service.RunConnectedAsync(socket, epoch, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3));

        var ends = EndLines(logs);
        ends.Count.ShouldBe(1, string.Join(Environment.NewLine, logs));
        ends[0].ShouldContain("loop=receive");
        ends[0].ShouldContain("fault=none");
        ends[0].ShouldContain("close=EndpointUnavailable:server_stopping");
    }

    [Test]
    public async Task Handshake_fault_line_names_the_websocket_and_socket_errors()
    {
        const long epoch = 5;
        var logs = new List<string>();
        var (service, _) = Connected(logs);
        var socket = new PhoneHomeTestWebSocket();
        socket.FailNextReceive(new WebSocketException(
            WebSocketError.ConnectionClosedPrematurely,
            new IOException("reset", new SocketException((int)SocketError.ConnectionReset))));

        await service.RunConnectedAsync(socket, epoch, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3));

        var ends = EndLines(logs);
        ends.Count.ShouldBe(1, string.Join(Environment.NewLine, logs));
        ends[0].ShouldContain("wsError=ConnectionClosedPrematurely");
        ends[0].ShouldContain("socketError=ConnectionReset");
    }

    private static List<string> EndLines(List<string> logs)
    {
        lock (logs)
            return logs.Where(line => line.Contains("Phone-home connection ended", StringComparison.Ordinal)).ToList();
    }

    private static (PhoneHomeConnectionService Service, SessionRunnerRuntime Runtime) Connected(
        List<string> logs, PhoneHomeLimits? limits = null)
    {
        var settings = Options.Create(new PhoneHomeSettings
        {
            Enabled = true,
            RunnerId = "grok-linux",
            ServerOrigin = "http://127.0.0.1:1",
            AllowedCwd = "/work",
            Capacity = 1,
            CapacityStatePath = TestCapacityPath(),
            Limits = limits ?? new PhoneHomeLimits(),
        });
        var runtime = new SessionRunnerRuntime(
            Options.Create(new SessionRunnerSettings
            {
                SessionLogPath = Path.Combine(Path.GetTempPath(), "c679-runtime-" + Guid.NewGuid().ToString("N")),
            }),
            NullLogger<SessionRunnerRuntime>.Instance);
        var service = new PhoneHomeConnectionService(
            settings,
            new PhoneHomeAdoptionGate(),
            new PhoneHomeCommandDispatcher(new RecordingRuntime(), settings.Value),
            runtime,
            new SingleHandlerFactory(new RecordingHandler([])),
            TimeProvider.System,
            new ListLogger<PhoneHomeConnectionService>(logs));
        return (service, runtime);
    }

    private static PhoneHomeFrame Request(PhoneHomeOperation operation, long epoch, object? payload = null) =>
        new(PhoneHomeFrameKind.Request, epoch, Guid.NewGuid(), operation,
            payload is null ? null : JsonSerializer.SerializeToElement(payload, PhoneHomeFraming.Json));

    private static PhoneHomeFrame Heartbeat(long epoch) => new(PhoneHomeFrameKind.Heartbeat, epoch, Guid.NewGuid());

    private static async Task<bool> EndsCancelled(Task task)
    {
        try
        {
            await task.WaitAsync(TimeSpan.FromSeconds(5));
            return false;
        }
        catch (OperationCanceledException)
        {
            return true;
        }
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

    private static async Task EndsQuiet(Task task)
    {
        try
        {
            await task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static async Task<bool> Eventually(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
                return true;
            await Task.Delay(20);
        }

        return condition();
    }

    private static PhoneHomeConnectionService Service(IPhoneHomeRuntimeSurface surface)
        => Service(surface, RunnableSettings(), new RecordingHandler([]));

    /// <summary>
    /// Binds keys the production type may not have yet. An unknown key is ignored, which is
    /// today's behaviour and the red for the timeout tests.
    /// </summary>
    private static void Bind(PhoneHomeSettings settings, params (string Key, string Value)[] values)
    {
        var data = values.ToDictionary(pair => pair.Key, pair => (string?)pair.Value);
        new ConfigurationBuilder().AddInMemoryCollection(data).Build().Bind(settings);
    }

    private static PhoneHomeSettings RunnableSettings()
    {
        var root = Path.Combine(Path.GetTempPath(), "c716-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var secret = Path.Combine(root, "secret");
        File.WriteAllText(secret, "test-secret");
        return new PhoneHomeSettings
        {
            Enabled = true,
            RunnerId = "grok-linux",
            ServerOrigin = "http://127.0.0.1:1",
            SecretPath = secret,
            StoreIdPath = Path.Combine(root, "store-id"),
            AllowedCwd = "/work",
            Capacity = 1,
            CapacityStatePath = TestCapacityPath(),
        };
    }

    private static PhoneHomeConnectionService Service(
        IPhoneHomeRuntimeSurface surface,
        PhoneHomeSettings settings,
        HttpMessageHandler handler,
        TimeProvider? clock = null,
        IPhoneHomeAdoptionGate? adoption = null,
        ILogger<PhoneHomeConnectionService>? logger = null,
        bool? upperJitter = null)
    {
        var runtime = new SessionRunnerRuntime(
            Options.Create(new SessionRunnerSettings
            {
                SessionLogPath = Path.Combine(Path.GetTempPath(), "c716-runtime-" + Guid.NewGuid().ToString("N")),
            }),
            NullLogger<SessionRunnerRuntime>.Instance);
        return new PhoneHomeConnectionService(
            Options.Create(settings),
            adoption ?? new PhoneHomeAdoptionGate(),
            new PhoneHomeCommandDispatcher(surface, settings),
            runtime,
            new SingleHandlerFactory(handler),
            clock ?? TimeProvider.System,
            logger ?? NullLogger<PhoneHomeConnectionService>.Instance)
        {
            ReconnectRandom = upperJitter is { } upper ? new BoundaryRandom(upper) : Random.Shared,
        };
    }

    private static string TestCapacityPath() =>
        Path.Combine(Path.GetTempPath(), "antiphon-runner-tests", Guid.NewGuid().ToString("N"), "capacity");

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (!condition() && DateTime.UtcNow < deadline)
            await Task.Delay(10);
    }

    private static string WriteTemp(string name)
    {
        var path = Path.Combine(Path.GetTempPath(), "c490-" + Guid.NewGuid().ToString("N") + name);
        File.WriteAllText(path, "test-secret");
        return path;
    }

    private sealed class HangingHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private sealed class ReconnectClock : TimeProvider
    {
        private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 27, 0, 0, 0, TimeSpan.Zero));
        private readonly Channel<TimeSpan> _delays = Channel.CreateUnbounded<TimeSpan>();

        public override DateTimeOffset GetUtcNow() => _time.GetUtcNow();
        public override long GetTimestamp() => _time.GetTimestamp();
        public override long TimestampFrequency => _time.TimestampFrequency;
        public void Advance(TimeSpan duration) => _time.Advance(duration);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = _time.CreateTimer(callback, state, dueTime, period);
            _delays.Writer.TryWrite(dueTime);
            return timer;
        }

        public async Task<TimeSpan> NextDelayAsync()
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            return await _delays.Reader.ReadAsync(deadline.Token);
        }
    }

    private sealed class BoundaryRandom(bool upper) : Random
    {
        public override long NextInt64(long minValue, long maxValue) => upper ? maxValue - 1 : minValue;
    }

    private sealed class StatusHandler(HttpStatusCode status, string? retryAfter = null)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(status);
            if (retryAfter is not null)
                response.Headers.TryAddWithoutValidation("Retry-After", retryAfter);
            return Task.FromResult(response);
        }
    }

    private sealed class TicketHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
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

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(string Message, Exception? Exception)> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel != LogLevel.Warning)
                return;
            lock (Warnings)
                Warnings.Add((formatter(state, exception), exception));
        }
    }

    private sealed class RecordingHandler(List<int> registrations, List<int>? capacities = null) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri?.AbsolutePath.Contains("register", StringComparison.OrdinalIgnoreCase) == true)
            {
                registrations.Add(1);
                if (capacities is not null)
                {
                    var body = await request.Content!.ReadFromJsonAsync<PhoneHomeRegistrationRequest>(PhoneHomeFraming.Json, cancellationToken);
                    capacities.Add(body!.Capacity);
                }
            }
            return new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError)
            {
                Content = new StringContent("fail"),
            };
        }
    }

    private sealed class SingleHandlerFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class RecordingRuntime : IPhoneHomeRuntimeSurface
    {
        public TaskCompletionSource<RunnerSessionDto>? StartHold { get; set; }

        /// <summary>CARD-0631: what Get throws, and a hold Get waits on (observing its token).</summary>
        public Func<Exception>? GetFault { get; set; }
        public TaskCompletionSource<RunnerSessionDto>? GetHold { get; set; }
        public TaskCompletionSource GetEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile bool GetFinished;
        public int OwnedSessionCount => 0;
        public RunnerCapabilitiesDto Capabilities() =>
            new("InboxConhost", "inbox", "test", false, Features: [], VerificationCustodyBackend: null);
        public string Health() => "Healthy";
        public IReadOnlyList<RunnerSessionDto> List() => [];
        public async Task<RunnerSessionDto> GetAsync(Guid sessionId, CancellationToken ct)
        {
            GetEntered.TrySetResult();
            try
            {
                if (GetFault is { } fault)
                    throw fault();
                if (GetHold is { } hold)
                    return await hold.Task.WaitAsync(ct);
                throw new KeyNotFoundException();
            }
            finally
            {
                GetFinished = true;
            }
        }
        public async Task<RunnerSessionDto> StartAsync(RunnerLaunchRequest request, CancellationToken ct)
        {
            if (StartHold is { } hold)
                return await hold.Task.WaitAsync(ct);
            return new RunnerSessionDto(request.SessionId, 1, DateTime.UtcNow, "Running", null, "", 0);
        }
        public RunnerBufferDto GetBuffer(Guid sessionId) => new(sessionId, "", 0);
        public Task<RunnerSnapshotDto> GetSnapshotAsync(Guid sessionId, CancellationToken ct) => Task.FromResult(new RunnerSnapshotDto(sessionId, "", "", 0, DateTime.UtcNow));
        public RunnerTranscriptDto GetTranscript(Guid sessionId) => new(sessionId, [], 0);
        public Task SendInputAsync(Guid sessionId, string input, CancellationToken ct) => Task.CompletedTask;
        public Task<RunnerConditionalInputResult> SendConditionalInputAsync(Guid sessionId, RunnerConditionalInputRequest request, CancellationToken ct) =>
            Task.FromResult(new RunnerConditionalInputResult(sessionId, ConditionalInputOutcomes.Unsupported, null, null));
        public Task ClearLiveBufferAsync(Guid sessionId, CancellationToken ct) => Task.CompletedTask;
        public Task ResizeAsync(Guid sessionId, int cols, int rows, CancellationToken ct) => Task.CompletedTask;
        public Task<RunnerKillGenerationResult> KillGenerationAsync(Guid sessionId, DateTime expectedAcceptedStartedAt, CancellationToken ct) =>
            Task.FromResult(new RunnerKillGenerationResult(sessionId, false, KillGenerationOutcomes.Missing, null));
    }
}
