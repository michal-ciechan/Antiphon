namespace Antiphon.Messaging.Service;

public enum OutboundOperationState
{
    Uncertain,
    Admitted,
    Sending,
    Confirmed,
    Rejected,
}

/// <summary>Durable provider dispatch and recovery evidence for one Kafka operation.</summary>
public sealed class GatewayOutboundOperation
{
    public string Id { get; set; } = "";
    public string Channel { get; set; } = "";
    public string? ConversationId { get; set; }
    public string AnsweredMessageIdsJson { get; set; } = "[]";
    public DateTimeOffset StartedAt { get; set; }
    public OutboundOperationState State { get; set; }
    public long AttemptGeneration { get; set; }
    public string? ReplyJson { get; set; }
    public DateTimeOffset? UncertainAt { get; set; }
    public DateTimeOffset? UncertaintyPublishedAt { get; set; }
    public DateTimeOffset? RetryRequestedAt { get; set; }
    public DateTimeOffset? AcceptedAt { get; set; }
    public string? ProviderMessageId { get; set; }
}
