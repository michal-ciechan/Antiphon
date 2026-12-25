using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the reads and the staged parent notice behind <c>LateFailedReportForwarder</c>. It
/// shares the supervision recovery's unit of work, which owns the tracked failure notice.
/// </summary>
public interface ILateFailedReportStore
{
    /// <summary>
    /// When the failure's session generation (<paramref name="sessionId"/> started at <paramref name="startedAt"/>)
    /// ended Stopped or Failed, its end time; otherwise null.
    /// </summary>
    Task<DateTime?> FindEndedAtAsync(Guid? sessionId, DateTime? startedAt, CancellationToken ct);

    /// <summary>The failed session's highest stored transcript sequence, or null when it has none.</summary>
    Task<long?> MaxSessionSequenceAsync(Guid? sessionId, CancellationToken ct);

    /// <summary>The parent session's highest stored transcript sequence, or null when it has none.</summary>
    Task<long?> MaxParentSequenceAsync(Guid parentSessionId, CancellationToken ct);

    /// <summary>Whether a LateFailedParent notice already exists for this task, attempt and source event.</summary>
    Task<bool> LateParentNoticeExistsAsync(Guid taskId, int attempt, Guid sourceEventId, CancellationToken ct);

    /// <summary>
    /// Up to sixteen other tasks created after <paramref name="dispatchedAt"/> that may supersede
    /// <paramref name="task"/> (same card and role, a follow-up, or the same worktree branch), by creation time then id.
    /// </summary>
    Task<List<Guid>> ListNewerTaskIdsAsync(AgentTask task, DateTime? dispatchedAt, CancellationToken ct);

    /// <summary>The card's board id, or null.</summary>
    Task<Guid?> FindBoardIdAsync(Guid cardId, CancellationToken ct);

    /// <summary>The API call id of the session's transcript row at <paramref name="sequence"/> (exactly one row).</summary>
    Task<string?> FindApiCallIdAsync(Guid? sessionId, long sequence, CancellationToken ct);

    /// <summary>
    /// The non-null assistant text rows after <paramref name="promptSequence"/>: of <paramref name="apiCallId"/> when it
    /// is set, otherwise below <paramref name="end"/>; below <paramref name="before"/> when given; by sequence, at most
    /// 257 (untracked).
    /// </summary>
    Task<List<TranscriptEntry>> ListReportRowsAsync(Guid? sessionId, long promptSequence, string? apiCallId, long end,
        long? before, CancellationToken ct);

    /// <summary>Stages a supervision notice for the next save.</summary>
    void AddNotice(TaskSupervisionNotice notice);
}
