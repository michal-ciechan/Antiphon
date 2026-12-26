using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Antiphon.Server.Application.Dtos;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-2395 / CARD-2748. SHA-256 over the sanitized source record. Each field has a
/// presence byte so null and empty differ. Neither runner nor stored sequence enters the hash.
/// </summary>
internal static class TranscriptNullUuidIdentityHash
{
    internal const string DomainPrefix = "null-uuid-v1";

    // The left neighbour is known even at the live edge. A UUID restarts the chain, so
    // rereading copied history after a fork produces the same keys from that UUID on.
    // Carry only the last key across live deliveries and receipt pages, never a payload.
    internal readonly record struct Anchor(long Sequence, string Kind, string? Uuid, string? Hash);

    internal static Dictionary<long, string> ForBatch(IReadOnlyList<SessionRunnerTranscriptEvent> entries,
        Anchor? previous, out Anchor last)
    {
        var keys = new Dictionary<long, string>();
        if (previous?.Sequence != entries[0].Sequence - 1)
            previous = null;
        foreach (var e in entries)
        {
            if (e.Uuid is not null)
            {
                previous = new Anchor(e.Sequence, e.Kind, e.Uuid, null);
                continue;
            }

            // One runner sequence names one event within a batch, even for a duplicate delivery.
            if (keys.ContainsKey(e.Sequence)) continue;
            var hash = Compute(e, previous);
            keys.Add(e.Sequence, hash);
            previous = new Anchor(e.Sequence, e.Kind, null, hash);
        }
        last = previous!.Value;
        return keys;
    }

    private static string Compute(SessionRunnerTranscriptEvent e, Anchor? previous)
    {
        using var buffer = new MemoryStream();
        buffer.Write(Encoding.UTF8.GetBytes(DomainPrefix));
        Write(buffer, e.Kind);
        WriteTimestamp(buffer, e.Timestamp);
        Write(buffer, e.ParentUuid);
        Write(buffer, e.Role);
        Write(buffer, e.Text);
        Write(buffer, e.ToolName);
        Write(buffer, e.ToolInput);
        Write(buffer, e.ToolUseId);
        Write(buffer, e.ToolIsError);
        Write(buffer, e.StopReason);
        Write(buffer, e.ApiCallId);
        Write(buffer, e.InputTokens);
        Write(buffer, e.OutputTokens);
        Write(buffer, e.CacheReadTokens);
        Write(buffer, e.CacheCreationTokens);
        Write(buffer, e.ModelCalls);
        Write(buffer, e.ApiErrorStatus);
        Write(buffer, e.IsApiError);
        Write(buffer, e.ApiErrorClass);
        Write(buffer, e.ApiErrorTimeZoneId);
        Write(buffer, e.Model);
        // Queue operations already have durable v1 keys, including the operation's own time.
        // A title can have neither time nor id. Chaining distinguishes even adjacent equal
        // records and stays stable when the runner renumbers the same ordered history.
        if (previous is { } anchor && e.Kind is not
            (TranscriptKinds.QueueEnqueue or TranscriptKinds.QueueDequeue or TranscriptKinds.QueueRemove))
        {
            Write(buffer, anchor.Kind);
            Write(buffer, anchor.Uuid);
            Write(buffer, anchor.Hash);
        }
        return Convert.ToHexStringLower(SHA256.HashData(buffer.GetBuffer().AsSpan(0, (int)buffer.Length)));
    }

    private static void Write(Stream buffer, string? value)
    {
        if (value is null)
        {
            buffer.WriteByte(0);
            return;
        }

        buffer.WriteByte(1);
        var bytes = Encoding.UTF8.GetBytes(value);
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);
        buffer.Write(length);
        buffer.Write(bytes);
    }

    private static void WriteTimestamp(Stream buffer, DateTimeOffset? timestamp)
    {
        if (timestamp is not { } value)
        {
            buffer.WriteByte(0);
            return;
        }

        buffer.WriteByte(1);
        Span<byte> encoded = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(encoded, SessionGeneration.Normalize(value.UtcDateTime).Ticks);
        buffer.Write(encoded);
    }

    private static void Write(Stream buffer, bool? value)
    {
        if (value is not { } present)
        {
            buffer.WriteByte(0);
            return;
        }

        buffer.WriteByte(1);
        buffer.WriteByte(present ? (byte)1 : (byte)0);
    }

    private static void Write(Stream buffer, int? value)
    {
        if (value is not { } present)
        {
            buffer.WriteByte(0);
            return;
        }

        buffer.WriteByte(1);
        Span<byte> encoded = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(encoded, present);
        buffer.Write(encoded);
    }
}
