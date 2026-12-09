using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2149. A Review round 2 or 3 with a prior Found or Clean verdict resolves
/// <c>shortReview</c> at 60 minutes. An explicit create ceiling still wins.
/// </summary>
[Category("Unit")]
public sealed class ReviewShortModeTests
{
    [Test]
    public void short_round_with_a_prior_verdict_resolves_60_shortReview()
    {
        var task = new AgentTask
        {
            Role = AgentTaskRole.Review,
            Goal = "round: 2 of 3",
        };

        CeilingHoldFacts.Resolve(task, new DelegationSettings(), Prior(StageOutcomeKind.Found));

        task.ResolvedCeilingMinutes.ShouldBe(60);
        task.ResolvedCeilingSource.ShouldBe("shortReview");
    }

    private static StageOutcome Prior(StageOutcomeKind outcome) => new()
    {
        Id = Guid.NewGuid(),
        Stage = OrchestrationStage.Review,
        Outcome = outcome,
        StageTaskId = Guid.NewGuid(),
        CardId = Guid.NewGuid(),
        RecordedAt = new DateTime(2026, 12, 9, 0, 0, 0, DateTimeKind.Utc),
    };
}
