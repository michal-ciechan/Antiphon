using Antiphon.Server.Application.Core;

namespace Antiphon.Server.Application.Interfaces;

public interface IReviewTriggerStore
{
    /// <summary>GitHub #321: a <c>review.triggers.behind</c> or <c>review.triggers.recovered</c> event, when Kafka events are on.</summary>
    Task RecordTriggerHealthAsync(string type, object data, CancellationToken ct);

    Task<IReadOnlyList<ReviewTriggerRepository>> RepositoriesAsync(CancellationToken ct);
    Task<IReadOnlyList<ReviewTriggerRule>> RulesAsync(CancellationToken ct);
    Task<IReadOnlyList<ReviewTrackedPr>> TrackedAsync(DateTimeOffset floor, CancellationToken ct);
    Task<IReadOnlyList<ReviewTriggerRule>> RevisionsAsync(ReviewTriggerScope scope, string key, CancellationToken ct);
    Task<ReviewTriggerRule?> WriteRuleAsync(ReviewTriggerScope scope, string key, ReviewTriggerRuleSettings? settings,
        string actor, DateTimeOffset now, CancellationToken ct);
    Task SetLayerTeamAsync(ReviewTriggerRepository repository, string? team, string actor, CancellationToken ct);
    Task<IReadOnlyList<ReviewTriggerOverride>> OverridesAsync(ReviewTriggerScope scope, string key, CancellationToken ct);
    Task<IReadOnlyList<ReviewTriggerOverride>> ActiveOverridesAsync(string repositoryId, int pr, CancellationToken ct);
    Task<IReadOnlyList<ReviewTriggerOverride>> ChangePrOverrideAsync(string repositoryId, int pr, string field,
        ReviewTriggerOverride? replacement, string actor, DateTimeOffset now, CancellationToken ct);

    /// <summary>
    /// GitHub #297: active pauses whose auto-resume time has come (oldest first, at most <paramref name="max"/>), each with its PR's
    /// latest live run (null when there is none).
    /// </summary>
    Task<IReadOnlyList<ExpiredReviewPause>> ExpiredPausesAsync(DateTimeOffset now, int max, CancellationToken ct);
    Task ObserveRepositoryAsync(ReviewTriggerRepository repository, CancellationToken ct);
    Task SetSelectorEnrollmentAsync(ReviewTriggerRepository repository, CancellationToken ct);
    Task SaveRepoFileAsync(ReviewTriggerRepository repository, ReviewRepoTriggerFile file, CancellationToken ct);
    Task<int> RunsTodayAsync(string scope, string key, DateOnly day, CancellationToken ct);
    // Reserve all matching scopes atomically inside the transaction that creates the run.
    Task<ReviewTriggerBudget?> ReserveRunAsync(IReadOnlyList<ReviewTriggerBudget> scopes, DateOnly day, CancellationToken ct);

    /// <summary>
    /// GitHub #273: reserve an automatic round on an existing run (rounds and spend budgets), inside a transaction. A round is
    /// counted once per run and <paramref name="roundKey"/> (the head, plus the base for a base move), however many events report it.
    /// </summary>
    Task<ReviewTriggerBudget?> ReserveRoundAsync(IReadOnlyList<ReviewTriggerBudget> scopes, DateOnly day, Guid runId, string roundKey,
        DateTimeOffset now, CancellationToken ct);

    /// <summary>GitHub #273: the first budget of <paramref name="scope"/> that is used up today (runs only when <paramref name="run"/>), or null.</summary>
    Task<ReviewTriggerBudget?> BudgetReachedAsync(ReviewTriggerBudget scope, DateOnly day, bool run, CancellationToken ct);

    /// <summary>GitHub #273: automatic rounds started today in a scope.</summary>
    Task<int> RoundsTodayAsync(string scope, string key, DateOnly day, CancellationToken ct);

    /// <summary>
    /// GitHub #273: model cost recorded today (UTC) in a scope. Org and repo spend count every run of the org's or repo's PRs;
    /// team spend counts the runs the trigger started with that team's rule applying (<see cref="LinkRunBudgetsAsync"/>).
    /// </summary>
    Task<decimal> SpentTodayAsync(string scope, string key, DateOnly day, CancellationToken ct);

    /// <summary>GitHub #273: remember which budget scopes a new run was started under, for team spend.</summary>
    Task LinkRunBudgetsAsync(Guid runId, IReadOnlyList<ReviewTriggerBudget> scopes, DateTimeOffset now, CancellationToken ct);
    Task SetEnrollmentAsync(ReviewTriggerRepository repository, CancellationToken ct);
    Task<IReadOnlyList<ReviewTriggerDecisionSummary>> DecisionsAsync(ReviewRunScope scope, string? repositoryId,
        int? pr, Guid? runId, int limit, CancellationToken ct);
    Task<IReadOnlyList<ReviewTriggerDecisionSummary>> ApprovalEventsAsync(ReviewRunScope scope, string repositoryId, int pr, CancellationToken ct);
    Task RecordAsync(ReviewTriggerDecision decision, CancellationToken ct);
    Task FlushSeenAsync(IReadOnlyList<ReviewSeenRepository> rows, DateTimeOffset floor, CancellationToken ct);
    Task<int> PruneAsync(DateTimeOffset floor, CancellationToken ct);
}
