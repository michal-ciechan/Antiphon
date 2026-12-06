using Antiphon.Server.Application.Core;

namespace Antiphon.Server.Application.Review;

internal static class ReviewTriggerBudgets
{
    internal static bool HasBudget(ReviewTriggerScope scope) =>
        scope is ReviewTriggerScope.Org or ReviewTriggerScope.Team or ReviewTriggerScope.Repo;

    internal static IReadOnlyList<ReviewTriggerBudget> For(ReviewTriggerOutcome outcome, string id, string repo)
    {
        var origins = new[]
        {
            new ReviewRuleOrigin(ReviewTriggerScope.Org, ReviewTriggerSnapshot.Owner(repo).ToLowerInvariant(), "default"),
            new ReviewRuleOrigin(ReviewTriggerScope.Repo, id, "default", DisplayName: repo),
        };
        return origins.Select(origin => new ReviewTriggerBudget(origin.Scope.ToString(), origin.Key, null, origin))
            .Concat(outcome.Contributions.Where(rule => HasBudget(rule.Origin.Scope))
                .Select(rule => new ReviewTriggerBudget(rule.Origin.Scope.ToString(), rule.Origin.Key,
                    rule.Settings.MaxRunsPerDay, rule.Origin)))
            .GroupBy(budget => (budget.Scope, budget.Key))
            .Select(group => group.OrderBy(budget => budget.Limit ?? int.MaxValue)
                .ThenBy(budget => budget.Limit is null).ThenBy(budget => budget.Origin.Source == "default").First())
            .OrderBy(budget => budget.Scope, StringComparer.Ordinal).ThenBy(budget => budget.Key, StringComparer.Ordinal)
            .ToArray();
    }

    internal static ReviewTriggerOutcome Reached(ReviewTriggerOutcome outcome, ReviewTriggerBudget budget) =>
        outcome with
        {
            Result = ReviewTriggerResult.Ignore,
            Reason = $"Daily review budget for {budget.Scope.ToLowerInvariant()} {budget.Origin.DisplayName ?? budget.Key} reached",
            DecidingRule = budget.Origin,
            BudgetReached = true,
        };
}
