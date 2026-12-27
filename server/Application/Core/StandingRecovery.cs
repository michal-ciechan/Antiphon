using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Core;

public sealed record StandingRecoveryCandidate(Agent Agent, AgentSupervisionState? State);

/// <summary>One actionable condition per physical agent. Only generic episodes have an intake key here.</summary>
public sealed record StandingRecovery(
    AttentionKind Kind, DateTime Since, Guid? SessionId, string Guidance, string? AlertKey)
{
    public const string MarkerPrefix = "standing-recovery:";

    public string HoldAlertKey(Guid agentId, string reminder) =>
        $"supervisor:standing-hold:{agentId:N}:{Since.Ticks}:{reminder}";

    public static StandingRecovery? Current(Agent agent, AgentSupervisionState? state, SupervisionSettings? settings = null)
    {
        if (!agent.AlwaysOn || agent.IsPoolDelegate || state?.Suspended == true)
            return null;

        var prefix = $"supervisor:{MarkerPrefix}{agent.Id:N}:";
        if (state?.ContinuityHeldAt is { } held)
        {
            var key = FreshOwns(state) ? null
                : $"{prefix}continuity:{held.Ticks}:{state.ContinuityReason}:{state.ContinuitySessionId:N}";
            return new(AttentionKind.StandingContinuityDecision, held, state.ContinuitySessionId,
                ContinuityGuidance(state), key);
        }

        if (state?.HerdrFailureHeldAt is { } herdr)
        {
            var limit = (settings ?? new SupervisionSettings()).HerdrFailureLimit;
            var cause = state.LastHerdrFailureKind?.ToString() ?? "unknown";
            return new(AttentionKind.HerdrSupervisionHeld, herdr, state.LastHerdrObservedSessionId,
                $"Herdr paused. {state.HerdrConsecutiveFailures} of {limit} attempts failed ({cause}). Repair the failure before Retry and resume.",
                $"{prefix}herdr:{herdr.Ticks}:{cause}:{state.LastHerdrObservedSessionId:N}");
        }

        Guid? session = Guid.TryParse(agent.PersistentSessionId, out var id) ? id : null;
        if (state?.LivenessLatchedAt is { } latched)
            return new(AttentionKind.StandingAgentUnavailable, latched, session,
                "Inspect the old boot hold and verify the session before manual start or attach.",
                $"{prefix}boot:{latched.Ticks}:{session:N}");

        if (agent.Status != AgentStatus.Failed)
            return null;

        var action = state?.NextRestartAt is { } retry
            ? $"Retry scheduled for {retry:yyyy-MM-dd HH:mm:ss} UTC. Check that attempt first."
            : "Inspect Incidents and fix the cause before Start if still down.";
        return new(AttentionKind.StandingAgentUnavailable, agent.UpdatedAt, session, $"Failed, no recorded hold. {action}",
            $"{prefix}failed:{state?.LastHealthyAt?.Ticks.ToString() ?? "initial"}");
    }

    public static bool FreshOwns(AgentSupervisionState state) =>
        state.ContinuityHeldAt != null && (state.ContinuityReason == StandingContinuityReason.AutomaticFreshRefused
            || state.AutomaticFreshConsumed && state.ContinuityReason == StandingContinuityReason.RepeatedResumeFailure);

    // Keep the complete instruction and agent URL inside the digest's first 199 characters.
    public static string ContinuityGuidance(AgentSupervisionState state)
    {
        var reason = state.ContinuityReason;
        if (state.HerdrFailureHeldAt != null)
            return CombinedGuidance(reason);

        var headline = StandingContinuityText.Headline(reason);
        var action = reason switch
        {
            StandingContinuityReason.NativeSessionMissing => "Restore and verify the original history, then choose Retry after repair.",
            StandingContinuityReason.TargetMissing => "Use Resume previous conversation to select verified history owned by this agent.",
            StandingContinuityReason.TargetIncompatible => "Compare runner, agent kind and working directory with the original; repair, then retry.",
            StandingContinuityReason.OwnershipUnproven => "Verify ownership before selecting a previous conversation.",
            StandingContinuityReason.RepeatedResumeFailure => "Inspect Incidents, repair the repeated failure and retry after repair.",
            StandingContinuityReason.AutomaticFreshRefused => "Inspect outstanding work and deliveries, fix blockers and review agent recovery.",
            _ => "Inspect the held conversation and verify its history before choosing recovery.",
        };
        if (reason is null || !Enum.IsDefined(reason.Value))
            headline = "Unknown conversation hold";
        return $"{headline}. {action}";
    }

    // The recovery buttons each acknowledge only one hold. A manual Start can acknowledge both.
    private static string CombinedGuidance(StandingContinuityReason? reason)
    {
        const string post = " POST /api/agents/{id}/start ";
        const string retry = post + """{"retryContinuity":true,"resetHerdrFailureHold":true}""";
        const string select = post + """{"resumeSessionId":"<owned-id>","resetHerdrFailureHold":true}""";
        return reason switch
        {
            StandingContinuityReason.NativeSessionMissing => "Native conversation history missing. Fix Herdr. Restore & verify." + retry,
            StandingContinuityReason.TargetMissing => "TargetMissing. Fix Herdr. Select verified history." + select,
            StandingContinuityReason.TargetIncompatible => "TargetIncompatible. Fix Herdr, runner, kind and working directory." + retry,
            StandingContinuityReason.OwnershipUnproven => "OwnershipUnproven. Fix Herdr. Verify history ownership." + select,
            StandingContinuityReason.RepeatedResumeFailure => "RepeatedResumeFailure. Repair Herdr and the repeated failure." + retry,
            StandingContinuityReason.AutomaticFreshRefused => "AutomaticFreshRefused. Fix Herdr. Resolve work and deliveries." + retry,
            _ => "Unknown conversation hold. Fix Herdr. Verify ownership." + select,
        };
    }

    public static string AlertTitle(Agent agent) =>
        $"{ColumnText.Clip(agent.Name.ReplaceLineEndings(" "), 64)} ({agent.Id:D})";

    public static string AlertDetail(Guid agentId, string guidance) => $"{guidance} /agents?agent={agentId:D}";
}
