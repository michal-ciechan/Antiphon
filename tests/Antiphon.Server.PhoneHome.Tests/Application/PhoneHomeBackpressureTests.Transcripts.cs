using System.Diagnostics;
using System.Net.WebSockets;
using System.Text.Json;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

public partial class PhoneHomeBackpressureTests
{
    private const string TranscriptProtocol = "antiphon.transcripts.v1";

    private static RunnerTranscriptEvent Prompt(int n, string text = "next \"line\"\r\n日本語 😃") =>
        new(Guid.Empty, n, TranscriptKinds.UserPrompt, $"uuid-{n}", null, DateTimeOffset.UnixEpoch,
            "user", text, null, null, null, null, null);

    [Test]
    public async Task C2909_negotiated_compressed_bundle_returns_credit_for_each_prompt()
    {
        await using var host = await PhoneHomeTestHost.StartAsync();
        var ticket = await host.RegisterAsync();
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader(PhoneHomeProtocol.TicketHeader, ticket.Ticket);
        socket.Options.AddSubProtocol(TranscriptProtocol);
        socket.Options.DangerousDeflateOptions = new() { ClientContextTakeover = false, ServerContextTakeover = false };
        socket.Options.CollectHttpResponseDetails = true;
        using var stop = new CancellationTokenSource(LoadTimeoutBounds.PhoneHomeSignalWait);
        await socket.ConnectAsync(host.ConnectUri, stop.Token);
        socket.SubProtocol.ShouldBe(TranscriptProtocol);
        socket.HttpResponseHeaders!["Sec-WebSocket-Extensions"].Single().ShouldContain("permessage-deflate");
        var live = await host.WaitLiveAsync();
        var prompts = new[] { Prompt(1), Prompt(2), Prompt(3) };
        var hub = new SessionRunnerEventHub();
        var reader = hub.Subscribe(stop.Token);
        var events = new List<RunnerServerSentEvent>();
        foreach (var prompt in prompts)
        {
            hub.Publish(SessionRunnerEventNames.SessionTranscript, prompt);
            events.Add(await reader.ReadAsync(stop.Token));
        }
        var writer = new PhoneHomeConnectionWriter(socket, 32 * 1024);
        await writer.SendEventsAsync(ticket.Epoch, events, stop.Token);
        await PhoneHomeHostedRunner.UntilAsync(() => live.PendingEvents == 3, "three individual leases");
        var total = prompts.Sum(p => JsonSerializer.SerializeToUtf8Bytes(p).Length);
        live.PendingEventBytes.ShouldBe(total);
        foreach (var prompt in prompts)
        {
            var item = await live.Events.ReadAsync(stop.Token);
            item.Frame.Payload!.Value.Deserialize<RunnerTranscriptEvent>().ShouldBe(prompt);
            item.Release();
            total -= JsonSerializer.SerializeToUtf8Bytes(prompt).Length;
            live.PendingEventBytes.ShouldBe(total);
        }
        live.AccountingSnapshot().ReleasedEvents.ShouldBe(3);
    }

    [Test]
    [Arguments(3, 4096)]
    [Arguments(8, 1200)]
    public async Task C2909_window_splits_ready_rows_before_a_barrier(int count, int bytes)
    {
        await using var p = new ProtocolRunner(new(1, count, bytes), TranscriptProtocol);
        var hold = p.Socket.HoldNextSend();
        p.Output(Guid.Empty, 1, "first");
        await hold.Entered.Task.WaitAsync(LoadTimeoutBounds.PhoneHomeSignalWait);
        var prompts = new[] { Prompt(2), Prompt(3), Prompt(4) };
        foreach (var prompt in prompts)
            p.Runtime.EventHubForTest.Publish(SessionRunnerEventNames.SessionTranscript, prompt);
        p.Output(Guid.Empty, 5, "barrier");
        hold.Release.TrySetResult();
        await PhoneHomeHostedRunner.UntilAsync(() => p.Service.WaitingForEventCredit, "next record waits outside the send gate");
        await p.BarrierAsync();
        var sent = p.Events;
        sent.Count.ShouldBe(2);
        sent[1].Payload!.Value.Deserialize<RunnerTranscriptEvent[]>().ShouldBe(prompts[..2]);
        p.Service.EventPressure.PendingEvents.ShouldBe(2);
        p.Update(7, 3, PhoneHomeEventPayload.Measure(sent[0].Payload) +
            prompts[..2].Sum(x => JsonSerializer.SerializeToUtf8Bytes(x).Length));
        await PhoneHomeHostedRunner.UntilAsync(() => p.Service.EventPressure.PendingEvents == 0, "remaining events drain");
        p.Events[2].Payload!.Value.Deserialize<RunnerTranscriptEvent>().ShouldBe(prompts[2]);
        p.Events[3].EventName.ShouldBe(SessionRunnerEventNames.SessionOutput);
    }

    [Test]
    public async Task C2909_ready_burst_wire_cost_order_and_rollout()
    {
        await using var runner = new ProtocolRunner(null);
        var rows = Enumerable.Range(1, 1024).Select(i => Prompt(i)).ToArray();
        await CaptureAsync(runner.Service, rows[..8], true, true); // Warm serializers and deflate.
        var legacy = await CaptureAsync(runner.Service, rows[..2], false, false);
        legacy.Count.ShouldBe(2);
        var large = Prompt(4, new string('x', 35_000));
        var split = await CaptureAsync(runner.Service, [rows[0], rows[1], large, rows[2]], true, true,
            limit: 40_000);
        split.Count.ShouldBe(3);
        split[0].Payload!.Value.GetArrayLength().ShouldBe(2);
        split[1].Payload!.Value.Deserialize<RunnerTranscriptEvent>().ShouldBe(large);
        split[2].Payload!.Value.Deserialize<RunnerTranscriptEvent>().ShouldBe(rows[2]);
        var plain = await CaptureAsync(runner.Service, rows, true, false);
        var compressed = await CaptureAsync(runner.Service, rows, true, true);
        foreach (var frames in new[] { plain, compressed })
        {
            frames.Count.ShouldBeLessThan(32);
            var decoded = new List<RunnerTranscriptEvent>();
            foreach (var frame in frames)
            {
                frame.Kind.ShouldBe(PhoneHomeFrameKind.Event);
                frame.EventName.ShouldBe(SessionRunnerEventNames.SessionTranscript);
                if (frame.Payload!.Value.ValueKind == JsonValueKind.Array)
                    decoded.AddRange(frame.Payload.Value.Deserialize<RunnerTranscriptEvent[]>()!);
                else
                    decoded.Add(frame.Payload.Value.Deserialize<RunnerTranscriptEvent>()!);
            }
            decoded.ShouldBe(rows);
        }
    }

    private static async Task<List<PhoneHomeFrame>> CaptureAsync(PhoneHomeConnectionService service,
        RunnerTranscriptEvent[] rows, bool negotiated, bool compress, int limit = 32 * 1024)
    {
        using var stream = new MemoryStream(1024 * 1024);
        var options = new WebSocketCreationOptions
        {
            SubProtocol = negotiated ? TranscriptProtocol : null,
            DangerousDeflateOptions = compress ? new() { ClientContextTakeover = false, ServerContextTakeover = false } : null,
        };
        using var sender = WebSocket.CreateFromStream(stream, options);
        var writer = new PhoneHomeConnectionWriter(sender, limit);
        var hub = new SessionRunnerEventHub();
        using var stop = new CancellationTokenSource();
        var reader = hub.Subscribe(stop.Token);
        // A completed, prefilled subscription and MemoryStream keep all measured work on this thread.
        var start = GC.GetAllocatedBytesForCurrentThread();
        foreach (var row in rows) hub.Publish(SessionRunnerEventNames.SessionTranscript, row);
        stop.Cancel();
        var ready = Stopwatch.GetTimestamp();
        var sent = service.EventLoopAsync(writer, 7, reader, CancellationToken.None);
        var elapsed = Stopwatch.GetElapsedTime(ready);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        var synchronous = sent.IsCompleted;
        await sent;
        synchronous.ShouldBeTrue("no coalescing delay for ready records");
        var bytes = stream.Length;
        stream.Position = 0;
        options.IsServer = true;
        using var receiver = WebSocket.CreateFromStream(stream, options);
        var frames = new List<PhoneHomeFrame>();
        while (stream.Position < bytes)
            frames.Add((await PhoneHomeFraming.ReadFrameAsync(receiver, limit, CancellationToken.None))!);
        Console.WriteLine($"C2909 rows={rows.Length} negotiated={negotiated} deflate={compress} bytes={bytes} frames={frames.Count} allocated={allocated} drainMs={elapsed.TotalMilliseconds:F3}");
        return frames;
    }
}
