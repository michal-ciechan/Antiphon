using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Domain.Entities;

public enum SubscriptionQuotaObservationOutcome
{
    Unavailable,
    Observed,
}

/// <summary>One result per opaque credential binding, generation and UTC half-hour slot.</summary>
public sealed class SubscriptionQuotaObservation
{
    public Guid BindingId { get; init; }
    public long Generation { get; init; }
    public DateTime SlotAt { get; init; }
    public DateTime ObservedAt { get; init; }
    public AgentKind Provider { get; init; }
    public SubscriptionQuotaObservationOutcome Outcome { get; init; }
    public string Bucket { get; init; } = "";
    public int? PrimaryDurationMinutes { get; init; }
    public int? PrimaryRemainingPercent { get; init; }
    public DateTime? PrimaryResetsAt { get; init; }
    public int? SecondaryDurationMinutes { get; init; }
    public int? SecondaryRemainingPercent { get; init; }
    public DateTime? SecondaryResetsAt { get; init; }
}
