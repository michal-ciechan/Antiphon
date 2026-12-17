namespace Antiphon.Server.Application.Settings;

/// <summary>GitHub #100: event sources that trigger reviews besides polling (<c>Review:Triggers</c>).</summary>
public sealed class ReviewTriggerSettings
{
    public const string SectionName = "Review:Triggers";

    public ReviewKafkaTriggerSettings Kafka { get; set; } = new();

    /// <summary>
    /// GitHub #322: review runs refreshed at once on the trigger workers (an event's refreshes leave the Kafka consumer, which moves
    /// on); at least 1.
    /// </summary>
    public int RefreshConcurrency { get; set; } = 4;

    /// <summary>GitHub #322: at most this many of them against one code host; 0 leaves only <see cref="RefreshConcurrency"/>.</summary>
    public int RefreshConcurrencyPerHost { get; set; }

    /// <summary>GitHub #322: tries per refresh (backing off 5 s, then 30 s, ...) before it counts as failed; at least 1.</summary>
    public int RefreshAttempts { get; set; } = 3;

    /// <summary>GitHub #322: the trigger status and the runs page strip warn once a refresh has waited this long.</summary>
    public int RefreshBacklogWarnSeconds { get; set; } = 300;
}

/// <summary>
/// GitHub #100: GitHub (or GHES) webhook events read from a Kafka topic, so Antiphon needs no public endpoint and holds no
/// webhook secret. Credentials come through config keys, never inline.
/// </summary>
public sealed class ReviewKafkaTriggerSettings
{
    public bool Enabled { get; set; }
    public int MissGraceSeconds { get; set; } = 300;
    public int FallbackCoalescingSeconds { get; set; } = 60;
    public string BootstrapServers { get; set; } = "";
    public string Topic { get; set; } = "";
    public string GroupId { get; set; } = "antiphon-review";

    /// <summary>Plaintext, Ssl, SaslPlaintext or SaslSsl.</summary>
    public string SecurityProtocol { get; set; } = "Plaintext";

    /// <summary>Plain, ScramSha256, ScramSha512 or Gssapi.</summary>
    public string? SaslMechanism { get; set; }

    /// <summary>The configuration key that holds the SASL user name (never the value itself).</summary>
    public string? SaslUsernameConfigKey { get; set; }

    /// <summary>The configuration key that holds the SASL secret.</summary>
    public string? SaslSecretConfigKey { get; set; }

    public string? SslCaLocation { get; set; }

    /// <summary>Earliest or Latest, for a group with no committed offset.</summary>
    public string AutoOffsetReset { get; set; } = "Latest";

    /// <summary>The largest message fetched, in bytes; a push with many commits can be a few hundred KB.</summary>
    public int MaxMessageBytes { get; set; } = 16 * 1024 * 1024;

    public ReviewKafkaEnvelopeSettings Envelope { get; set; } = new();

    /// <summary>While the consumer is healthy, polling runs this often as a slow reconciliation pass.</summary>
    public int PollingWhenHealthySeconds { get; set; } = 3600;

    /// <summary>Past this lag (age of the newest consumed message while messages are waiting), polling returns to its interval.</summary>
    public int MaxLagSecondsBeforePollingFallback { get; set; } = 300;
}

/// <summary>
/// Where an event's parts are in a message. A location is <c>field:&lt;json path&gt;</c> (dot-separated, in the value),
/// <c>header:&lt;name&gt;</c>, <c>key</c>, <c>value</c> (the whole value) or <c>none</c>.
/// </summary>
public sealed class ReviewKafkaEnvelopeSettings
{
    /// <summary>Raw (the value is the webhook body) or Wrapped (the value carries the type and payload as fields).</summary>
    public string Kind { get; set; } = "Raw";

    public string EventType { get; set; } = "header:X-GitHub-Event";
    public string Payload { get; set; } = "value";
    public string DeliveryId { get; set; } = "header:X-GitHub-Delivery";
    public string Redacted { get; set; } = "none";
}
