using Antiphon.Server.Application.Interfaces;
using MessagePack;

namespace Antiphon.Review.Events.MessagePack;

public sealed class ReviewEventMessagePack : IReviewEventMessagePack
{
    private static readonly MessagePackSerializerOptions Options =
        MessagePackSerializerOptions.Standard.WithSecurity(MessagePackSecurity.UntrustedData);

    public byte[] Encode(string json) => MessagePackSerializer.ConvertFromJson(json, Options);

    public string Decode(ReadOnlyMemory<byte> payload) => MessagePackSerializer.ConvertToJson(payload, Options);
}
