using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Core;

/// <summary>
/// GitHub #185: who is making or changing a schedule. A person (UI, or the CLI without a token), an orchestrator or delegate
/// with its task token (<see cref="TaskId"/>, or a standing agent's session token with only <see cref="SessionId"/>), or a
/// BYOA key acting for <see cref="Login"/> with <see cref="Scopes"/>.
/// </summary>
/// <param name="IsAdmin">May schedule into anything. A person is an admin as the review engine's operator is (instance scope and
/// a workflow editor), which every person is on an instance without sign-in; a key only when its owner is and it is not
/// limited to some repositories.</param>
/// <param name="AgentId">A token caller's own agent ("self").</param>
/// <param name="AgentOwnerLogin">The owner of a token caller's own agent; null is the instance's own.</param>
/// <param name="MayDelegate">A token caller that may create tasks (an orchestrator); delegates may not.</param>
public sealed record SchedulePrincipal(
    ScheduleCreatorKind Kind,
    string? Login,
    bool IsAdmin,
    Guid? TaskId = null,
    Guid? SessionId = null,
    Guid? AgentId = null,
    string? AgentOwnerLogin = null,
    Guid? ByoaKeyId = null,
    IReadOnlyList<string>? Scopes = null,
    bool MayDelegate = true,
    string? KeyName = null)
{
    /// <summary>The instance operator: internal callers and the tests that predate permissions.</summary>
    public static SchedulePrincipal Operator { get; } = new(ScheduleCreatorKind.Person, null, IsAdmin: true);

    /// <summary>How a refusal names the caller.</summary>
    public string Describe() => Kind switch
    {
        ScheduleCreatorKind.ByoaKey => $"the BYOA key '{KeyName ?? ByoaKeyId?.ToString("D")}' (acting for {Login})",
        ScheduleCreatorKind.Task when TaskId is { } task => $"task {task:D}",
        ScheduleCreatorKind.Task => $"session {SessionId:D}",
        _ => Login is null ? "this caller" : $"'{Login}'",
    };

    /// <summary>How the schedule's creator is shown: "alice", "task 3f2a...", "key 'ci' (alice)".</summary>
    public string CreatedByText() => Kind switch
    {
        ScheduleCreatorKind.ByoaKey => $"key '{KeyName}' ({Login})",
        ScheduleCreatorKind.Task when TaskId is { } task => $"task {task:D}",
        ScheduleCreatorKind.Task => $"session {SessionId:D}",
        _ => Login ?? "operator",
    };
}

/// <summary>
/// GitHub #185: who may schedule into which agent and card. Admins: anything. A person or BYOA key: agents whose
/// <see cref="Agent.OwnerLogin"/> is their login. An orchestrator or delegate (task or session token): its own agent, its own
/// delegates' agents, and agents with the same owner as its own (both unowned counts as the same owner, so on an instance
/// where no agent has an owner every orchestrator keeps today's reach). A card is open when it has no assigned agent or its
/// assigned agent is open. Pure: the caller loads the facts.
/// </summary>
public static class ScheduleAccess
{
    /// <summary>Null when <paramref name="principal"/> may target the agent; otherwise why not.</summary>
    public static string? RefuseAgent(SchedulePrincipal principal, Guid agentId, string agentName, string? agentOwner,
        IReadOnlySet<Guid>? delegateAgents = null)
    {
        if (principal.IsAdmin)
            return null;
        if (principal.Kind == ScheduleCreatorKind.Task)
        {
            if (principal.AgentId == agentId || SameOwner(agentOwner, principal.AgentOwnerLogin)
                || delegateAgents?.Contains(agentId) == true)
                return null;
            return $"{agentName} is not {principal.Describe()}'s own agent, one of its delegates, or an agent of its owner.";
        }

        if (agentOwner is not null && principal.Login is not null && SameOwner(agentOwner, principal.Login))
            return null;
        return $"{agentName} belongs to {(agentOwner is null ? "the instance" : agentOwner)}; {principal.Describe()} may schedule only into its own agents.";
    }

    /// <summary>Null when the card may be scheduled; a card whose assigned agent is closed to the caller is refused.</summary>
    public static string? RefuseCard(SchedulePrincipal principal, string cardIdentifier, Guid? assignedAgentId, string? assignedAgentName,
        string? assignedAgentOwner)
    {
        if (principal.IsAdmin || assignedAgentId is not Guid agentId)
            return null;
        var refusal = RefuseAgent(principal, agentId, assignedAgentName ?? agentId.ToString("D"), assignedAgentOwner);
        return refusal is null ? null : $"{cardIdentifier} is assigned to {assignedAgentName}: {refusal}";
    }

    /// <summary>Whether a schedule of this shape spends on each fire (and so needs a spend-bearing BYOA scope).</summary>
    public static bool Spends(ScheduleKind kind, ScheduleStart start) =>
        kind is ScheduleKind.Delegate or ScheduleKind.ReviewRun
        || kind == ScheduleKind.Card && start is ScheduleStart.Release or ScheduleStart.Spawn;

    /// <summary>Whether the caller made this schedule (it may always see and change its own).</summary>
    public static bool IsCreator(SchedulePrincipal principal, Schedule schedule) => principal.Kind switch
    {
        ScheduleCreatorKind.ByoaKey => principal.ByoaKeyId is { } key && schedule.CreatorByoaKeyId == key
            || principal.Login is not null && schedule.CreatorKind is ScheduleCreatorKind.ByoaKey or ScheduleCreatorKind.Person
            && string.Equals(schedule.CreatorLogin, principal.Login, StringComparison.OrdinalIgnoreCase),
        ScheduleCreatorKind.Task => principal.TaskId is { } task && schedule.CreatorTaskId == task
            || principal.TaskId is null && principal.SessionId is { } session && schedule.CreatorSessionId == session,
        ScheduleCreatorKind.Person => principal.Login is not null
            && string.Equals(schedule.CreatorLogin, principal.Login, StringComparison.OrdinalIgnoreCase),
        _ => false,
    };

    private static bool SameOwner(string? a, string? b) =>
        string.Equals(a?.Trim() ?? "", b?.Trim() ?? "", StringComparison.OrdinalIgnoreCase);
}
