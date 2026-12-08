using System.Text.Json;
using System.Text.Json.Serialization;

namespace Antiphon.Messaging;

/// <summary>
/// A normalized outbound reply. An adapter denormalizes it into the channel's native send call.
/// Provide either <see cref="ReplyHandle"/> (from the inbound message) or <see cref="ConversationId"/>.
/// </summary>
public sealed record ChannelReply
{
    public required string Channel { get; init; }

    /// <summary>
    /// What this reply IS: a final answer (default), an interim progress note while the agent is still
    /// working, or a question the agent needs answered before it can continue. Adapters may render the
    /// kinds differently (e.g. a progress prefix, a question marker); consumers can filter on it.
    /// Serialized as a camelCase string; absent in older payloads deserializes to <see cref="ChannelReplyKind.Answer"/>.
    /// </summary>
    public ChannelReplyKind Kind { get; init; } = ChannelReplyKind.Answer;

    /// <summary>Opaque handle copied from the inbound <see cref="ChannelMessage.ReplyHandle"/>.</summary>
    public string? ReplyHandle { get; init; }

    /// <summary>Target conversation id (alternative to <see cref="ReplyHandle"/>).</summary>
    public string? ConversationId { get; init; }

    /// <summary>If set, sent as a reply to / quote of this channel-native message id.</summary>
    public string? ReplyToMessageId { get; init; }

    public string? Text { get; init; }

    public IReadOnlyList<OutboundAttachment> Attachments { get; init; } = [];

    /// <summary>
    /// Raw channel-specific fields merged into the native send call (e.g. Telegram <c>parse_mode</c>,
    /// <c>disable_notification</c>). Kept raw on purpose so full channel features stay reachable.
    /// </summary>
    public JsonElement? RawOverrides { get; init; }

    /// <summary>
    /// Contract v1.1: the Antiphon ask this reply shows. A gateway that posted a message for the same ask in the same conversation
    /// edits it in place for a newer version (where the channel can), else posts a new one. Omitted from the wire when null.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AskReference? Ask { get; init; }

    /// <summary>
    /// Contract v1.1: the ask's actions, rendered as buttons where the channel can. An empty list on an edit removes the buttons
    /// (the ask is answered). Gateways that do not render actions ignore it: <see cref="Text"/> already lists the commands.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ReplyAction>? Actions { get; init; }

    /// <summary>
    /// Contract v1.1: the channel-native id of an earlier message to edit in place instead of posting a new one. A gateway that
    /// cannot edit (or cannot find it) posts a new message. Omitted from the wire when null.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? EditMessageId { get; init; }
}

/// <summary>See <see cref="ChannelReply.Kind"/>. Order matters for JSON back-compat: Answer is the default.</summary>
[UnknownValue(nameof(Answer))]
public enum ChannelReplyKind
{
    /// <summary>The agent's final output for the message it was answering.</summary>
    Answer,

    /// <summary>An interim "still working" note emitted mid-task — not the final output.</summary>
    Progress,

    /// <summary>The agent is blocked on a question and needs a human reply to continue.</summary>
    Question,
}

public sealed record OutboundAttachment
{
    public required AttachmentKind Kind { get; init; }

    /// <summary>
    /// A channel ref to re-send or a URL the channel can fetch itself. Optional when
    /// <see cref="Content"/> carries the bytes (then this is provenance only, e.g. the origin path).
    /// </summary>
    public string? Source { get; init; }

    /// <summary>
    /// The attachment bytes, carried inline in the message (base64 in JSON). This is how files
    /// travel over Kafka from the producing host to the gateway — the gateway cannot read producer
    /// filesystem paths. Bounded by the bus's max message size (20 MB serialized).
    /// </summary>
    public byte[]? Content { get; init; }

    public string? Name { get; init; }
    public string? Mime { get; init; }
    public string? Caption { get; init; }
}
