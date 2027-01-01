using System.Buffers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace Antiphon.SessionRunner.Contracts;

public enum PhoneHomeResultDisposition { Decode, Receipt, Drain }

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
        ReadFrameAsync(socket, maxUtf8Bytes, classifyResult: null, ct);

    public static async Task<PhoneHomeFrame?> ReadFrameAsync(
        WebSocket socket, int maxUtf8Bytes, Func<long, Guid, PhoneHomeResultDisposition>? classifyResult, CancellationToken ct)
    {
        var fragmentSize = Math.Min(64 * 1024, maxUtf8Bytes);
        var buffer = ArrayPool<byte>.Shared.Rent(fragmentSize);
        MemoryStream? message = null;
        try
        {
            while (true)
            {
                var received = 0;
                var inspect = classifyResult;
                var discard = false;
                PhoneHomeFrame? receipt = null;
                var payloadOffset = 0;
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
                    if (discard)
                        continue;

                    message ??= new MemoryStream(inspect is null ? fragmentSize : ReceiptEnvelopeBytes);
                    var copied = 0;
                    if (inspect is not null && (received >= ReceiptEnvelopeBytes || result.EndOfMessage))
                    {
                        // Complete the bounded prefix before retaining any more of this fragment.
                        copied = Math.Min(result.Count, ReceiptEnvelopeBytes - (int)message.Length);
                        message.Write(buffer, 0, copied);
                        (discard, receipt, payloadOffset) = InspectResultHeader(message, inspect);
                        inspect = null;
                    }

                    if (discard || receipt is not null && received > TranscriptPage.MaxBytes + ReceiptEnvelopeBytes)
                    {
                        discard = true;
                        message.Dispose();
                        message = null;
                        continue;
                    }

                    // Cap the last doubling for a receipt at one page plus the envelope.
                    if (receipt is not null && received > message.Capacity && message.Capacity > TranscriptPage.MaxBytes / 2)
                        message.Capacity = TranscriptPage.MaxBytes + ReceiptEnvelopeBytes;
                    message.Write(buffer, copied, result.Count - copied);
                } while (!result.EndOfMessage);

                if (receipt is not null && (discard || received > TranscriptPage.MaxBytes
                    && ReceiptPayloadExceedsLimit(message!, payloadOffset)))
                    return receipt with { Kind = PhoneHomeFrameKind.Error, ErrorCode = PhoneHomeProblemTypes.MessageTooLarge, StatusCode = 413 };
                if (!discard)
                    return Decode(message!);
                // An undeliverable Result has no caller. Start the next message on this socket.
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            message?.Dispose();
        }
    }

    private static PhoneHomeFrame Decode(MemoryStream message) =>
        JsonSerializer.Deserialize<PhoneHomeFrame>(message.GetBuffer().AsSpan(0, (int)message.Length), Json)
        ?? throw new JsonException("Phone-home frame was empty.");

    private static (bool Drain, PhoneHomeFrame? Receipt, int PayloadOffset) InspectResultHeader(
        MemoryStream prefix, Func<long, Guid, PhoneHomeResultDisposition> classifyResult)
    {
        var reader = new Utf8JsonReader(prefix.GetBuffer().AsSpan(0, (int)prefix.Length),
            isFinalBlock: false, state: default);
        try
        {
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject
                || !ReadMember(ref reader, "kind"u8, JsonTokenType.Number) || !reader.TryGetInt32(out var kind) || kind != (int)PhoneHomeFrameKind.Result
                || !ReadMember(ref reader, "epoch"u8, JsonTokenType.Number) || !reader.TryGetInt64(out var epoch)
                || !ReadMember(ref reader, "requestId"u8, JsonTokenType.String) || !reader.TryGetGuid(out var id))
                return default;

            var disposition = classifyResult(epoch, id);
            if (disposition == PhoneHomeResultDisposition.Drain)
                return (true, null, 0);
            if (disposition != PhoneHomeResultDisposition.Receipt
                || !ReadMember(ref reader, "operation"u8, JsonTokenType.Number) || !reader.TryGetInt32(out var op) || op != (int)PhoneHomeOperation.Transcript
                || !ReadMember(ref reader, "payload"u8, JsonTokenType.StartObject))
                return default;

            return (false, new(PhoneHomeFrameKind.Result, epoch, id, PhoneHomeOperation.Transcript), (int)reader.TokenStartIndex);
        }
        catch (JsonException)
        {
            // An unrecognized prefix grants no discard authority. Decode the complete frame normally.
            return default;
        }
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

    public static async Task<int> WriteFrameAsync(WebSocket socket, PhoneHomeFrame frame, int maxUtf8Bytes,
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
        // A moving PTY invalidates its match key on every paint. The next poll repeats
        // most of the raw tail. Keep small replies (including unchanged reads) plain.
        var compress = frame.Kind == PhoneHomeFrameKind.Result
            && frame.Operation is PhoneHomeOperation.Snapshot or PhoneHomeOperation.Buffer
            && bytes.Length >= 1024;
        await WriteMessageAsync(socket, bytes, maxUtf8Bytes, compress, ct);
        return bytes.Length;
    }

    public static ValueTask WriteMessageAsync(WebSocket socket, ReadOnlyMemory<byte> bytes,
        int maxUtf8Bytes, bool compress, CancellationToken ct)
    {
        if (bytes.Length > maxUtf8Bytes)
            throw new PhoneHomeTransportException(PhoneHomeProblemTypes.MessageTooLarge,
                $"UTF-8 message exceeded {maxUtf8Bytes} bytes.");
        // Without negotiated per-message deflate the socket still writes plain JSON.
        var flags = WebSocketMessageFlags.EndOfMessage;
        if (!compress)
            flags |= WebSocketMessageFlags.DisableCompression;
        return socket.SendAsync(bytes, WebSocketMessageType.Text, flags, ct);
    }
}

public sealed class PhoneHomeTransportException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
