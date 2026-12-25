namespace Antiphon.Server.Application.Services;

public record ProjectImpactCounts(
    int BoardCount,
    int CardCount,
    int OpenCardCount,
    int RunningSessionCount,
    int AgentCount,
    int WorkflowCount);
