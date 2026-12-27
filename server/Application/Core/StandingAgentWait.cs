using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Core;

/// <summary>A continuous standing-agent hold, or an execution brief still refused on the live session.</summary>
public sealed record StandingAgentWait(
    Guid TaskId, string Title, Guid? CardId, Guid AgentId, string AgentName,
    Guid? SessionId, DateTime Since,
    AgentSupervisionState? Supervision, Guid? OccupantId, AgentTaskStatus? OccupantStatus,
    Guid? WithholdingSessionId, bool Adopted)
{
    public const string HoldPrefix = "Held: standing agent '";

    public string Describe()
    {
        var agent = $"Standing agent '{AgentName.ReplaceLineEndings(" ")}'";
        var route = $"/api/agents/{AgentId:D}";
        if (WithholdingSessionId is Guid session)
            return Adopted
                ? $"{agent} has an adopted session withholding input. Inspect pending input and verify idle before POST {route}/stop then POST {route}/start {{}}."
                : $"{agent} has withheld input. Inspect GET /api/sessions/{session:D}/messages and clear the input blocker.";
        if (OccupantId is Guid busy)
        {
            var id = busy.ToString("N")[..8];
            var action = OccupantStatus == AgentTaskStatus.Blocked
                ? $"Answer with scripts/antiphon delegate reply {id} \"<answer>\"."
                : $"Wait for settlement. Inspect with scripts/antiphon delegate status {id}.";
            return $"{agent} is busy with task {id} ({OccupantStatus}). {action}";
        }
        if (Supervision?.ContinuityHeldAt != null || Supervision?.HerdrFailureHeldAt != null)
            return $"{agent} {RecoveryAction(AgentId, Supervision)}";
        var status = Supervision?.Suspended == true ? "has supervision suspended"
            : Supervision?.LivenessLatchedAt != null ? "has a boot hold" : "has no live session";
        return $"{agent} {status}. Verify the session before POST {route}/start {{}}.";
    }

    public static string RecoveryAction(Guid id, AgentSupervisionState state)
    {
        var herdr = state.HerdrFailureHeldAt != null;
        var reason = state.ContinuityHeldAt != null ? state.ContinuityReason?.ToString() ?? "continuity hold" : "Herdr hold";
        var option = state.ContinuityHeldAt == null ? "" : state.ContinuityReason switch
        {
            StandingContinuityReason.TargetMissing or StandingContinuityReason.OwnershipUnproven =>
                "\"resumeSessionId\":\"<verified-owned-id>\"",
            StandingContinuityReason.RepeatedResumeFailure or StandingContinuityReason.NativeSessionMissing =>
                "\"fresh\":true",
            _ => "\"retryContinuity\":true",
        };
        if (herdr) option += (option == "" ? "" : ",") + "\"resetHerdrFailureHold\":true";
        return $"held ({reason}). Check work and pending input{(herdr ? " and repair Herdr" : "")} before POST /api/agents/{id:D}/start {{{option}}}.";
    }

    /// <summary>
    /// Create-time warning for a named standing agent already on a continuity, Herdr, or boot hold.
    /// The sentence is <see cref="Describe"/> plus that hold's time. <see cref="AgentSupervisionState.ContinuityEvidence"/> stays out.
    /// </summary>
    public static string? HeldCreateWarning(Agent agent, AgentSupervisionState? state)
    {
        if (agent.IsPoolDelegate || state is null) return null;
        if ((state.ContinuityHeldAt ?? state.HerdrFailureHeldAt ?? state.LivenessLatchedAt) is not DateTime since)
            return null;
        var wait = new StandingAgentWait(
            Guid.Empty, "", null, agent.Id, agent.Name, null, since, state,
            null, null, null, false);
        return wait.Describe()
            + $" Held since {since:O}. Wait, release the hold, or choose a pool agent.";
    }
}
