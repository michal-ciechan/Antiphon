using System.Buffers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace Antiphon.SessionRunner.Contracts;

public static class PhoneHomeFraming
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    // Protocol v1 writes the result coordinates before Payload and only scalar result
    // metadata after it. This allowance bounds the whole frame before decoding any body.
    private const int ReceiptEnvelopeBytes = 512;

    public static int Utf8ByteCount(string text) => Encoding.UTF8.GetByteCount(text);

    /// <summary>
    /// Returns false when accepting <paramref name="incomingBytes"/> would exceed
    /// <paramref name="limit"/>, including the already-accumulated prefix. Callers must not
    /// allocate the whole body after a false result.
    /// </summary>
    public static bool CanAccept(int accumulatedUtf8Bytes, int incomingBytes, int limit)
    {
        if (limit <= 0 || incomingBytes < 0 || accumulatedUtf8Bytes < 0)
            return false;
        if (incomingBytes > limit || accumulatedUtf8Bytes > limit)
            return false;
        return accumulatedUtf8Bytes + incomingBytes <= limit;
    }

    public static Task<PhoneHomeFrame?> ReadFrameAsync(WebSocket socket, int maxUtf8Bytes, CancellationToken ct) =>
        ReadFrameAsync(socket, maxUtf8Bytes, isReceiptResult: null, ct);

    public static async Task<PhoneHomeFrame?> ReadFrameAsync(
        WebSocket socket, int maxUtf8Bytes, Func<PhoneHomeFrame, bool>? isReceiptResult, CancellationToken ct)
    {
        var received = 0;
        MemoryStream? overflowSafe = null;
        PhoneHomeFrame? receipt = null;
        var payloadOffset = 0;
        var checkedReceipt = false;
        var discard = false;
        var fragmentSize = Math.Min(64 * 1024, maxUtf8Bytes);
        var buffer = ArrayPool<byte>.Shared.Rent(fragmentSize);
        try
        {
            WebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer, 0, fragmentSize), ct);
                if (result.MessageType == WebSocketMessageType.Close)
                    return null;
                if (!CanAccept(received, result.Count, maxUtf8Bytes))
                    throw new PhoneHomeTransportException(PhoneHomeProblemTypes.MessageTooLarge,
                        $"UTF-8 message exceeded {maxUtf8Bytes} bytes.");
                received += result.Count;
                if (!checkedReceipt && received > TranscriptPage.MaxBytes && isReceiptResult is not null)
                {
                    checkedReceipt = true;
                    // Once a 64 KiB fragment crosses the page limit, the buffered
                    // prefix already contains the complete v1 result header.
                    var header = ReceiptResultHeader(overflowSafe!, out payloadOffset);
                    if (header is not null && isReceiptResult(header))
                        receipt = header;
                }
                if (receipt is not null && received > TranscriptPage.MaxBytes + ReceiptEnvelopeBytes)
                {
                    // Drain to the normal frame limit, keeping later replies and heartbeats
                    // on this connection usable without allocating the refused body.
                    discard = true;
                    overflowSafe?.Dispose();
                    overflowSafe = null;
                }
                if (!discard)
                {
                    overflowSafe ??= new MemoryStream(Math.Min(maxUtf8Bytes, 64 * 1024));
                    if (receipt is not null && overflowSafe.Capacity < received)
                        overflowSafe.Capacity = received;
                    overflowSafe.Write(buffer, 0, result.Count);
                }
            } while (!result.EndOfMessage);

            return discard || receipt is not null && ReceiptPayloadExceedsLimit(overflowSafe!, payloadOffset)
                ? receipt! with { Kind = PhoneHomeFrameKind.Error, ErrorCode = PhoneHomeProblemTypes.MessageTooLarge, StatusCode = 413 }
                : Decode(overflowSafe!);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            overflowSafe?.Dispose();
        }
    }

    private static PhoneHomeFrame Decode(MemoryStream message) =>
        JsonSerializer.Deserialize<PhoneHomeFrame>(message.GetBuffer().AsSpan(0, (int)message.Length), Json)
        ?? throw new JsonException("Phone-home frame was empty.");

    private static PhoneHomeFrame? ReceiptResultHeader(MemoryStream message, out int payloadOffset)
    {
        payloadOffset = 0;
        var reader = new Utf8JsonReader(message.GetBuffer().AsSpan(0, ReceiptEnvelopeBytes),
            isFinalBlock: false, state: default);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject
            || !ReadMember(ref reader, "kind"u8, JsonTokenType.Number) || !reader.TryGetInt32(out var kind) || kind != (int)PhoneHomeFrameKind.Result
            || !ReadMember(ref reader, "epoch"u8, JsonTokenType.Number) || !reader.TryGetInt64(out var epoch)
            || !ReadMember(ref reader, "requestId"u8, JsonTokenType.String) || !reader.TryGetGuid(out var id)
            || !ReadMember(ref reader, "operation"u8, JsonTokenType.Number) || !reader.TryGetInt32(out var op) || op != (int)PhoneHomeOperation.Transcript
            || !ReadMember(ref reader, "payload"u8, JsonTokenType.StartObject))
            return null;
        payloadOffset = (int)reader.TokenStartIndex;
        return new(PhoneHomeFrameKind.Result, epoch, id, PhoneHomeOperation.Transcript);
    }

    private static bool ReadMember(ref Utf8JsonReader reader, ReadOnlySpan<byte> name, JsonTokenType valueType) =>
        reader.Read() && reader.TokenType == JsonTokenType.PropertyName && reader.ValueTextEquals(name)
        && reader.Read() && reader.TokenType == valueType;

    private static bool ReceiptPayloadExceedsLimit(MemoryStream message, int offset)
    {
        // Only borderline frames require parsing this far, and the parser never
        // constructs a JsonElement or decodes the transcript strings.
        var reader = new Utf8JsonReader(message.GetBuffer().AsSpan(offset, (int)message.Length - offset),
            isFinalBlock: false, state: default);
        if (!reader.Read() || !reader.TrySkip())
            throw new JsonException("Phone-home receipt payload was incomplete.");
        return reader.BytesConsumed > TranscriptPage.MaxBytes;
    }

    public static Task WriteFrameAsync(WebSocket socket, PhoneHomeFrame frame, int maxUtf8Bytes, CancellationToken ct) =>
        WriteFrameAsync(socket, frame, maxUtf8Bytes, countOnlyPool: false, ct);

    public static async Task WriteFrameAsync(WebSocket socket, PhoneHomeFrame frame, int maxUtf8Bytes,
        bool countOnlyPool, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(frame, Json);
        // Only shrink before any socket write. A peer that budgeted for the original
        // heartbeat still gets all its fields, including the count-only pool verdict.
        if ((countOnlyPool || bytes.Length > maxUtf8Bytes) && frame.Kind == PhoneHomeFrameKind.Heartbeat
            && frame.Payload is { ValueKind: JsonValueKind.Object } payload
            && payload.TryGetProperty("workspaceSlotPool", out var sample)
            && sample.Deserialize<WorkspaceSlotPoolSummary>(Json) is { } pool)
        {
            var fields = payload.Deserialize<Dictionary<string, JsonElement>>(Json)!;
            fields["workspaceSlotPool"] = JsonSerializer.SerializeToElement(new
            {
                pool.OpenQuarantines, pool.MaxQuarantinedDirectories,
                Degraded = pool.Reason == "quarantine_count",
            }, Json);
            frame = frame with { Payload = JsonSerializer.SerializeToElement(fields, Json) };
            bytes = JsonSerializer.SerializeToUtf8Bytes(frame, Json);
        }
        if (bytes.Length > maxUtf8Bytes)
            throw new PhoneHomeTransportException(PhoneHomeProblemTypes.MessageTooLarge,
                $"UTF-8 message exceeded {maxUtf8Bytes} bytes.");
        await socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct);
    }
}

public sealed class PhoneHomeTransportException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
