using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
[NotInParallel(nameof(PhoneHomeLateReplyTests))]
[ClassDataSource<PhoneHomeLateReplyTests.SharedHost>(Shared = SharedType.PerClass)]
public sealed class PhoneHomeLateReplyTests(PhoneHomeLateReplyTests.SharedHost shared)
{
    private const int Chunk = 65_536;
    private const string JsonFault = "receive_fault:JsonException";
    private enum Request { Deadline, Cancelled, Receipt, Ordinary, CancelledList, StaleHealth }

    [Test]
    public Task Deadline_drains_large_result() =>
        ExchangeAsync(Request.Deadline, 80 * Chunk, canary: true);

    [Test]
    public Task Live_receipt_refuses_large_result() =>
        ExchangeAsync(Request.Receipt, 80 * Chunk, canary: true, refused: true);

    [Test]
    public Task Valid_late_result_keeps_connection() =>
        ExchangeAsync(Request.Cancelled, 80 * Chunk);

    [Test]
    public Task Short_late_result_skips_decode() =>
        ExchangeAsync(Request.Cancelled, Chunk, canary: true);

    [Test]
    public Task Ordinary_transcript_keeps_body() =>
        ExchangeAsync(Request.Ordinary, 80 * Chunk);

    [Test]
    public Task Late_result_obeys_wire_limit() =>
        ExchangeAsync(Request.Cancelled, 256 * Chunk, close: "phone_home_message_too_large", seconds: 10);

    [Test]
    public Task Compact_late_list_skips_decode() =>
        ExchangeAsync(Request.CancelledList, 0, canary: true);

    [Test]
    public Task Stale_result_cannot_take_health() =>
        ExchangeAsync(Request.StaleHealth, 0, canary: true);

    [Test]
    public async Task Receipt_measures_payload_bytes()
    {
        // The enclosing {"text":""} costs eleven bytes.
        await ExchangeAsync(Request.Receipt, 4_194_293, seconds: 10);
        await ExchangeAsync(Request.Receipt, 4_194_294, refused: true, seconds: 10);
    }

    [Test]
    public Task Live_decode_fault_remains_visible() =>
        ExchangeAsync(Request.Ordinary, Chunk, canary: true, close: JsonFault);

    public sealed class SharedHost : IAsyncDisposable
    {
        private Task<PhoneHomeTestHost>? _start;
        internal long RegisteredAt { get; private set; }

        internal async Task<PhoneHomeTestHost> OpenAsync()
        {
            if (_start is not null)
                return await _start.WaitAsync(TimeSpan.FromSeconds(10));
            var start = Stopwatch.GetTimestamp();
            _start = PhoneHomeTestHost.StartAsync(shutdownTimeout: TimeSpan.FromSeconds(10),
                mapEndpoints: app => app.Use((context, next) =>
                {
                    // Split ConnectPeerAsync at the registration response, before the socket upgrade.
                    if (context.Request.Path == PhoneHomeProtocol.RegisterPath)
                        context.Response.OnStarting(() =>
                        {
                            RegisteredAt = Stopwatch.GetTimestamp();
                            return Task.CompletedTask;
                        });
                    return next(context);
                }));
            var host = await _start.WaitAsync(TimeSpan.FromSeconds(10));
            Console.WriteLine($"hostStartMs={Stopwatch.GetElapsedTime(start).TotalMilliseconds:F2}");
            return host;
        }

        public async ValueTask DisposeAsync()
        {
            if (_start is null) return;
            var host = await _start.WaitAsync(TimeSpan.FromSeconds(10));
            var start = Stopwatch.GetTimestamp();
            await host.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            Console.WriteLine($"hostStopMs={Stopwatch.GetElapsedTime(start).TotalMilliseconds:F2}");
        }
    }

    private async Task ExchangeAsync(Request request, int textBytes, bool canary = false,
        bool refused = false, string? close = null, int seconds = 6)
    {
        var host = await shared.OpenAsync();
        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        var ct = watchdog.Token;
        using var stopRegistration = ct.Register(host.Http.CancelPendingRequests);
        var clock = new FakeTimeProvider();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5), clock);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        var start = Stopwatch.GetTimestamp();
        var connecting = host.ConnectPeerAsync();
        var pending = new List<Task>(2);
        try
        {
            var peer = await connecting.WaitAsync(ct);
            Console.WriteLine($"registerMs={Stopwatch.GetElapsedTime(start, shared.RegisteredAt).TotalMilliseconds:F2} " +
                $"connectMs={Stopwatch.GetElapsedTime(shared.RegisteredAt).TotalMilliseconds:F2}");
            var live = host.Directory.SnapshotLive().ShouldNotBeNull();
            live.Epoch.ShouldBe(peer.Epoch);
            var firstSeen = new TaskCompletionSource<PhoneHomeFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
            var healthSeen = new TaskCompletionSource<PhoneHomeFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
            peer.SilentWhen(frame =>
            {
                (frame.Operation == PhoneHomeOperation.Health ? healthSeen : firstSeen).TrySetResult(frame);
                return true;
            });

            var cancelled = request is Request.Deadline or Request.Cancelled or Request.CancelledList;
            Task<PhoneHomeFrame>? first = null;
            PhoneHomeFrame? original = null;
            if (request != Request.StaleHealth)
            {
                start = Stopwatch.GetTimestamp();
                var sessionId = Guid.NewGuid();
                first = request switch
                {
                    Request.CancelledList => live.RequestAsync(PhoneHomeOperation.List, null, caller.Token),
                    Request.Ordinary => live.RequestAsync(PhoneHomeOperation.Transcript, new { sessionId }, caller.Token),
                    _ => live.RequestReceiptTranscriptAsync(new { sessionId, since = 0L, stream = (string?)null, page = 1 }, caller.Token)
                };
                pending.Add(first);
                original = await firstSeen.Task.WaitAsync(ct);
                LogRequest(live, original, start);
                original.Operation.ShouldBe(request == Request.CancelledList ? PhoneHomeOperation.List : PhoneHomeOperation.Transcript);
                live.PendingWaiters.ShouldBe(1);
                if (cancelled)
                {
                    start = Stopwatch.GetTimestamp();
                    if (request == Request.Deadline) clock.Advance(TimeSpan.FromSeconds(5));
                    else caller.Cancel();
                    await Task.WhenAny(first).WaitAsync(ct);
                    first.IsCanceled.ShouldBeTrue();
                    live.PendingWaiters.ShouldBe(0);
                    Console.WriteLine($"cancelMs={Stopwatch.GetElapsedTime(start).TotalMilliseconds:F2}");
                }
            }

            start = Stopwatch.GetTimestamp();
            var health = live.RequestAsync(PhoneHomeOperation.Health, null, ct);
            pending.Add(health);
            var current = await healthSeen.Task.WaitAsync(ct);
            LogRequest(live, current, start);
            if (original is not null) original.RequestId.ShouldNotBe(current.RequestId);
            live.PendingWaiters.ShouldBe(first is null || cancelled ? 1 : 2);

            var marker = Guid.NewGuid().ToString("N");
            var reply = original ?? current with { Epoch = current.Epoch - 1 };
            Exception? sendError = null;
            try
            {
                await SendResultAsync(peer.Socket, reply, textBytes, canary, ct);
                start = Stopwatch.GetTimestamp();
                await PhoneHomeFraming.WriteFrameAsync(peer.Socket, new PhoneHomeFrame(
                    PhoneHomeFrameKind.Result, current.Epoch, current.RequestId, PhoneHomeOperation.Health,
                    JsonSerializer.SerializeToElement(new { marker })), 16 * 1024 * 1024, ct);
            }
            catch (Exception ex) when (ex is WebSocketException or InvalidOperationException or IOException)
            {
                // A server close can race the trailer or Health write. Only the RPCs prove the outcome.
                sendError = ex;
            }

            await Task.WhenAll(pending).WaitAsync(ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            ct.ThrowIfCancellationRequested();
            pending.Clear();
            var evidence = $"first={Outcome(first)} health={Outcome(health)} reason={live.LastDisconnectReason} " +
                $"sendError={sendError?.GetType().Name}";
            Console.WriteLine($"healthMs={Stopwatch.GetElapsedTime(start).TotalMilliseconds:F2} {evidence}");
            if (close is not null)
            {
                AssertClosed(health, evidence);
                live.LastDisconnectReason.ShouldBe(close, evidence);
                if (!cancelled) AssertClosed(first!, evidence);
                host.Directory.SnapshotLive().ShouldBeNull();
            }
            else
            {
                if (first is not null && !cancelled)
                {
                    var frame = AssertReply(first, original!, refused ? PhoneHomeFrameKind.Error : PhoneHomeFrameKind.Result, evidence);
                    if (refused)
                    {
                        frame.StatusCode.ShouldBe(413);
                        frame.ErrorCode.ShouldBe("phone_home_message_too_large");
                    }
                    else
                    {
                        var text = frame.Payload!.Value.GetProperty("text").GetString().ShouldNotBeNull();
                        text.Length.ShouldBe(textBytes);
                        text.AsSpan().ContainsAnyExcept('x').ShouldBeFalse();
                    }
                }
                var result = AssertReply(health, current, PhoneHomeFrameKind.Result, evidence);
                result.Payload!.Value.GetProperty("marker").GetString().ShouldBe(marker);
                host.Directory.SnapshotLive().ShouldBeSameAs(live);
                live.SocketOpen.ShouldBeTrue();
                live.LastDisconnectReason.ShouldBeNull();
                sendError.ShouldBeNull();
            }
            if (cancelled) first!.IsCanceled.ShouldBeTrue();
            live.PendingWaiters.ShouldBe(0);
        }
        finally
        {
            start = Stopwatch.GetTimestamp();
            if (pending.Count != 0)
            {
                watchdog.Cancel();
                await Task.WhenAll(pending).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
            if (!connecting.IsCompleted) await ((Task)connecting).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (connecting.IsCompletedSuccessfully) await connecting.Result.DisposeAsync();
            Console.WriteLine($"cleanupMs={Stopwatch.GetElapsedTime(start).TotalMilliseconds:F2}");
        }
        ct.ThrowIfCancellationRequested();
    }

    private static void LogRequest(PhoneHomeLiveConnection live, PhoneHomeFrame frame, long start)
    {
        Console.WriteLine($"runner={live.RunnerId} epoch={frame.Epoch} id={frame.RequestId} op={frame.Operation} " +
            $"requestMs={Stopwatch.GetElapsedTime(start).TotalMilliseconds:F2}");
        frame.Epoch.ShouldBe(live.Epoch);
        frame.RequestId.ShouldNotBe(Guid.Empty);
    }

    private static string Outcome(Task<PhoneHomeFrame>? rpc) => rpc switch
    {
        null => "none",
        { IsCompletedSuccessfully: true } => $"{rpc.Result.Kind}/{rpc.Result.StatusCode}",
        _ => (rpc.Exception?.GetBaseException() as PhoneHomeTransportException)?.Code ?? rpc.Status.ToString()
    };

    private static void AssertClosed(Task<PhoneHomeFrame> rpc, string evidence) =>
        (rpc.Exception?.GetBaseException()).ShouldBeOfType<PhoneHomeTransportException>(evidence)
            .Code.ShouldBe("phone_home_connection_closed_in_flight", evidence);

    private static PhoneHomeFrame AssertReply(Task<PhoneHomeFrame> rpc, PhoneHomeFrame request,
        PhoneHomeFrameKind expected, string evidence)
    {
        rpc.IsCompletedSuccessfully.ShouldBeTrue(evidence);
        var result = rpc.Result;
        result.Kind.ShouldBe(expected, evidence);
        result.Operation.ShouldBe(request.Operation);
        result.Epoch.ShouldBe(request.Epoch);
        result.RequestId.ShouldBe(request.RequestId);
        return result;
    }

    private static async Task SendResultAsync(WebSocket socket, PhoneHomeFrame request, int textBytes,
        bool canary, CancellationToken ct)
    {
        // Split inside the ID. Only the trailer ends the message, even for a compact payload.
        var prefix = Encoding.UTF8.GetBytes($"{{\"kind\":2,\"epoch\":{request.Epoch},\"requestId\":\"{request.RequestId:D}\"," +
            $"\"operation\":{(int)request.Operation!},\"payload\":" + (request.Operation switch
            {
                PhoneHomeOperation.List => "[]",
                PhoneHomeOperation.Health => "{\"marker\":\"stale\"}",
                _ => "{\"text\":\""
            }));
        var trailer = Encoding.UTF8.GetBytes((textBytes > 0 ? "\"}" : "") +
            (canary ? ",\"statusCode\":\"decode canary\"}" : ",\"statusCode\":200}"));
        var bytes = prefix.Length + textBytes + trailer.Length;
        if (textBytes == 0) bytes.ShouldBeLessThan(512);
        else bytes.ShouldBe(textBytes + (canary ? 136 : 124) + request.Epoch.ToString().Length - 1);

        var chunk = new byte[Math.Min(textBytes, Chunk)];
        Array.Fill(chunk, (byte)'x');
        var start = Stopwatch.GetTimestamp();
        var slowest = TimeSpan.Zero;
        var sent = 0;
        async ValueTask SendAsync(ReadOnlyMemory<byte> fragment, bool end = false)
        {
            var before = Stopwatch.GetTimestamp();
            await socket.SendAsync(fragment, WebSocketMessageType.Text, end, ct);
            var elapsed = Stopwatch.GetElapsedTime(before);
            if (elapsed > slowest) slowest = elapsed;
            sent += fragment.Length;
        }

        try
        {
            await SendAsync(prefix.AsMemory(0, 48));
            await SendAsync(prefix.AsMemory(48));
            for (var remaining = textBytes; remaining > 0; remaining -= Chunk)
                await SendAsync(chunk.AsMemory(0, Math.Min(remaining, Chunk)));
            await SendAsync(trailer, end: true);
        }
        finally
        {
            Console.WriteLine($"replyEpoch={request.Epoch} bytes={sent}/{bytes} " +
                $"fragmentsMs={Stopwatch.GetElapsedTime(start).TotalMilliseconds:F2} slowestMs={slowest.TotalMilliseconds:F2}");
        }
    }
}
