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
    Task SetEnrollmentAsync(ReviewTriggerRepository repository, CancellationToken ct);
    Task<IReadOnlyList<ReviewTriggerDecisionSummary>> DecisionsAsync(ReviewRunScope scope, string? repositoryId,
        int? pr, Guid? runId, int limit, CancellationToken ct);
    Task RecordAsync(ReviewTriggerDecision decision, CancellationToken ct);
    Task FlushSeenAsync(IReadOnlyList<ReviewSeenRepository> rows, DateTimeOffset floor, CancellationToken ct);
    Task<int> PruneAsync(DateTimeOffset floor, CancellationToken ct);
}
