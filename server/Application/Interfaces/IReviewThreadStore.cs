using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the review-thread, agent and session persistence behind <c>ReviewThreadService</c>.
/// Tracked threads are saved through the scope's <see cref="IUnitOfWork"/>.
/// </summary>
public interface IReviewThreadStore
{
    /// <summary>The agent's threads (optionally one path's) with their comments, newest update first, untracked.</summary>
    Task<List<ReviewThread>> ListThreadsAsync(Guid agentId, string? path, CancellationToken ct);

    /// <summary>The thread with its comments, untracked; null when it is gone.</summary>
    Task<ReviewThread?> ReadThreadAsync(Guid threadId, CancellationToken ct);

    /// <summary>The thread, tracked; null when it is gone.</summary>
    Task<ReviewThread?> FindThreadAsync(Guid threadId, CancellationToken ct);

    /// <summary>The thread with its comments, tracked; null when it is gone.</summary>
    Task<ReviewThread?> FindThreadWithCommentsAsync(Guid threadId, CancellationToken ct);

    /// <summary>Stages a new thread (and its comments) for the next save.</summary>
    void AddThread(ReviewThread thread);

    /// <summary>Reloads a tracked thread's columns from the database.</summary>
    Task ReloadAsync(ReviewThread thread, CancellationToken ct);

    /// <summary>The agent row, untracked; null when it is gone.</summary>
    Task<Agent?> ReadAgentAsync(Guid agentId, CancellationToken ct);

    /// <summary>Whether the session exists and is Running.</summary>
    Task<bool> IsSessionRunningAsync(Guid sessionId, CancellationToken ct);
}
