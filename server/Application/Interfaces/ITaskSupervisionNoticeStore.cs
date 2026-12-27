using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public enum StandingWaitStatus { Ended, Deferred, Current }

/// <summary>
/// CARD-1729 Phase 9, round (d): the persistence behind <c>TaskSupervisionNoticeService</c>. It extends the writer's
/// store because recovery writes the missing failure notices itself. Reads are untracked unless they say tracked;
/// <see cref="IUnitOfWork.SaveAsync"/> commits the tracked notices and <see cref="IUnitOfWork.Discard"/> forgets them.
/// </summary>
public interface ITaskSupervisionNoticeStore : ITaskSupervisionNoticeWriterStore
{
    /// <summary>
    /// Notices due for delivery (Pending at or past their next attempt) or for report discovery (an open failure
    /// watch whose scan is due), optionally for one task, in due order, at most <paramref name="take"/>.
    /// </summary>
    Task<List<TaskSupervisionNotice>> ListDueAsync(Guid? taskId, DateTime now, int take, CancellationToken ct);

    /// <summary>Failed tasks with a Failed event and no failure-delegate notice, optionally one task, by id.</summary>
    Task<List<AgentTask>> ListFailedWithoutNoticeAsync(Guid? taskId, int take, CancellationToken ct);

    /// <summary>The task's newest Failed event. Throws when it has none.</summary>
    Task<AgentTaskEvent> LatestFailedEventAsync(Guid taskId, CancellationToken ct);

    /// <summary>The notices this unit of work tracks (the context's local view: staged and loaded).</summary>
    IReadOnlyList<TaskSupervisionNotice> TrackedNotices();

    /// <summary>The notice, tracked. Throws when it is missing.</summary>
    Task<TaskSupervisionNotice> LoadTrackedAsync(Guid id, CancellationToken ct);

    Task<AgentTask?> FindTaskAsync(Guid id, CancellationToken ct);

    Task<StandingWaitStatus> ReadStandingWaitAsync(Guid agentId, Guid taskId, CancellationToken ct) =>
        throw new NotSupportedException();

    /// <summary>Move a pending standing notice to the next generation of its original caller and refresh the tracked row.</summary>
    Task<bool> RebindStandingRecipientAsync(TaskSupervisionNotice notice, DateTime startedAt, long floor, CancellationToken ct) =>
        throw new NotSupportedException();

    /// <summary>The queued message created for this supervision notice, or null.</summary>
    Task<SessionQueuedMessage?> FindNoticeMessageAsync(Guid noticeId, CancellationToken ct);

    /// <summary>
    /// The recipient's user prompts after <paramref name="floor"/> created at or after <paramref name="since"/>, in
    /// sequence order, at most <paramref name="take"/>.
    /// </summary>
    Task<List<TranscriptEntry>> ListPromptsAsync(Guid? recipientSessionId, long floor, DateTime since, int take,
        CancellationToken ct);

    Task<bool> SessionExistsAsync(Guid? sessionId, CancellationToken ct);

    /// <summary>Whether this session row still carries the accepted generation.</summary>
    Task<bool> SessionGenerationCurrentAsync(Guid sessionId, DateTime generation, CancellationToken ct);

    /// <summary>
    /// Whether a task created after <paramref name="createdAt"/> (other than <paramref name="taskId"/>) runs in the
    /// session, or belongs to <paramref name="agentId"/> when it is set.
    /// </summary>
    Task<bool> HasNewerTaskAsync(Guid taskId, DateTime createdAt, Guid sessionId, Guid? agentId, CancellationToken ct);
}
