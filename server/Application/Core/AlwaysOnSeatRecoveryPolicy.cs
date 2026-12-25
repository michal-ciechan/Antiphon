using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Core;

/// <summary>GitHub #188: the per-seat outcomes of the "recover AlwaysOn seats" operator action.</summary>
public static class AlwaysOnSeatRecoveryOutcomes
{
    public const string Running = "running";
    public const string Starting = "starting";
    public const string Suspended = "suspended";
    public const string HeldNativeSessionMissing = "held-native-session-missing";
    public const string HeldContinuity = "held-continuity";
    public const string NoPriorSession = "no-prior-session";
    public const string Resumed = "resumed";
    public const string WouldResume = "would-resume";
    public const string Refused = "refused";
    public const string Failed = "failed";
}

/// <summary>What the recovery action does to one seat.</summary>
public enum AlwaysOnSeatAction
{
    /// <summary>Report only.</summary>
    None,

    /// <summary>Hold the seat's conversation as NativeSessionMissing (an attention item), then report it.</summary>
    HoldNativeSessionMissing,

    /// <summary>Start the seat with its prior session id.</summary>
    Resume,
}

/// <summary>The decision for one seat: the outcome to report, why, and the action.</summary>
public sealed record AlwaysOnSeatDecision(string Outcome, string Detail, AlwaysOnSeatAction Action);

/// <summary>
/// GitHub #188: the local recovery script's rules, in the server. A seat that is live, launching, suspended or held for a
/// conversation decision is left alone; a seat whose native history is missing is held (never resumed, never started
/// fresh); every other seat that has a prior conversation is resumed with that session id. A seat with no prior
/// conversation is reported, never fresh-started.
/// </summary>
public static class AlwaysOnSeatRecoveryPolicy
{
    public static AlwaysOnSeatDecision Decide(AlwaysOnSeatSnapshot seat, bool launchOwned)
    {
        ArgumentNullException.ThrowIfNull(seat);
        if (seat.SessionStatus is SessionStatus.Starting or SessionStatus.Running or SessionStatus.Stopping)
            return new(AlwaysOnSeatRecoveryOutcomes.Running, $"Session {Id(seat.PriorSessionId)} is {seat.SessionStatus}; left alone.",
                AlwaysOnSeatAction.None);
        if (launchOwned)
            return new(AlwaysOnSeatRecoveryOutcomes.Starting, $"A launch of session {Id(seat.PriorSessionId)} is already in flight.",
                AlwaysOnSeatAction.None);
        if (seat.Suspended)
            return new(AlwaysOnSeatRecoveryOutcomes.Suspended, "Supervision is suspended by the operator; left alone.", AlwaysOnSeatAction.None);
        if (seat.ContinuityHeldAt is not null && seat.ContinuityReason == StandingContinuityReason.NativeSessionMissing)
            return new(AlwaysOnSeatRecoveryOutcomes.HeldNativeSessionMissing,
                $"Held since {seat.ContinuityHeldAt:u}: {StandingContinuityText.Explain(StandingContinuityReason.NativeSessionMissing)}",
                AlwaysOnSeatAction.None);
        if (seat.ContinuityHeldAt is not null)
            return new(AlwaysOnSeatRecoveryOutcomes.HeldContinuity,
                $"Held since {seat.ContinuityHeldAt:u} ({seat.ContinuityReason}): {StandingContinuityText.Explain(seat.ContinuityReason)} "
                + "Decide on the agent page (resume a selected conversation, retry, or start fresh).",
                AlwaysOnSeatAction.None);
        if (seat.PriorSessionId is null)
            return new(AlwaysOnSeatRecoveryOutcomes.NoPriorSession, "No prior conversation to resume; not started fresh.", AlwaysOnSeatAction.None);
        if (seat.RestartFailureKind == RestartFailureKind.ContinuityUnavailable)
            return new(AlwaysOnSeatRecoveryOutcomes.HeldNativeSessionMissing,
                $"Session {Id(seat.PriorSessionId)}: {StandingContinuityText.Explain(StandingContinuityReason.NativeSessionMissing)}",
                AlwaysOnSeatAction.HoldNativeSessionMissing);
        return new(AlwaysOnSeatRecoveryOutcomes.Resumed, $"Resume session {Id(seat.PriorSessionId)}.", AlwaysOnSeatAction.Resume);
    }

    private static string Id(Guid? id) => id?.ToString("D") ?? "none";
}

/// <summary>Plain operator text for each continuity hold reason (#188: a clear reason on the hold and its attention item).</summary>
public static class StandingContinuityText
{
    public static string Explain(StandingContinuityReason? reason) => reason switch
    {
        StandingContinuityReason.NativeSessionMissing =>
            "the provider's native conversation history for this session is missing, so it cannot be resumed; it is held, not retried or started fresh.",
        StandingContinuityReason.TargetMissing => "the conversation to resume no longer exists.",
        StandingContinuityReason.TargetIncompatible => "the conversation to resume does not fit this agent's current kind or configuration.",
        StandingContinuityReason.OwnershipUnproven => "this agent's ownership of the conversation could not be proven.",
        StandingContinuityReason.RepeatedResumeFailure => "supervised resumes kept ending before healthy uptime.",
        StandingContinuityReason.AutomaticFreshRefused => "the automatic fresh start was refused before it committed.",
        _ => "the conversation needs a decision.",
    };

    /// <summary>The attention headline for a continuity hold.</summary>
    public static string Headline(StandingContinuityReason? reason) => reason == StandingContinuityReason.NativeSessionMissing
        ? "Native conversation history missing: held, not retried"
        : $"Conversation recovery needs a decision: {reason}";
}
