using System.Buffers;
using System.Net.WebSockets;
using System.Text.Json;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.SessionRunner;

/// <summary>
/// CARD-0631 D-4: the one writer for one phone-home socket. Replies, request-limit errors,
/// heartbeats and events all send through it, so two producers never write the same socket at
/// once - a WebSocket permits a single outstanding send, and an overlapping send throws and
/// loses its frame. It belongs to exactly one connection: a task that outlives its connection
/// keeps this writer and this socket, and can never send onto the replacement.
/// </summary>
internal sealed class PhoneHomeConnectionWriter(WebSocket socket, int maxUtf8Bytes, PhoneHomeTraffic? traffic = null)
{
    private static readonly TimeSpan CloseGateWait = TimeSpan.FromSeconds(5);

    // Never disposed: a task that outlived its connection may still be waiting on it, and a
    // SemaphoreSlim without an AvailableWaitHandle holds nothing that needs disposal.
    private readonly SemaphoreSlim _gate = new(1, 1);

    // One event producer per connection. Do not retain an oversized individual record.
    private readonly ArrayBufferWriter<byte> _eventBuffer = new(PhoneHomeEventPayload.MaxBatchBytes);

    public WebSocket Socket { get; } = socket;
    public int MaxUtf8Bytes { get; } = maxUtf8Bytes;
    public bool CountOnlyPool { get; init; }

    public async Task SendAsync(PhoneHomeFrame frame, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var before = traffic?.Written ?? 0;
            var bytes = await PhoneHomeFraming.WriteFrameAsync(Socket, frame, MaxUtf8Bytes, CountOnlyPool, ct);
            traffic?.Record(frame, bytes, before);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SendEventsAsync(long epoch, IReadOnlyList<RunnerServerSentEvent> events, CancellationToken ct)
    {
        var name = events[0].EventName;
        var buffer = events[0].Utf8Json.Length > PhoneHomeEventPayload.MaxBatchBytes - 256
            ? new ArrayBufferWriter<byte>(256 + events[0].Utf8Json.Length)
            : _eventBuffer;
        buffer.ResetWrittenCount();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteNumber("kind", (int)PhoneHomeFrameKind.Event);
            json.WriteNumber("epoch", epoch);
            json.WriteString("requestId", Guid.Empty);
            json.WriteString("eventName", name);
            json.WritePropertyName("payload");
            if (events.Count > 1) json.WriteStartArray();
            // Only the hub's serializer constructs these values. Preserve its exact credit bytes.
            for (var i = 0; i < events.Count; i++)
                json.WriteRawValue(events[i].Utf8Json.Span, skipInputValidation: true);
            if (events.Count > 1) json.WriteEndArray();
            json.WriteEndObject();
        }

        await _gate.WaitAsync(ct);
        try
        {
            var before = traffic?.Written ?? 0;
            await PhoneHomeFraming.WriteMessageAsync(Socket, buffer.WrittenMemory, MaxUtf8Bytes,
                compress: name == SessionRunnerEventNames.SessionTranscript, ct);
            traffic?.RecordEvents(name, events.Count, buffer.WrittenCount, before);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// End this connection after a send failed: the server then observes a transport failure
    /// instead of a healthy socket that silently lost a reply.
    /// </summary>
    public void Abort()
    {
        try { Socket.Abort(); }
        catch { /* already gone */ }
    }

    /// <summary>
    /// Close without overlapping a data send. The connection token is already cancelled, so a
    /// queued send gives up and an in-progress one ends promptly; if the gate still cannot be
    /// taken, the socket is aborted rather than closed underneath a send.
    /// </summary>
    public async Task CloseAsync(WebSocketCloseStatus status, string description)
    {
        if (!await _gate.WaitAsync(CloseGateWait))
        {
            Abort();
            return;
        }

        try
        {
            await Socket.CloseAsync(status, description, CancellationToken.None);
        }
        finally
        {
            _gate.Release();
        }
    }
}
