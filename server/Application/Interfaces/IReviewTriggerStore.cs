using Antiphon.Server.Application.Core;

namespace Antiphon.Server.Application.Interfaces;

public interface IReviewTriggerStore
{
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
    Task ObserveRepositoryAsync(ReviewTriggerRepository repository, CancellationToken ct);
    Task SetSelectorEnrollmentAsync(ReviewTriggerRepository repository, CancellationToken ct);
    Task SaveRepoFileAsync(ReviewTriggerRepository repository, ReviewRepoTriggerFile file, CancellationToken ct);
    Task<int> RunsTodayAsync(string scope, string key, DateOnly day, CancellationToken ct);
    // Reserve all matching scopes atomically inside the transaction that creates the run.
    Task<ReviewTriggerBudget?> ReserveRunAsync(IReadOnlyList<ReviewTriggerBudget> scopes, DateOnly day, CancellationToken ct);
    Task SetEnrollmentAsync(ReviewTriggerRepository repository, CancellationToken ct);
    Task<IReadOnlyList<ReviewTriggerDecisionSummary>> DecisionsAsync(ReviewRunScope scope, string? repositoryId,
        int? pr, Guid? runId, int limit, CancellationToken ct);
    Task RecordAsync(ReviewTriggerDecision decision, CancellationToken ct);
    Task FlushSeenAsync(IReadOnlyList<ReviewSeenRepository> rows, DateTimeOffset floor, CancellationToken ct);
    Task<int> PruneAsync(DateTimeOffset floor, CancellationToken ct);
}
