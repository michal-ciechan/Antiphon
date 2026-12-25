using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Antiphon.Server.Application.Dtos;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-2395 D-2. SHA-256 over the sanitized queue event, not its runner sequence. Each field has a
/// presence byte so null and empty differ. Sequence, Uuid and CreatedAt are not inputs.
/// </summary>
internal static class TranscriptNullUuidIdentityHash
{
    internal const string DomainPrefix = "null-uuid-v1";

    internal static string Compute(SessionRunnerTranscriptEvent e)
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
        return Convert.ToHexString(SHA256.HashData(buffer.ToArray())).ToLowerInvariant();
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
