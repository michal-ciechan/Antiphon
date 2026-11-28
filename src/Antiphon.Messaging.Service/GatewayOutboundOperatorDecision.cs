namespace Antiphon.Messaging.Service;

internal sealed class GatewayOutboundOperatorDecision
{
    public Guid Id { get; set; }
    public string OperationId { get; set; } = "";
    public string Decision { get; set; } = "";
    public long? AttemptGeneration { get; set; }
    public string Actor { get; set; } = "";
    public string Reason { get; set; } = "";
    public DateTimeOffset RecordedAt { get; set; }
    public string? ProviderMessageId { get; set; }
}
