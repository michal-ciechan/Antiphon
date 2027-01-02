using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>CARD-2933 review: the SessionWorkingChanged hint queue: full, failed, stopped, never in an ingest's way.</summary>
[Category("Unit")]
public class SessionWorkingPublisherTests
{
    [Test]
    public async Task A_full_queue_refuses_one_more_hint_and_sends_the_queued_ones_in_order()
    {
        var bus = new RecordingBus();
        var publisher = new SessionWorkingPublisher(bus);
        var queued = Enumerable.Range(0, SessionWorkingPublisher.Capacity).Select(_ => Guid.NewGuid()).ToArray();
        foreach (var id in queued) publisher.TryNotify(id).ShouldBeTrue();
        var refused = Guid.NewGuid();

        publisher.TryNotify(refused).ShouldBeFalse();

        await publisher.StartAsync(default);
        try
        {
            await bus.WaitForAsync(SessionWorkingPublisher.Capacity);
            bus.Sent.ShouldBe(queued);
            publisher.TryNotify(refused).ShouldBeTrue("room again once the queue drains");
            await bus.WaitForAsync(SessionWorkingPublisher.Capacity + 1);
        }
        finally { await publisher.StopAsync(default); }
    }

    [Test]
    public async Task A_failed_send_drops_that_hint_and_the_next_one_still_goes_out()
    {
        var bus = new RecordingBus { FailFirst = true };
        var publisher = new SessionWorkingPublisher(bus);
        var (first, second) = (Guid.NewGuid(), Guid.NewGuid());
        await publisher.StartAsync(default);
        try
        {
            publisher.TryNotify(first).ShouldBeTrue();
            publisher.TryNotify(second).ShouldBeTrue();
            await bus.WaitForAsync(1);
            bus.Sent.ShouldBe([second]);
            bus.Attempts.ShouldBe(2);
        }
        finally { await publisher.StopAsync(default); }
    }

    [Test]
    public async Task Stopping_while_a_send_is_held_and_hints_wait_returns_at_once_and_sends_nothing_more()
    {
        var bus = new HeldBus();
        var publisher = new SessionWorkingPublisher(bus);
        await publisher.StartAsync(default);
        foreach (var _ in Enumerable.Range(0, 3)) publisher.TryNotify(Guid.NewGuid()).ShouldBeTrue();
        await bus.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await publisher.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(5));

        bus.Release();
        await Task.Delay(100);
        bus.Calls.ShouldBe(1, "the waiting hints are not sent after stop");
        bus.Completed.ShouldBe(0, "the held send was cancelled, not completed");
    }

    internal sealed class RecordingBus : IEventBus
    {
        private readonly List<Guid> _sent = [];
        private int _attempts;
        public bool FailFirst { get; init; }
        public int Attempts => Volatile.Read(ref _attempts);
        public IReadOnlyList<Guid> Sent { get { lock (_sent) return _sent.ToArray(); } }

        public Task PublishToGroupAsync(string group, string eventName, object payload, CancellationToken ct = default) =>
            throw new InvalidOperationException("The hint goes to everyone.");

        public Task PublishToAllAsync(string eventName, object payload, CancellationToken ct = default)
        {
            eventName.ShouldBe(SessionWorkingPublisher.EventName);
            if (Interlocked.Increment(ref _attempts) == 1 && FailFirst) throw new InvalidOperationException("hub down");
            lock (_sent) _sent.Add(SessionIdOf(payload));
            return Task.CompletedTask;
        }

        public async Task WaitForAsync(int count)
        {
            for (var i = 0; i < 250 && Sent.Count < count; i++) await Task.Delay(20);
            Sent.Count.ShouldBe(count);
        }
    }

    /// <summary>Holds every send until released (or cancelled), counting entries.</summary>
    internal sealed class HeldBus : IEventBus
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls, _completed;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls => Volatile.Read(ref _calls);
        public int Completed => Volatile.Read(ref _completed);
        public List<Guid> Sent { get; } = [];

        public void Release() => _gate.TrySetResult();

        public Task PublishToGroupAsync(string group, string eventName, object payload, CancellationToken ct = default) =>
            Task.CompletedTask;

        public async Task PublishToAllAsync(string eventName, object payload, CancellationToken ct = default)
        {
            if (eventName != SessionWorkingPublisher.EventName) return;
            Interlocked.Increment(ref _calls);
            Entered.TrySetResult();
            await _gate.Task.WaitAsync(ct);
            lock (Sent) Sent.Add(SessionIdOf(payload));
            Interlocked.Increment(ref _completed);
        }
    }

    internal static Guid SessionIdOf(object payload) =>
        (Guid)payload.GetType().GetProperty("sessionId")!.GetValue(payload)!;
}

/// <summary>CARD-2933 review: a held hub never holds a commit or the next ingest.</summary>
[Category("Integration")]
public class SessionWorkingPublisherIngestTests
{
    [Test]
    public async Task A_held_send_neither_holds_the_commit_nor_the_next_ingest()
    {
        var bus = new SessionWorkingPublisherTests.HeldBus();
        await using var f = await SessionStateTestFixture.CreateAsync(configure: services => services.AddSingleton<IEventBus>(bus));
        var publisher = f.Services.GetRequiredService<SessionWorkingPublisher>();
        await publisher.StartAsync(default);
        try
        {
            await f.Runtime.PersistTranscriptAsync(f.SessionId, [f.Event(1, uuid: "prompt-1")]).WaitAsync(TimeSpan.FromSeconds(30));
            await bus.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            (await f.Store.ReadAsync(f.SessionId, default)).Working.ShouldBeTrue();
            await using (var db = f.Db())
                (await db.TranscriptEntries.CountAsync(e => e.AgentSessionId == f.SessionId)).ShouldBe(1, "committed while the send is held");

            await f.Runtime.PersistTranscriptAsync(f.SessionId, [f.Event(2, "TurnEnd")]).WaitAsync(TimeSpan.FromSeconds(30));
            (await f.Store.ReadAsync(f.SessionId, default)).Working.ShouldBeFalse();
            bus.Completed.ShouldBe(0);

            bus.Release();
            for (var i = 0; i < 250 && bus.Completed < 2; i++) await Task.Delay(20);
            lock (bus.Sent) bus.Sent.ShouldBe([f.SessionId, f.SessionId]);
        }
        finally { await publisher.StopAsync(default); }
    }
}

/// <summary>CARD-2933 review: once end to end, a queued hint reaches a browser connected to the real hub.</summary>
[Category("Integration")]
[ClassDataSource<AntiphonWebAppFactory>(Shared = SharedType.PerTestSession)]
public class SessionWorkingPublisherHubTests(AntiphonWebAppFactory factory)
{
    [Test]
    public async Task A_queued_hint_reaches_a_hub_subscriber_as_SessionWorkingChanged()
    {
        // The first use of the shared host starts it; on a busy machine that took the whole of a 30 s deadline before the
        // handshake was read (CARD-2940). Readiness is awaited by events below, the handshake and a completed hub call; the
        // token is only a guard against hanging forever.
        var server = factory.Server;
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = deadline.Token;
        using var socket = await server.CreateWebSocketClient().ConnectAsync(new Uri("ws://localhost/hubs/antiphon"), ct);
        var frames = new Queue<JsonElement>();
        var buffer = new byte[8192];
        async Task<JsonElement> ReceiveAsync()
        {
            while (frames.Count == 0)
            {
                using var data = new MemoryStream();
                WebSocketReceiveResult received;
                do
                {
                    received = await socket.ReceiveAsync(buffer, ct);
                    data.Write(buffer, 0, received.Count);
                } while (!received.EndOfMessage);
                foreach (var record in Encoding.UTF8.GetString(data.ToArray()).Split('\u001e', StringSplitOptions.RemoveEmptyEntries))
                    frames.Enqueue(JsonSerializer.Deserialize<JsonElement>(record));
            }
            return frames.Dequeue();
        }
        await socket.SendAsync(Encoding.UTF8.GetBytes("{\"protocol\":\"json\",\"version\":1}\u001e"), WebSocketMessageType.Text, true, ct);
        (await ReceiveAsync()).GetRawText().ShouldBe("{}");
        // A completed hub call proves the connection is registered before the hint goes out.
        await socket.SendAsync(Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(new { type = 1, invocationId = "ready", target = "JoinGroup", arguments = new[] { "dashboard" } }) + "\u001e"),
            WebSocketMessageType.Text, true, ct);
        while (!((await ReceiveAsync()).TryGetProperty("invocationId", out var id) && id.GetString() == "ready")) { }

        var sessionId = Guid.NewGuid();
        factory.Services.GetRequiredService<SessionWorkingPublisher>().TryNotify(sessionId).ShouldBeTrue();

        // The literal the browser listens for (client/src/hooks/useSignalRInvalidation.ts), not the server's constant: a rename on
        // one side alone must fail here (CARD-2933 review).
        while (true)
        {
            var frame = await ReceiveAsync();
            if (!frame.TryGetProperty("target", out var target) || target.GetString() != "SessionWorkingChanged") continue;
            var payload = frame.GetProperty("arguments")[0];
            if (payload.GetProperty("sessionId").GetGuid() != sessionId) continue;
            payload.EnumerateObject().Select(p => p.Name).ShouldBe(["sessionId"]);
            break;
        }
    }
}
