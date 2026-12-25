using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

public sealed record SubscriptionUsageSnapshot(
    AgentKind Provider,
    string SubscriptionKey,
    string? PlanLabel,
    double RemainingPercent,
    DateTime? ResetsAt,
    DateTime ObservedAt,
    TimeSpan Age);
