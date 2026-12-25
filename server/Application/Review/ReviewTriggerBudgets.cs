using System.Globalization;
using Antiphon.Server.Application.Core;

namespace Antiphon.Server.Application.Review;

internal static class ReviewTriggerBudgets
{
    internal const string ByRounds = "rounds";
    internal const string BySpend = "spend";

    internal static bool HasBudget(ReviewTriggerScope scope) =>
        scope is ReviewTriggerScope.Org or ReviewTriggerScope.Team or ReviewTriggerScope.Repo;

    /// <summary>
    /// The budget scopes of a decision: the repo's org and the repo (always, so their counters are kept), and every contributing
    /// org, team or repo rule. A scope set by several rules takes the strictest of each limit.
    /// </summary>
    internal static IReadOnlyList<ReviewTriggerBudget> For(ReviewTriggerOutcome outcome, string id, string repo)
    {
        var origins = new[]
        {
            new ReviewRuleOrigin(ReviewTriggerScope.Org, ReviewTriggerSnapshot.Owner(repo).ToLowerInvariant(), "default"),
            new ReviewRuleOrigin(ReviewTriggerScope.Repo, id, "default", DisplayName: repo),
        };
        return origins.Select(origin => (Origin: origin, Settings: (ReviewTriggerRuleSettings?)null))
            .Concat(outcome.Contributions.Where(rule => HasBudget(rule.Origin.Scope))
                .Select(rule => (rule.Origin, Settings: (ReviewTriggerRuleSettings?)rule.Settings)))
            .GroupBy(entry => (Scope: entry.Origin.Scope.ToString(), entry.Origin.Key))
            .Select(group =>
            {
                var settings = group.Select(entry => entry.Settings).OfType<ReviewTriggerRuleSettings>().ToArray();
                var origin = group.OrderBy(entry => entry.Settings?.MaxRunsPerDay ?? int.MaxValue)
                    .ThenBy(entry => entry.Settings?.MaxRunsPerDay is null).ThenBy(entry => entry.Origin.Source == "default").First().Origin;
                return new ReviewTriggerBudget(group.Key.Scope, group.Key.Key, settings.Min(rule => rule.MaxRunsPerDay), origin)
                {
                    RoundLimit = settings.Min(rule => rule.MaxRoundsPerDay),
                    UsdLimit = settings.Min(rule => rule.MaxUsdPerDay),
                };
            })
            .OrderBy(budget => budget.Scope, StringComparer.Ordinal).ThenBy(budget => budget.Key, StringComparer.Ordinal)
            .ToArray();
    }

    internal static ReviewTriggerOutcome Reached(ReviewTriggerOutcome outcome, ReviewTriggerBudget budget) =>
        outcome with
        {
            Result = ReviewTriggerResult.Ignore,
            Reason = Why(budget),
            DecidingRule = budget.Origin,
            BudgetReached = true,
            Budget = budget,
        };

    /// <summary>GitHub #273: an automatic round past a budget: the push updates the tracked run, and a command starts the round.</summary>
    internal static ReviewTriggerOutcome RoundReached(ReviewTriggerOutcome outcome, ReviewTriggerBudget budget) =>
        outcome with
        {
            Result = ReviewTriggerResult.UpdateRun,
            Reason = Why(budget) + "; new commits update the tracked run, and a review command starts the round",
            DecidingRule = budget.Origin,
            BudgetReached = true,
            Budget = budget,
        };

    private static string Why(ReviewTriggerBudget budget)
    {
        var scope = $"{budget.Scope.ToLowerInvariant()} {budget.Origin.DisplayName ?? budget.Key}";
        return budget.ReachedBy switch
        {
            BySpend => $"Daily spend budget for {scope} reached (${Usd(budget.Spent)} of ${Usd(budget.UsdLimit)})",
            ByRounds => $"Daily round budget for {scope} reached ({budget.RoundLimit} {(budget.RoundLimit == 1 ? "round" : "rounds")})",
            _ => $"Daily review budget for {scope} reached",
        };

        static string Usd(decimal? value) => (value ?? 0m).ToString("0.00", CultureInfo.InvariantCulture);
    }
}
