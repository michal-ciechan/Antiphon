using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
public sealed class PhoneHomeTrafficTests
{
    [Test]
    public async Task Moving_screens_and_live_events_fit_the_wire_budget_without_changing_delivery()
    {
        await using var host = await PhoneHomeTestHost.StartAsync();
        var legacy = await MeasureAsync(host, protocol: false, deflate: false);
        var plain = await MeasureAsync(host, protocol: true, deflate: false);
        var negotiated = await MeasureAsync(host, protocol: true, deflate: true);
        plain.ShouldBeGreaterThan(2_000_000);
        legacy.ShouldBe(plain);
        negotiated.ShouldBeLessThan(plain / 2);
    }

    private static async Task<long> MeasureAsync(PhoneHomeTestHost host, bool protocol, bool deflate)
    {
        var ticket = await host.RegisterAsync();
        PhoneHomeWireStream? wire = null;
        using var http = new HttpMessageInvoker(new SocketsHttpHandler
        {
            PlaintextStreamFilter = (context, _) =>
                ValueTask.FromResult<Stream>(wire = new PhoneHomeWireStream(context.PlaintextStream)),
        });
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader(PhoneHomeProtocol.TicketHeader, ticket.Ticket);
        if (protocol) socket.Options.AddSubProtocol(PhoneHomeEventPayload.TranscriptProtocol);
        if (deflate) socket.Options.DangerousDeflateOptions = new() { ClientContextTakeover = false, ServerContextTakeover = false };
        using var stop = new CancellationTokenSource(LoadTimeoutBounds.PhoneHomeSignalWait);
        var ct = stop.Token;
        await socket.ConnectAsync(host.ConnectUri, http, ct);
        socket.SubProtocol.ShouldBe(protocol ? PhoneHomeEventPayload.TranscriptProtocol : null);
        var live = await host.WaitLiveAsync(epoch: ticket.Epoch);
        const int limit = PhoneHomeProtocol.DefaultMaxMessageUtf8Bytes;
        var writer = new PhoneHomeConnectionWriter(socket, limit);
        var start = wire!.Written;
        var session = Guid.NewGuid();
        var now = DateTimeOffset.UnixEpoch;
        var source = new HostLoadSource("runner", Guid.NewGuid(), Guid.NewGuid(), 1);
        var processes = Enumerable.Range(1, 10).Select(i => new HostLoadProcess("worker", session, i, 500_000_000)).ToArray();
        var load = new HostLoadSample { Source = source, SampledAt = now, Processes = processes, CpuPercent = 35 };
        var stats = new RunnerHostStatsDto(now, 5, 60, 24,
            new(35, 11, 9, 8, 4_000_000, 5_000_000, 9_000_000, 0, 0, [], 10,
                processes.Select(p => new RunnerHostProcessDto(p.Name, session.ToString(), p.CpuPercent, 500_000_000)).ToArray()),
            new Dictionary<string, RunnerHostWindowRollups>(), new(3, 6, 1, 45000));
        var beat = new PhoneHomeCapacityHeartbeat(10, HostStats: stats);
        await HeartbeatAsync(beat);
        await HeartbeatAsync(beat with
        {
            WorkspaceSlotPool = new(3, 10) { QuarantinedBytes = 40_000_000_000 },
            WorkspaceSlotTransitions = [new("ws-01", 1, "Preparing", now, 4)],
        });
        await ReplyAsync(PhoneHomeOperation.HostLoadHistory, new HostLoadHistoryPage(1, source, [load], [], null, false, true));

        // The PTY mirrors 256–512 Ki characters. Each changed poll includes the overlapping raw tail.
        var screen = new StringBuilder();
        var random = new Random(2909);
        string Paint(int i) => $"\u001b[2K\u001b[{i % 40};1H\u001b[38;5;{i % 256}m⠋ Working {i}  {random.NextInt64():x16}  \u001b[0m\r\n";
        for (var i = 0; screen.Length < 320_000; i++) screen.Append(Paint(i));
        for (var i = 1; i <= 4; i++)
        {
            screen.Append(Paint(i));
            await ReplyAsync(PhoneHomeOperation.Snapshot, new RunnerSnapshotDto(session, screen.ToString(),
                $"Working {i}", i, now.UtcDateTime));
        }
        await ReplyAsync(PhoneHomeOperation.Buffer, new RunnerBufferDto(session, screen.ToString()[^240_000..], 4));

        var hub = new SessionRunnerEventHub();
        var reader = hub.Subscribe(ct);
        var sentAt = Stopwatch.GetTimestamp();
        var before = wire.Written;
        for (var i = 1; i <= 1250; i++)
            hub.Publish(SessionRunnerEventNames.SessionOutput, new RunnerOutputEvent(session, i, Paint(i)));
        var rows = new List<RunnerServerSentEvent>();
        while (reader.TryRead(out var item)) rows.Add(item);
        foreach (var row in rows) await writer.SendEventsAsync(ticket.Epoch, [row], ct);
        Console.WriteLine($"Output count={rows.Count} payload={rows.Sum(r => Encoding.UTF8.GetByteCount(r.Json))} wire={wire.Written - before} ms={Stopwatch.GetElapsedTime(sentAt).TotalMilliseconds:F1}");
        var prompts = Enumerable.Range(1, 12).Select(i => new RunnerTranscriptEvent(session, i, TranscriptKinds.UserPrompt,
            $"uuid-{i}", null, now, "user", $"Show the next test result {i} 😃", null, null, null, null, null)).ToArray();
        foreach (var prompt in prompts) hub.Publish(SessionRunnerEventNames.SessionTranscript, prompt);
        before = wire.Written;
        for (var i = 0; i < prompts.Length; i++)
            await writer.SendEventsAsync(ticket.Epoch, [await reader.ReadAsync(ct)], ct);
        Console.WriteLine($"Transcript count={prompts.Length} payload={prompts.Sum(p => JsonSerializer.SerializeToUtf8Bytes(p).Length)} wire={wire.Written - before}");
        foreach (var row in rows)
        {
            var received = await live.Events.ReadAsync(ct);
            received.Frame.Payload!.Value.GetRawText().ShouldBe(row.Json);
            received.Release();
        }
        foreach (var prompt in prompts)
        {
            var received = await live.Events.ReadAsync(ct);
            received.Frame.Payload!.Value.Deserialize<RunnerTranscriptEvent>().ShouldBe(prompt);
            received.Release();
        }
        live.AccountingSnapshot().ReleasedEvents.ShouldBe(rows.Count + prompts.Length);
        var total = wire.Written - start;
        Console.WriteLine($"protocol={protocol} deflate={deflate} wire={total}");
        return total;

        async Task HeartbeatAsync(PhoneHomeCapacityHeartbeat sample) =>
            await SendAsync(new(PhoneHomeFrameKind.Heartbeat, ticket.Epoch, Guid.NewGuid(),
                Payload: JsonSerializer.SerializeToElement(sample, PhoneHomeFraming.Json)));

        async Task ReplyAsync<T>(PhoneHomeOperation operation, T dto)
        {
            var reply = live.RequestAsync(operation, new { sessionId = session }, ct);
            var request = await PhoneHomeFraming.ReadFrameAsync(socket, limit, ct);
            var payload = JsonSerializer.SerializeToElement(dto, PhoneHomeFraming.Json);
            await SendAsync(new(PhoneHomeFrameKind.Result, ticket.Epoch, request!.RequestId, operation, payload));
            JsonElement.DeepEquals((await reply).Payload!.Value, payload).ShouldBeTrue();
        }

        async Task SendAsync(PhoneHomeFrame frame)
        {
            var offset = wire.Written;
            await writer.SendAsync(frame, ct);
            Console.WriteLine($"{frame.Operation?.ToString() ?? frame.Kind.ToString()} payload={PhoneHomeEventPayload.Measure(frame.Payload)} json={JsonSerializer.SerializeToUtf8Bytes(frame, PhoneHomeFraming.Json).Length} wire={wire.Written - offset}");
        }
    }
}
