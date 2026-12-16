using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #291: when a new head starts the next round. A round that never started (still queued with only its intake done when
/// the head moved again) reviewed nothing, so the new head is reviewed as that same round: the round counter does not advance.
/// A round whose intake failed is not still queued: it ran and failed, so a push after it is the next round (GH-62 S4 applies
/// the next round's workflow revision then). The bot-only round budget counts only rounds that reached the route step, so a
/// queued round never spends it either.
/// </summary>
internal static class ReviewRounds
{
    /// <summary>Whether any iteration of <paramref name="round"/> ran a step after its intake, or its intake failed.</summary>
    public static bool Started(ReviewRun run, int round)
    {
        var iterations = run.Iterations.Where(i => i.Round == round).Select(i => i.Iteration).ToHashSet();
        return run.Nodes.Any(n => iterations.Contains(n.Iteration) && (n.NodeId == ReviewIntake.NodeId
            ? n.Status is ReviewNodeStatus.Failed or ReviewNodeStatus.FailedContinued
            : n.Status is not (ReviewNodeStatus.Pending or ReviewNodeStatus.Skipped)));
    }

    /// <summary>The round the next iteration belongs to when <paramref name="advance"/> asks for a new one.</summary>
    public static (int Round, string? Note) Next(ReviewRun run, bool advance)
    {
        if (!advance)
            return (run.Round, null);
        if (Started(run, run.Round))
            return (run.Round + 1, null);
        return (run.Round, $"round {run.Round} was still queued and reviewed nothing, so this head is reviewed as round {run.Round}");
    }
}
