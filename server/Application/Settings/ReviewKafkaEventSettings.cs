using Confluent.Kafka;

namespace Antiphon.Server.Application.Settings;

public sealed class ReviewKafkaEventSettings
{
    public const string SectionName = "Review:Events:Kafka";
    public bool Enabled { get; set; }
    public string BootstrapServers { get; set; } = "";
    public string Topic { get; set; } = "";
    public string Format { get; set; } = "json";
    public Dictionary<string, string> TopicFormats { get; set; } = new(StringComparer.Ordinal);
    public bool UsesMessagePack => IsMessagePack(Format) || TopicFormats.Values.Any(IsMessagePack);

    public bool UsesMessagePackFor(string topic) =>
        IsMessagePack(TopicFormats.GetValueOrDefault(topic, Format));

    public static bool IsValidFormat(string format) =>
        IsMessagePack(format) || string.Equals(format, "json", StringComparison.OrdinalIgnoreCase);

    private static bool IsMessagePack(string format) => string.Equals(format, "msgpack", StringComparison.OrdinalIgnoreCase);
    public Dictionary<string, string> FamilyTopics { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string ClientId { get; set; } = "antiphon-review-events";
    public SecurityProtocol SecurityProtocol { get; set; } = SecurityProtocol.Plaintext;
    public SaslMechanism? SaslMechanism { get; set; }
    public string? SaslUsernameConfigKey { get; set; }
    public string? SaslSecretConfigKey { get; set; }
    public string? SslCaLocation { get; set; }
    public string[] EventTypes { get; set; } = [];
    public string[] Repos { get; set; } = [];
    public bool IncludeBodies { get; set; }
    public int RetentionDays { get; set; } = 30;
    public int MaxPublishAttempts { get; set; } = 20;

    public string TopicFor(string type)
    {
        var family = type.Split('.', 3).ElementAtOrDefault(1);
        return family is not null && FamilyTopics.TryGetValue(family, out var topic) && !string.IsNullOrWhiteSpace(topic)
            ? topic
            : Topic;
    }
}
