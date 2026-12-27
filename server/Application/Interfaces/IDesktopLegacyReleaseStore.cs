using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the reads and adds behind <c>DesktopLegacyReleasePolicyService</c>, on the scope's
/// context (the retirement service files and retires on the same context). The run, its candidate rows and the cursors
/// are tracked and saved through the scope's <see cref="IUnitOfWork"/>.
/// </summary>
public interface IDesktopLegacyReleaseStore
{
    /// <summary>Non-preview starts, including interrupted ticks.</summary>
    Task<bool> HasRecentRunAsync(string scope, DateTime after, CancellationToken ct);

    void AddRun(WorktreeResidueRun run);

    void AddRunCandidate(WorktreeResidueRunCandidate row);

    void AddCursor(WorktreeResidueCandidateCursor cursor);

    /// <summary>
    /// Inserts <paramref name="cursor"/>, or returns the row already stored for its candidate key. One insert, no retry.
    /// The caller writes the outcome onto the returned tracked row.
    /// </summary>
    Task<WorktreeResidueCandidateCursor> AddOrLoadCursorAsync(WorktreeResidueCandidateCursor cursor, CancellationToken ct);

    /// <summary>
    /// The Worktree tasks with a path whose current attempt has no Complete retirement, untracked, oldest
    /// <c>CompletedAt</c> first, then id.
    /// </summary>
    Task<List<AgentTask>> ListCandidatesAsync(CancellationToken ct);

    /// <summary>The task and attempt of every active retirement.</summary>
    Task<List<DesktopLegacyReleaseKey>> ListActiveReleasesAsync(CancellationToken ct);

    /// <summary>The cursors whose key is one of <paramref name="keys"/>, tracked.</summary>
    Task<List<WorktreeResidueCandidateCursor>> ListCursorsAsync(string[] keys, CancellationToken ct);

    /// <summary>The task, untracked, or null (a single-row read).</summary>
    Task<AgentTask?> FindTaskAsync(Guid taskId, CancellationToken ct);

    /// <summary>The task, untracked; it must exist.</summary>
    Task<AgentTask> GetTaskAsync(Guid taskId, CancellationToken ct);

    /// <summary>The task attempt's active retirement, tracked, or null (a single-row read).</summary>
    Task<TaskWorktreeRetirement?> FindActiveReleaseAsync(Guid taskId, int attempt, CancellationToken ct);

    /// <summary>The retirement, tracked; it must exist.</summary>
    Task<TaskWorktreeRetirement> GetRetirementAsync(Guid retirementId, CancellationToken ct);

    /// <summary>
    /// The tasks a pending land request lands or adopts its source from (only requests naming <paramref name="taskId"/>
    /// when given).
    /// </summary>
    Task<List<Guid>> ListPendingLandTaskIdsAsync(Guid? taskId, CancellationToken ct);

    /// <summary>The tasks with an unpaid sync debt (only <paramref name="taskId"/> when given).</summary>
    Task<List<Guid>> ListUnpaidSyncDebtTaskIdsAsync(Guid? taskId, CancellationToken ct);

    /// <summary>Every Queued, Dispatched, Working or Blocked task's path and base facts.</summary>
    Task<List<DesktopLegacyOpenTaskRow>> ListOpenTasksAsync(CancellationToken ct);

    /// <summary>The ids of the Created, Starting, Running or Stopping sessions.</summary>
    Task<List<Guid>> ListLiveSessionIdsAsync(CancellationToken ct);

    /// <summary>The distinct tasks with an event on one of <paramref name="liveSessionIds"/> (only <paramref name="taskId"/> when given).</summary>
    Task<List<Guid>> ListLiveSessionTaskIdsAsync(List<Guid> liveSessionIds, Guid? taskId, CancellationToken ct);

    /// <summary>The distinct repositories a system release ran in.</summary>
    Task<List<string>> ListSystemReleaseRepositoriesAsync(CancellationToken ct);

    /// <summary>Every retirement of a task that has a system release in <paramref name="repository"/>.</summary>
    Task<List<DesktopLegacyReleaseState>> ListSystemReleaseStatesAsync(string repository, CancellationToken ct);

    /// <summary>
    /// After a failed row: detaches every changed tracked entity except the run, its candidate rows and the cursors, so
    /// the next row does not replay what the failed unit of work left.
    /// </summary>
    void DetachFailedWork();
}

public sealed record DesktopLegacyReleaseKey(Guid TaskId, int TaskAttempt);

public sealed record DesktopLegacyOpenTaskRow(Guid Id, string? WorktreePath, Guid? ParentTaskId, string? WorktreeBaseRef,
    string? WorktreeBaseRequestedRef, Guid? RequestedWorktreeBaseTaskId,
    Guid? ReviewSubjectTaskId = null, Guid? VerificationSubjectTaskId = null, Guid? FollowUpOfTaskId = null);

public sealed record DesktopLegacyReleaseState(Guid TaskId, WorktreeRetirementState State, DateTime? RetirementCompletedAt);
