namespace Antiphon.Server.Domain.Entities;

public sealed class ReviewTriggerCoverageEntry
{
    public Guid Id { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public required string Kind { get; init; }
    public string? EventType { get; init; }
    public string? Action { get; init; }
    public string? Repo { get; init; }
    public int? Pr { get; init; }
    public required string Reason { get; init; }
    public string? DeliveryId { get; init; }
    // jsonb text, like the other JSON columns: a JsonElement property cannot be written into the compiled model
    // (EF has no code literal for its default), which broke the channel-outbound probe's model bake.
    public required string Details { get; init; }
}
