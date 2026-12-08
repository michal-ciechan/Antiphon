using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Antiphon.Messaging;

/// <summary>
/// Contract v1.1 (GitHub #183): the optional HMAC-SHA256 a gateway puts on an inbound message (<see cref="VerifiedSender.Signature"/>)
/// with a secret it shares with Antiphon. The signed text is the fields Antiphon acts on, one per line: <c>v1.1</c>, channel,
/// conversation id, channel message id, provider user id, workspace, gateway id, the action's ask id, version, action id and reason,
/// and the text. Missing fields are empty lines. A delivery receipt (phase 4) adds the lines <c>receipt</c>, its ask id, version and
/// channel message id.
/// </summary>
public static class ChannelSignature
{
    /// <summary>The text that is signed.</summary>
    public static string Canonical(ChannelMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var sender = message.Sender;
        var action = message.Action;
        var canonical = string.Join('\n',
            "v1.1",
            message.Channel,
            message.Conversation.Id,
            message.ChannelMessageId,
            sender?.ProviderUserId ?? "",
            sender?.Workspace ?? "",
            sender?.GatewayId ?? "",
            action?.AskId ?? "",
            action?.Version?.ToString(CultureInfo.InvariantCulture) ?? "",
            action?.ActionId ?? "",
            action?.Reason ?? "",
            message.Text ?? "");
        // Phase 4: a delivery receipt's fields are signed too, after the v1.1 lines, so a message without one signs as before.
        return message.Receipt is { } receipt
            ? string.Join('\n', canonical, "receipt", receipt.AskId, receipt.Version?.ToString(CultureInfo.InvariantCulture) ?? "", receipt.ChannelMessageId)
            : canonical;
    }

    /// <summary>The signature of <paramref name="message"/> under <paramref name="secret"/>, lowercase hex.</summary>
    public static string Compute(ChannelMessage message, string secret)
    {
        ArgumentException.ThrowIfNullOrEmpty(secret);
        var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(Canonical(message)));
        return Convert.ToHexStringLower(mac);
    }

    /// <summary>Whether the message carries a signature that matches under <paramref name="secret"/> (constant time).</summary>
    public static bool Verify(ChannelMessage message, string secret)
    {
        if (message.Sender?.Signature is not { Length: > 0 } given || string.IsNullOrEmpty(secret))
            return false;
        var expected = Encoding.ASCII.GetBytes(Compute(message, secret));
        var actual = Encoding.ASCII.GetBytes(given.Trim().ToLowerInvariant());
        return CryptographicOperations.FixedTimeEquals(expected, actual);
    }

    /// <summary>
    /// What a gateway's ingress does before producing: fills <see cref="ChannelMessage.Sender"/> from the author when the adapter did
    /// not, stamps <paramref name="gatewayId"/>, and signs with <paramref name="secret"/> when one is set. No gateway id leaves the
    /// message as it is (a v1 gateway).
    /// </summary>
    public static ChannelMessage Stamp(ChannelMessage message, string? gatewayId, string? secret)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (string.IsNullOrWhiteSpace(gatewayId))
            return message;
        var sender = (message.Sender ?? new VerifiedSender
        {
            ProviderUserId = message.Author.Id,
            DisplayName = message.Author.DisplayName ?? message.Author.Username,
        }) with { GatewayId = gatewayId.Trim(), Signature = null };
        var stamped = message with { Sender = sender };
        return string.IsNullOrEmpty(secret)
            ? stamped
            : stamped with { Sender = sender with { Signature = Compute(stamped, secret) } };
    }
}
