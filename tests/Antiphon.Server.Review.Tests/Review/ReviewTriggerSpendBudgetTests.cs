using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Review;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #273: daily spend and round budgets beside maxRunsPerDay.</summary>
[Category("Unit")]
public sealed class ReviewTriggerSpendBudgetTests
{
    private static readonly ReviewTriggerFacts Bob = new("bob", false, "main", [], "head");

    [Test]
    public void C273_budget_scopes_take_the_strictest_spend_and_round_limit_of_their_rules()
    {
        var org = Rule(ReviewTriggerScope.Org, "acme", new() { MaxUsdPerDay = 40m, MaxRoundsPerDay = 10 });
        var repo = Rule(ReviewTriggerScope.Repo, "widgets", new() { MaxUsdPerDay = 5m });
        var outcome = ReviewTriggerResolver.Decide(true, ReviewTrackedState.None, Bob, ReviewTriggerEvent.Opened, [org, repo]);
        outcome.Result.ShouldBe(ReviewTriggerResult.StartRun);

        var budgets = ReviewTriggerBudgets.For(outcome, "widgets", "acme/widgets");
        budgets.Select(b => (b.Scope, b.Key, b.Limit, b.RoundLimit, b.UsdLimit)).ShouldBe(
        [
            ("Org", "acme", (int?)null, (int?)10, (decimal?)40m),
            ("Repo", "widgets", null, null, 5m),
        ]);
        budgets[1].Origin.ShouldBe(repo.Origin);

        var spend = ReviewTriggerBudgets.Reached(outcome, budgets[1] with { ReachedBy = ReviewTriggerBudgets.BySpend, Spent = 5.25m });
        spend.Result.ShouldBe(ReviewTriggerResult.Ignore);
        spend.Reason.ShouldBe("Daily spend budget for repo widgets reached ($5.25 of $5.00)");
        spend.BudgetReached.ShouldBeTrue();

        var rounds = ReviewTriggerBudgets.RoundReached(outcome, budgets[0] with { ReachedBy = ReviewTriggerBudgets.ByRounds });
        rounds.Result.ShouldBe(ReviewTriggerResult.UpdateRun);
        rounds.Reason.ShouldBe("Daily round budget for org acme reached (10 rounds); new commits update the tracked run, and a review command starts the round");
        rounds.DecidingRule.ShouldBe(org.Origin);
        rounds.BudgetReached.ShouldBeTrue();
    }

    [Test]
    public void C273_the_repo_file_sets_spend_and_round_budgets()
    {
        var file = ReviewTriggerRepoFile.Parse("one", "triggers: { maxUsdPerDay: 12.5, maxRoundsPerDay: 30 }", DateTimeOffset.UnixEpoch, null);
        file.Error.ShouldBeNull();
        file.Triggers!.MaxUsdPerDay.ShouldBe(12.5m);
        file.Triggers.MaxRoundsPerDay.ShouldBe(30);
        ReviewTriggerRepoFile.Parse("two", "triggers: { maxUsdPerDay: -1 }", DateTimeOffset.UnixEpoch, null).Error
            .ShouldNotBeNull().ShouldContain("maxUsdPerDay");
    }

    private static ReviewTriggerRule Rule(ReviewTriggerScope scope, string key, ReviewTriggerRuleSettings settings) =>
        new(Guid.NewGuid(), new(scope, key, "database", 2), settings);
}
