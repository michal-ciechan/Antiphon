using System.Text;
using System.Text.Json;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>Transcodes the canonical JSON envelope to and from the optional MessagePack wire format.</summary>
public interface IReviewEventMessagePack
{
    byte[] Encode(string json);
    string Decode(ReadOnlyMemory<byte> payload);
}

public static class ReviewEventWire
{
    public const string JsonContentType = "application/json";
    public const string MessagePackContentType = "application/msgpack";

    public static byte[] Encode(string json, IReviewEventMessagePack? messagePack) =>
        messagePack is null ? Encoding.UTF8.GetBytes(json) : messagePack.Encode(json);

    public static JsonDocument Decode(ReadOnlyMemory<byte> payload, string? contentType, IReviewEventMessagePack? messagePack) =>
        contentType switch
        {
            null or JsonContentType => JsonDocument.Parse(payload),
            MessagePackContentType when messagePack is not null => JsonDocument.Parse(messagePack.Decode(payload)),
            _ => throw new NotSupportedException("Unsupported review event content type."),
        };
}
