namespace Antiphon.Server.Application.Dtos;

/// <summary>
/// GitHub #188: <c>POST /api/operator/always-on/recover</c>. <paramref name="DryRun"/> reports what would be done and
/// changes nothing. <paramref name="ResetHerdrFailureHold"/> (default true) acknowledges a Herdr failure hold on each seat
/// it resumes, as the manual per-seat Start with <c>resetHerdrFailureHold:true</c> did.
/// </summary>
public sealed record AlwaysOnRecoveryRequest(bool DryRun = false, bool ResetHerdrFailureHold = true);

/// <summary>What the recovery action did for one seat.</summary>
/// <param name="AgentId">The agent.</param>
/// <param name="AgentName">The agent's name.</param>
/// <param name="PriorSessionId">The conversation it resumed (or would resume), when the seat has one.</param>
/// <param name="Outcome">
/// One of <c>running</c>, <c>starting</c>, <c>suspended</c>, <c>held-native-session-missing</c>, <c>held-continuity</c>,
/// <c>no-prior-session</c>, <c>resumed</c>, <c>would-resume</c>, <c>refused</c> or <c>failed</c>
/// (<c>AlwaysOnSeatRecoveryOutcomes</c>).
/// </param>
/// <param name="Detail">Why, in operator words.</param>
public sealed record AlwaysOnSeatRecoveryDto(Guid AgentId, string AgentName, Guid? PriorSessionId, string Outcome, string Detail);

/// <summary>The recovery action's report: one row per AlwaysOn Herdr seat, in creation order.</summary>
public sealed record AlwaysOnRecoveryReportDto(DateTime At, bool DryRun, IReadOnlyList<AlwaysOnSeatRecoveryDto> Seats);
