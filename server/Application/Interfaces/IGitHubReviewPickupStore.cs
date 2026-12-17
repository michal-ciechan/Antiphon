using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public interface IGitHubReviewPickupStore
{
    Task<bool> InsertAsync(GitHubReviewPickup pickup, CancellationToken ct);
    Task<GitHubReviewPickup?> FindAsync(GitHubReviewPickup key, CancellationToken ct);
    Task<GitHubReviewPickup?> ForTaskAsync(Guid id, CancellationToken ct);
    Task<List<Guid>> AdmittedAsync(CancellationToken ct);
    Task<GitHubReviewPickup?> ForDrainAsync(Guid id, CancellationToken ct);
    Task<AgentTask?> SessionTaskAsync(Guid sessionId, CancellationToken ct);
    Task<SessionQueuedMessage?> BriefAsync(Guid taskId, Guid sessionId, CancellationToken ct);
    Task<AgentTask> TaskAsync(Guid id, CancellationToken ct);
    Task<Card?> LinkedAsync(GitHubReviewPickup key, CancellationToken ct);
    Task<(string Name, string Sha)?> ProductionReleaseAsync(string repository, CancellationToken ct);
    Task<bool> StageAsync(GitHubReviewPickup key, Guid workflow, AgentTask task, DateTime now,
        GitHubReviewPickupSettings limits, CancellationToken ct);
}
