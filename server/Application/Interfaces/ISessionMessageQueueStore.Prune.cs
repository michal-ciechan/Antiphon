using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-2878: what a prune must know of one Pending row, without its text. <c>Attempted</c>: something was typed or may
/// have been. <c>Claimed</c>: another part of Antiphon owns the row, or it is an instruction to this session.
/// <c>OpenTask</c>: a note about a task that has not ended, such as a question that waits for an answer.
/// <c>Land</c>: what a note from the land outbox says. <c>Notice</c>: a supervision notice. <c>Instructions</c>: standing
/// instructions that changed, which the session is told only once.
/// <c>SourceTaskId</c> is the task a note reports; <c>FirstWithheldAt</c> is when it could not be typed for the first time.
/// </summary>
public sealed record PruneRow(
    Guid Id, long Sequence, QueuedMessageOrigin Origin, DateTime CreatedAt, DateTime? HoldUntil,
    bool Attempted, bool Claimed, bool OpenTask, PruneLand Land, bool Notice, bool Instructions,
    Guid? SourceTaskId, DateTime? FirstWithheldAt)
{
    /// <summary>How the line begins that stands for the notes folded at a restart. It is typed, and is itself never folded.</summary>
    public const string FoldLinePrefix = "[older notes] ";

    /// <summary>How the audit record of a prune of this session begins.</summary>
    public static string RecordKey(Guid sessionId) => $"queue-prune; session={sessionId:D};";
}

/// <summary>Not about a landing; a landing that is over; one that was refused or left work to do; one whose request still waits.</summary>
public enum PruneLand { None, Over, Failed, Open }

public partial interface ISessionMessageQueueStore
{
    /// <summary>Every Pending row of the session in sequence order, in one statement.</summary>
    Task<List<PruneRow>> ListPruneRowsAsync(Guid sessionId, CancellationToken ct);

    /// <summary>Cancels those of <paramref name="ids"/> that are still Pending, never typed and not held, in one statement.</summary>
    Task<int> CancelUntypedAsync(Guid sessionId, IReadOnlyList<Guid> ids, DateTime now, CancellationToken ct);

    /// <summary>
    /// Locks the session's row and returns its <c>StartedAt</c>, without tracking the session. A flush that detached a tracked
    /// session would lose its queue rows with it, and type them again.
    /// </summary>
    Task<SessionStart?> LockSessionGenerationAsync(Guid sessionId, CancellationToken ct);

    Task<AuditRecord?> FindAuditAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// Canceled messages after <paramref name="since"/>, oldest first, each with the record of its cancellation. With
    /// <paramref name="unread"/> only those that report a task of <see cref="ListUnreadTasksAsync"/>.
    /// </summary>
    Task<List<CanceledNoteDto>> ListCanceledNotesAsync(Guid sessionId, long since, int take, bool unread, DateTime now, CancellationToken ct);

    /// <summary>Those of <paramref name="taskIds"/> that ended and whose result their caller has not read, newest first.</summary>
    Task<List<Guid>> ListUnreadTasksAsync(IReadOnlyList<Guid> taskIds, DateTime now, CancellationToken ct);

    /// <summary>When the supervisor last found that the session gets no messages, before <paramref name="before"/>.</summary>
    Task<DateTime?> LastDeafAlertAsync(Guid sessionId, Guid? agentId, DateTime before, CancellationToken ct);
}

/// <summary>The generation a session runs in, when its conversation began, and whose it is.</summary>
public sealed record SessionStart(DateTime StartedAt, DateTime CreatedAt, Guid? StandingAgentId);
