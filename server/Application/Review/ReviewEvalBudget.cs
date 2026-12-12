using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review;

/// <summary>GitHub #94: whether the next eval case may be claimed under the suite spend ceiling.</summary>
public static class ReviewEvalBudget
{
    public const string Walk = "Walk";
    public const string Skip = "Skip";

    /// <summary>
    /// Admission for one case. A null ceiling always walks. At or over the ceiling the case is skipped.
    /// <paramref name="concurrent"/> is the pass window and does not change the spend decision.
    /// </summary>
    public static string Admit(decimal spent, decimal? ceiling, int concurrent = 1)
    {
        _ = concurrent;
        if (ceiling is null)
            return Walk;
        return spent >= ceiling.Value ? Skip : Walk;
    }

    /// <summary>Queued and Running have not finished spending. Every other status counts <c>CostUsd</c>.</summary>
    public static bool CountsTowardSpend(ReviewRunStatus status) =>
        status != ReviewRunStatus.Queued && status != ReviewRunStatus.Running;
}
