using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #228: a compiling stand-in. <see cref="ApplyAsync"/> opens nothing and writes nothing,
/// <see cref="Decide"/> leaves the findings as they are, and <see cref="AwaitingSettlement"/> is false.
/// </summary>
public static class ReviewDisputeSettlement
{
    public const double DismissConfidence = 0.8;

    public static bool AwaitingSettlement(ReviewFinding finding)
    {
        _ = finding;
        return false;
    }

    public static Task<ReviewDisputeApplyResult> ApplyAsync(IReadOnlyList<ReviewFinding> findings, IList<ReviewGate> gates,
        ReviewPolicySettings? policy, DecisionChain? decisions, DateTime now, CancellationToken ct = default)
    {
        _ = (findings, gates, policy, decisions, now, ct);
        return Task.FromResult(new ReviewDisputeApplyResult([], [], []));
    }

    public static ReviewDisputeDecideResult Decide(ReviewGateDecision decision, string actor, IReadOnlyList<ReviewFinding> findings,
        IReadOnlyList<string> keys, DateTime now)
    {
        _ = (decision, actor, findings, keys, now);
        return new ReviewDisputeDecideResult([], [], null);
    }
}

public sealed record ReviewDisputeApplyResult(IReadOnlyList<ReviewGate> Opened, IReadOnlyList<ReviewFindingEvent> Events,
    IReadOnlyList<ReviewLearnSignal> Signals);

/// <summary><see cref="ReviewDisputeDecideResult.RunStatus"/> is null when the decision does not move the run.</summary>
public sealed record ReviewDisputeDecideResult(IReadOnlyList<ReviewFindingEvent> Events, IReadOnlyList<ReviewLearnSignal> Signals,
    ReviewRunStatus? RunStatus);
