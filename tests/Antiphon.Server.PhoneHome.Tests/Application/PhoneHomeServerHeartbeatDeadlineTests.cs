using System.Net.WebSockets;
using System.Text.Json;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.SessionRunner.Tests.TestHelpers;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>CARD-2398. The server aborts a silent phone-home socket on the test clock and keeps a live one.</summary>
[Category("Unit")]
public class PhoneHomeServerHeartbeatDeadlineTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 10, 0, 0, 0, TimeSpan.Zero);

    [Test]
    [Arguments(PhoneHomeFrameKind.Result)]
    [Arguments(PhoneHomeFrameKind.Heartbeat)]
    public async Task wrong_epoch_warns_once_across_header_drain_and_decoded_frames(PhoneHomeFrameKind first)
    {
        var clock = new FakeTimeProvider(Start);
        var logger = new RecordingLogger<PhoneHomeLiveConnection>();
        var socket = new PhoneHomeTestWebSocket();
        await using var connection = Connection(socket, clock, TimeSpan.FromSeconds(60));
        var health = connection.RequestAsync(PhoneHomeOperation.Health, null, CancellationToken.None);
        var id = socket.Sent.Single().RequestId;
        clock.Advance(TimeSpan.FromSeconds(59));
        var stale = new PhoneHomeFrame(first, 0, id, Payload: JsonSerializer.SerializeToElement("private-body"));
        socket.Enqueue(stale);
        socket.Enqueue(stale with
        {
            Kind = first == PhoneHomeFrameKind.Result ? PhoneHomeFrameKind.Heartbeat : PhoneHomeFrameKind.Result,
            Epoch = 9,
        });
        socket.Enqueue(new PhoneHomeFrame(PhoneHomeFrameKind.Result, 4, id, StatusCode: 200));
        socket.CompleteIncoming();

        await connection.ReceiveLoopAsync(CancellationToken.None, logger);

        health.IsCompletedSuccessfully.ShouldBeTrue();
        (await health).StatusCode.ShouldBe(200);
        connection.LastHeartbeatUtc.ShouldBe(Start);
        var warning = logger.Entries.ShouldHaveSingleItem();
        warning.Level.ShouldBe(LogLevel.Warning);
        warning.State["ExpectedEpoch"].ShouldBe(4L);
        warning.State["ReceivedEpoch"].ShouldBe(0L);
        warning.State["Kind"].ShouldBe(first);
        warning.Message.ShouldNotContain("private-body");
        warning.Message.ShouldNotContain(id.ToString());
    }

    [Test]
    public async Task silent_socket_aborts_inside_the_deadline()
    {
        var clock = new FakeTimeProvider(Start);
        var socket = new PhoneHomeTestWebSocket();
        await using var connection = Connection(socket, clock, TimeSpan.FromSeconds(60));
        var loop = connection.ReceiveLoopAsync(CancellationToken.None);
        try
        {
            (await Until(() => connection.HeartbeatDeadlineWaits >= 1)).ShouldBeTrue();
            clock.Advance(TimeSpan.FromSeconds(60));
            var finished = await Task.WhenAny(loop, Task.Delay(TimeSpan.FromSeconds(5)));
            finished.ShouldBe(loop);
            if (loop.IsFaulted)
                loop.Exception!.GetBaseException().ShouldBeOfType<WebSocketException>();
            connection.LastDisconnectReason.ShouldBe("heartbeat_deadline");
            connection.SocketOpen.ShouldBeFalse();
            connection.TryRecordDisconnect("transport_abort").ShouldBeFalse();
            connection.LastDisconnectReason.ShouldBe("heartbeat_deadline");
        }
        finally
        {
            await connection.DisposeAsync();
            try { await loop.WaitAsync(TimeSpan.FromSeconds(5)); } catch { /* shutdown joins the loop */ }
        }
    }

    [Test]
    public async Task heartbeats_inside_the_bound_do_not_abort()
    {
        var clock = new FakeTimeProvider(Start);
        var socket = new PhoneHomeTestWebSocket();
        await using var connection = Connection(socket, clock, TimeSpan.FromSeconds(60), epoch: 4);
        var loop = connection.ReceiveLoopAsync(CancellationToken.None);
        try
        {
            (await Until(() => connection.HeartbeatDeadlineWaits >= 1)).ShouldBeTrue();
            clock.Advance(TimeSpan.FromSeconds(50));
            var heartbeatAt = clock.GetUtcNow();
            socket.Enqueue(new PhoneHomeFrame(PhoneHomeFrameKind.Heartbeat, 4, Guid.NewGuid()));
            (await Until(() => connection.LastHeartbeatUtc == heartbeatAt)).ShouldBeTrue();
            var waits = connection.HeartbeatDeadlineWaits;
            clock.Advance(TimeSpan.FromSeconds(50));
            (await Until(() => connection.HeartbeatDeadlineWaits > waits || !connection.SocketOpen)).ShouldBeTrue();
            connection.SocketOpen.ShouldBeTrue();
            connection.LastDisconnectReason.ShouldBeNull();
            connection.LastHeartbeatUtc.ShouldBe(heartbeatAt);
            clock.Advance(TimeSpan.FromSeconds(10));
            (await Until(() => connection.LastDisconnectReason == "heartbeat_deadline")).ShouldBeTrue();
            connection.SocketOpen.ShouldBeFalse();
        }
        finally
        {
            await connection.DisposeAsync();
            try { await loop.WaitAsync(TimeSpan.FromSeconds(5)); } catch { /* shutdown joins the loop */ }
        }
    }

    [Test]
    public async Task shipped_deadline_is_60_and_lease_seconds_stay_90()
    {
        PhoneHomeProtocol.DefaultHeartbeatDeadlineSeconds.ShouldBe(60);
        PhoneHomeProtocol.DefaultLeaseSeconds.ShouldBe(90);
        var fresh = new PhoneHomeRunnerSettings();
        fresh.HeartbeatDeadlineSeconds.ShouldBe(60);
        fresh.LeaseSeconds.ShouldBe(90);
        PhoneHomeRunnerSettingsRules.Validate(Enabled(0)).ShouldBeEmpty();
        PhoneHomeRunnerSettingsRules.Validate(Enabled(30)).ShouldBeEmpty();
        PhoneHomeRunnerSettingsRules.Validate(Enabled(60)).ShouldBeEmpty();
        PhoneHomeRunnerSettingsRules.Validate(Enabled(29)).ShouldNotBeEmpty();
        PhoneHomeRunnerSettingsRules.Validate(Enabled(90)).ShouldNotBeEmpty();
    }

    [Test]
    public async Task zero_deadline_does_not_abort()
    {
        var clock = new FakeTimeProvider(Start);
        var socket = new PhoneHomeTestWebSocket();
        await using var connection = Connection(socket, clock, heartbeatDeadline: null);
        var loop = connection.ReceiveLoopAsync(CancellationToken.None);
        try
        {
            clock.Advance(TimeSpan.FromSeconds(60));
            (await CompletedWithin(loop, TimeSpan.FromSeconds(5))).ShouldBeFalse();
            connection.LastDisconnectReason.ShouldBeNull();
            connection.SocketOpen.ShouldBeTrue();
            connection.HeartbeatDeadlineWaits.ShouldBe(0);
        }
        finally
        {
            await connection.DisposeAsync();
            try { await loop.WaitAsync(TimeSpan.FromSeconds(5)); } catch { /* shutdown joins the loop */ }
        }
    }

    [Test]
    public async Task registration_advertises_the_deadline_and_acks_a_heartbeat()
    {
        var clock = new FakeTimeProvider(Start);
        var settings = Enabled(60);
        var directory = Directory(settings, clock);
        var boot = Guid.NewGuid();
        var store = Guid.NewGuid();
        directory.Register(Request(boot, store)).HeartbeatDeadlineSeconds.ShouldBe(60);
        settings.HeartbeatDeadlineSeconds = 0;
        directory.Register(Request(boot, store)).HeartbeatDeadlineSeconds.ShouldBeNull();
        settings.HeartbeatDeadlineSeconds = 60;
        var ticket = directory.Register(Request(boot, store));
        await using (var accepted = await directory.AcceptConnectAsync("server2", ticket.Ticket, new PhoneHomeTestWebSocket()))
            accepted.HeartbeatDeadline.ShouldBe(TimeSpan.FromSeconds(60));

        var entered = new int[1];
        var requestId = Guid.NewGuid();
        var socket = new PhoneHomeTestWebSocket();
        var hold = socket.HoldNextSend();
        await using var connection = new PhoneHomeLiveConnection(
            "server2", Guid.NewGuid(), Guid.NewGuid(), 4, socket, new PhoneHomeLimits(), clock,
            capacity: 1, maxCapacity: 4,
            capacityReconciled: (_, _, _, _) =>
            {
                Interlocked.Increment(ref entered[0]);
                return Task.CompletedTask;
            },
            heartbeatDeadline: TimeSpan.FromSeconds(60));
        var loop = connection.ReceiveLoopAsync(CancellationToken.None);
        try
        {
            (await Until(() => connection.HeartbeatDeadlineWaits >= 1)).ShouldBeTrue();
            socket.Enqueue(new PhoneHomeFrame(
                PhoneHomeFrameKind.Heartbeat, 4, requestId,
                Payload: JsonSerializer.SerializeToElement(new PhoneHomeCapacityHeartbeat(2), PhoneHomeFraming.Json)));
            await hold.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(TimeSpan.FromMilliseconds(500));
            Volatile.Read(ref entered[0]).ShouldBe(0);
            hold.Release.TrySetResult();
            (await Until(() => socket.Sent.Any(frame => frame.Kind == PhoneHomeFrameKind.HeartbeatAck))).ShouldBeTrue();
            var ack = socket.Sent.Single(frame => frame.Kind == PhoneHomeFrameKind.HeartbeatAck);
            ack.Epoch.ShouldBe(4);
            ack.RequestId.ShouldBe(requestId);
            ack.Payload.ShouldBeNull();
            (await Until(() => Volatile.Read(ref entered[0]) == 1)).ShouldBeTrue();
            clock.Advance(TimeSpan.FromSeconds(45));
            (await CompletedWithin(loop, TimeSpan.FromSeconds(5))).ShouldBeFalse();
            connection.SocketOpen.ShouldBeTrue();
            connection.LastDisconnectReason.ShouldBeNull();
        }
        finally
        {
            if (!hold.Release.Task.IsCompleted)
                hold.Release.TrySetResult();
            await connection.DisposeAsync();
            try { await loop.WaitAsync(TimeSpan.FromSeconds(5)); } catch { /* shutdown joins the loop */ }
        }
    }

    [Test]
    public async Task superseded_reconnect_inside_the_lease_starts_a_new_window()
    {
        var clock = new FakeTimeProvider(Start);
        var directory = Directory(Enabled(60), clock);
        var boot = Guid.NewGuid();
        var store = Guid.NewGuid();
        var first = directory.Register(Request(boot, store));
        var socket = new PhoneHomeTestWebSocket();
        var old = await directory.AcceptConnectAsync("server2", first.Ticket, socket);
        var loop = old.ReceiveLoopAsync(CancellationToken.None);
        PhoneHomeLiveConnection? fresh = null;
        try
        {
            var payload = JsonSerializer.SerializeToElement(new { text = "released" }, PhoneHomeFraming.Json);
            socket.Enqueue(new PhoneHomeFrame(
                PhoneHomeFrameKind.Event, old.Epoch, Guid.NewGuid(), EventName: "session.output", Payload: payload));
            var item = await old.Events.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            item.PayloadBytes.ShouldBeGreaterThan(0);
            item.Release();
            var released = old.AccountingSnapshot();
            released.ReleasedEvents.ShouldBeGreaterThan(0);
            released.ReleasedPayloadBytes.ShouldBeGreaterThan(0);
            old.DispatchEligible = true;

            var again = directory.Register(Request(boot, store));
            fresh = await directory.AcceptConnectAsync("server2", again.Ticket, new PhoneHomeTestWebSocket());
            fresh.Epoch.ShouldNotBe(old.Epoch);
            old.DispatchEligible.ShouldBeFalse();
            old.LastDisconnectReason.ShouldBe("superseded");
            var opened = fresh.AccountingSnapshot();
            opened.ReleasedEvents.ShouldNotBe(released.ReleasedEvents);
            opened.ReleasedPayloadBytes.ShouldNotBe(released.ReleasedPayloadBytes);
        }
        finally
        {
            if (fresh is not null)
                await fresh.DisposeAsync();
            await old.DisposeAsync();
            try { await loop.WaitAsync(TimeSpan.FromSeconds(5)); } catch { /* shutdown joins the loop */ }
        }
    }

    private static PhoneHomeLiveConnection Connection(
        PhoneHomeTestWebSocket socket, TimeProvider clock, TimeSpan? heartbeatDeadline, long epoch = 4) =>
        new("server2", Guid.NewGuid(), Guid.NewGuid(), epoch, socket, new PhoneHomeLimits(), clock,
            heartbeatDeadline: heartbeatDeadline);

    private static PhoneHomeRunnerSettings Enabled(int deadline) => new()
    {
        Enabled = true,
        AllowedRunnerId = "server2",
        AllowDelegatedTasks = true,
        HostWorkspaceRoot = @"C:\src\Antiphon",
        RunnerWorkspace = "/work",
        ChildGrokHome = "/state/grok",
        CallbackOrigin = "https://antiphon.desktop.codeperf.net",
        SharedSecret = "x",
        HeartbeatDeadlineSeconds = deadline,
    };

    private static PhoneHomeRegistrationRequest Request(Guid boot, Guid store) =>
        new(PhoneHomeProtocol.Version, "server2", boot, store, "linux", 1, null);

    private static PhoneHomeRunnerDirectory Directory(PhoneHomeRunnerSettings settings, TimeProvider clock) =>
        new(new RefusingSessionRunnerClient(), Options.Create(settings), new NoScopeFactory(), clock);

    private static async Task<bool> CompletedWithin(Task task, TimeSpan bound)
    {
        var finished = await Task.WhenAny(task, Task.Delay(bound));
        return finished == task;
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

    private sealed class NoScopeFactory : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => throw new NotSupportedException("registration takes no scope");
    }
}
