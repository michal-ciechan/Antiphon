using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

public sealed class CapacityWaitRegistration
{
    public required string ConsumerKey { get; init; }
    public required CapacityWaitConsumerKind ConsumerKind { get; init; }
    public required AgentKind ExecutionKind { get; init; }
    public AgentKind RequestedKind { get; init; }
    public string? RequestedAlias { get; init; }
    public DateTime BlockedAt { get; init; }
    public Guid? AgentId { get; init; }
    public Guid? SessionId { get; init; }
    public DateTime? SessionStartedAt { get; init; }
    public Guid? TaskId { get; init; }
    public int? TaskAttempt { get; init; }
    public Guid? CardId { get; init; }
    public Guid? HoldId { get; init; }
    public int HoldRevision { get; init; }
    public bool HoldAlreadyCleared { get; init; }
    public ModelAvailabilityClearCause? ClearCause { get; init; }
    public string? RefusalDigest { get; init; }
}
