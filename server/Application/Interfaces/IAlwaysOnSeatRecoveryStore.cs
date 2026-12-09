using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>GitHub #188: the reads the "recover AlwaysOn seats" operator action needs. Implemented in Persistence.</summary>
public interface IAlwaysOnSeatRecoveryStore
{
    /// <summary>
    /// Every AlwaysOn Herdr seat (AlwaysOn, not a pool delegate, backend Herdr) in creation order, with its current
    /// session and supervision state. Detached reads: the action changes state only through Start and the continuity hold.
    /// </summary>
    Task<IReadOnlyList<AlwaysOnSeatSnapshot>> ListHerdrSeatsAsync(CancellationToken ct);
}

/// <summary>One AlwaysOn Herdr seat as the recovery action sees it.</summary>
/// <param name="AgentId">The agent.</param>
/// <param name="Name">The agent's name.</param>
/// <param name="PriorSessionId">The agent's current conversation (its persistent session id), when it has one.</param>
/// <param name="SessionStatus">That session's status, when the row exists.</param>
/// <param name="RestartFailureKind">That session's restart failure classification.</param>
/// <param name="HerdrEvidence">That session's Herdr terminal evidence.</param>
/// <param name="Suspended">The operator suspended supervision.</param>
/// <param name="HerdrFailureHeldAt">The Herdr failure hold, when set.</param>
/// <param name="LastHerdrFailureKind">The last Herdr evidence the hold consumed.</param>
/// <param name="ContinuityHeldAt">The conversation-continuity hold, when set.</param>
/// <param name="ContinuityReason">Why the continuity hold was set.</param>
public sealed record AlwaysOnSeatSnapshot(
    Guid AgentId,
    string Name,
    Guid? PriorSessionId,
    SessionStatus? SessionStatus,
    RestartFailureKind? RestartFailureKind,
    HerdrSupervisionFailureKind? HerdrEvidence,
    bool Suspended,
    DateTime? HerdrFailureHeldAt,
    HerdrSupervisionFailureKind? LastHerdrFailureKind,
    DateTime? ContinuityHeldAt,
    StandingContinuityReason? ContinuityReason);
