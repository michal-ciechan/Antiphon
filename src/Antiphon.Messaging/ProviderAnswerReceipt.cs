using System.Text.Json.Serialization;

namespace Antiphon.Messaging;

/// <summary>Gateway provider acceptance or an operational notice on the provider receipt feed.</summary>
public sealed record ProviderAnswerReceipt
{
    public required string Channel { get; init; }
    public required string ConversationId { get; init; }
    public required string ChannelMessageId { get; init; }
    public required DateTimeOffset AnsweredAt { get; init; }

    /// <summary>Set for a send with an unknown outcome. Such notices carry an empty ChannelMessageId.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? UncertainOperationId { get; init; }

    public static string Topic(string outboundTopic) => outboundTopic + ".provider-acceptances";
}
