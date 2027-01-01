using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the reads and writes behind <c>AgentTaskCheckService</c>. Each method keeps the
/// name the service's query captured, so the SQL parameters are unchanged; saves go through the caller's
/// <see cref="IUnitOfWork"/>.
/// </summary>
public interface IAgentTaskCheckStore
{
    /// <summary>The specialist-task port the service's default runner is built over.</summary>
    ISpecialistTaskStore SpecialistTasks { get; }

    /// <summary>The set-based writer the service's default runner is built over.</summary>
    ISetBasedWriter Writer { get; }

    /// <summary>The task, untracked, or null.</summary>
    Task<AgentTask?> FindTaskAsync(Guid taskId, CancellationToken ct);

    /// <summary>The Check request for this task's check number, untracked, or null.</summary>
    Task<SpecialistRequest?> FindCheckRequestAsync(AgentTask task, int checkNumber, CancellationToken ct);

    /// <summary>The agent that owns the request; throws when the request is missing.</summary>
    Task<Guid> GetRequestOwnerAsync(Guid requestId, CancellationToken ct);

    /// <summary>The interpretation run's session id, or null.</summary>
    Task<Guid?> FindRunSessionAsync(Guid runId, CancellationToken ct);

    /// <summary>The compaction recovery awaiting a Check that resumes on the session, or null.</summary>
    Task<Guid?> FindAwaitingRecoveryAsync(Guid interpreterSession, CancellationToken ct);

    /// <summary>Adds the event; the caller saves.</summary>
    void AddEvent(AgentTaskEvent taskEvent);

    /// <summary>
    /// Writes the facts snapshot when the task still matches the claim and its snapshot is still
    /// <paramref name="previous"/>; returns the rows written.
    /// </summary>
    Task<int> TryWriteFactsSnapshotAsync(AgentTask task, string? previous, string snapshot, CancellationToken ct);

    /// <summary>The snapshot on the task while it still matches the claim, or null.</summary>
    Task<string?> ReadFactsSnapshotAsync(AgentTask task, CancellationToken ct);

    /// <summary>The task's status and completion time, or null when the task is gone.</summary>
    Task<AgentTaskCheckSettlementRow?> FindSettlementAsync(Guid taskId, CancellationToken ct);

    /// <summary>
    /// Whether the caller session already has the root task's completion note: a TaskCompletion land
    /// notification, a live Delegation queue row for the root, or the completion stamp on a task of the root.
    /// </summary>
    Task<bool> HasCompletionNoteAsync(Guid parentSessionId, Guid rootTaskId, CancellationToken ct);

    /// <summary>
    /// The settled ones of these tasks whose own caller session already has their root's completion note, by the rule
    /// of <see cref="HasCompletionNoteAsync"/>. One read for all of them.
    /// </summary>
    Task<List<SettledCheckTaskRow>> ListSettledWithCompletionNoteAsync(IReadOnlyCollection<Guid> taskIds, CancellationToken ct);

    /// <summary>The standing Check specialist's owner agent, or null.</summary>
    Task<Guid?> FindCheckOwnerAsync(CancellationToken ct);

    Task<bool> HasEnabledRoutingAsync(Guid ownerId, CancellationToken ct);

    Task<bool> HasQualifiedCandidateAsync(Guid ownerId, CancellationToken ct);

    /// <summary>Blocked Check-role tasks with a non-empty result, tracked.</summary>
    Task<List<AgentTask>> ListBlockedInterpretationsAsync(CancellationToken ct);
}

public sealed record AgentTaskCheckSettlementRow(AgentTaskStatus Status, DateTime? CompletedAt);

/// <summary>A settled task whose caller has the completion note. Untracked.</summary>
public sealed record SettledCheckTaskRow(Guid Id, AgentTaskStatus Status, DateTime? CompletedAt);
