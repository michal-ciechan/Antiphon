namespace Antiphon.Messaging.Client;

/// <summary>Settings for a consumer talking to an Antiphon messaging bridge over Kafka.</summary>
public sealed class AntiphonMessagingOptions
{
    public const string SectionName = "AntiphonMessaging";

    /// <summary>
    /// GitHub #184: false creates no Kafka producer or consumer. The registered producer then refuses every send, and the
    /// consumer yields nothing until it is cancelled, so a host without a broker logs nothing about one. Defaults to true.
    /// </summary>
    public bool Enabled { get; set; } = true;

    public string BootstrapServers { get; set; } = "localhost:19092";
    public string InboundTopic { get; set; } = "channels.inbound";
    public string OutboundTopic { get; set; } = "channels.outbound";

    /// <summary>
    /// Additive operational topic for inbound-unconsumed events (CARD-0245 S2). Not a
    /// synthetic ChannelMessage on <see cref="InboundTopic"/>.
    /// </summary>
    public string InboundUnconsumedTopic { get; set; } = "channels.ops.inbound-unconsumed";

    /// <summary>Consumer group for this app's inbound consumption. MUST be distinct from the bridge's own
    /// group (and any other consumer) so each gets its own copy of the inbound stream.</summary>
    public string ConsumerGroup { get; set; } = "antiphon-consumer";

    /// <summary>
    /// Maximum Kafka message size in bytes, producer and consumer side. 20 MB — the bus-wide cap
    /// (attachments travel inline as base64), matched by the topics' <c>max.message.bytes</c> on the
    /// broker. Anything larger must be rejected before produce, not raised here.
    /// </summary>
    public int MaxMessageBytes { get; set; } = MaxMessageBytesDefault;

    public const int MaxMessageBytesDefault = 20 * 1024 * 1024;
}
