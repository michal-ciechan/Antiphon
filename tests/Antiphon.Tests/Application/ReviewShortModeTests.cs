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

    [Test]
    public void shipped_review_timeout_stays_240_and_short_timeout_is_60()
    {
        var settings = new DelegationSettings();
        settings.RolePolicy["Review"].TimeoutMinutes.ShouldBe(240);
        settings.RolePolicy["Review"].ShortTimeoutMinutes.ShouldBe(60);
        settings.RolePolicy["Code"].TimeoutMinutes.ShouldBe(240);
        settings.RolePolicy["Code"].ShortTimeoutMinutes.ShouldBe(0);
        settings.DefaultTimeoutMinutes.ShouldBe(240);
    }

    [Test]
    public void short_mode_matches_only_review_rounds_2_and_3_with_a_prior_verdict()
    {
        ReviewShortMode.Applies(AgentTaskRole.Review, "round: 2 of 3", Prior(StageOutcomeKind.Found)).ShouldBeTrue();
        ReviewShortMode.Applies(AgentTaskRole.Review, "round: 3 of 3", Prior(StageOutcomeKind.Clean)).ShouldBeTrue();
        ReviewShortMode.Applies(AgentTaskRole.Review, "REVIEW ROUND 2 OF 3", Prior(StageOutcomeKind.Found)).ShouldBeTrue();
        ReviewShortMode.Applies(AgentTaskRole.Review, "round: 1 of 3", Prior(StageOutcomeKind.Found)).ShouldBeFalse();
        ReviewShortMode.Applies(AgentTaskRole.Review, "round: 2 of 3", null).ShouldBeFalse();
        ReviewShortMode.Applies(AgentTaskRole.Review, "round: 2 of 3", Prior(StageOutcomeKind.Unreported)).ShouldBeFalse();
        ReviewShortMode.Applies(AgentTaskRole.Review, "round: 4 of 3", Prior(StageOutcomeKind.Found)).ShouldBeFalse();
        ReviewShortMode.Applies(AgentTaskRole.Code, "round: 2 of 3", Prior(StageOutcomeKind.Found)).ShouldBeFalse();
        ReviewShortMode.Applies(AgentTaskRole.Review, "Review the change.", Prior(StageOutcomeKind.Found)).ShouldBeFalse();
    }

    [Test]
    public void explicit_create_ceiling_wins_on_a_short_round()
    {
        var task = new AgentTask { Role = AgentTaskRole.Review, Goal = "round: 2 of 3" };
        CeilingHoldFacts.BindRequested(task, 90, "operator override");

        CeilingHoldFacts.Resolve(task, new DelegationSettings(), Prior(StageOutcomeKind.Found));

        task.ResolvedCeilingMinutes.ShouldBe(90);
        task.ResolvedCeilingSource.ShouldBe("requested");
    }

    [Test]
    public void missing_prior_or_round_1_stays_on_role_policy()
    {
        Resolves("round: 2 of 3", null, 240, "rolePolicy");
        Resolves("round: 1 of 3", Prior(StageOutcomeKind.Found), 240, "rolePolicy");
    }

    [Test]
    public void short_timeout_of_zero_falls_back_to_the_role_ceiling()
    {
        var settings = new DelegationSettings();
        settings.RolePolicy["Review"].ShortTimeoutMinutes = 0;
        Resolves("round: 2 of 3", Prior(StageOutcomeKind.Found), 240, "rolePolicy", settings);
    }

    private static void Resolves(string goal, StageOutcome? prior, int minutes, string source, DelegationSettings? settings = null)
    {
        var task = new AgentTask { Role = AgentTaskRole.Review, Goal = goal };
        CeilingHoldFacts.Resolve(task, settings ?? new DelegationSettings(), prior);
        task.ResolvedCeilingMinutes.ShouldBe(minutes);
        task.ResolvedCeilingSource.ShouldBe(source);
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
