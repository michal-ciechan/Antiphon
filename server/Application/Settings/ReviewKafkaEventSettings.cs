using Confluent.Kafka;

namespace Antiphon.Server.Application.Settings;

public sealed class ReviewKafkaEventSettings
{
    public const string SectionName = "Review:Events:Kafka";
    public bool Enabled { get; set; }
    public string BootstrapServers { get; set; } = "";
    public string Topic { get; set; } = "";
    public string ClientId { get; set; } = "antiphon-review-events";
    public SecurityProtocol SecurityProtocol { get; set; } = SecurityProtocol.Plaintext;
    public SaslMechanism? SaslMechanism { get; set; }
    public string? SaslUsernameConfigKey { get; set; }
    public string? SaslSecretConfigKey { get; set; }
    public string? SslCaLocation { get; set; }
    public string[] EventTypes { get; set; } = [];
    public string[] Repos { get; set; } = [];
}
