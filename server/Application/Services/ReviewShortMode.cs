using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-2149. A Review whose goal declares round 2 or 3, and whose card already has a prior
/// Review verdict of Found or Clean, takes the short ceiling. Round 1, round 4, a missing or
/// other verdict, and every other role stay on the role ceiling.
/// </summary>
internal static class ReviewShortMode
{
    internal static bool Applies(AgentTaskRole role, string? goal, StageOutcome? prior) =>
        role == AgentTaskRole.Review
        && ReviewRoundGuard.DeclaredRound(goal ?? "") is 2 or 3
        && prior is
        {
            Stage: OrchestrationStage.Review,
            StageTaskId: not null,
            Outcome: StageOutcomeKind.Found or StageOutcomeKind.Clean,
        };
}
