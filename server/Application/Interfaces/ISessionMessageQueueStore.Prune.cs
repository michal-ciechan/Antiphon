using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-2878: what a prune must know of one Pending row, without its text. <c>Attempted</c>: something was typed or may
/// have been. <c>Claimed</c>: another part of Antiphon owns the row, or it is an instruction to this session.
/// <c>OpenTask</c>: a note about a task that has not ended, such as a question that waits for an answer.
/// <c>Land</c>: a landing that was refused, held, waits too long or has a conflict. <c>Notice</c>: a supervision notice.
/// </summary>
public sealed record PruneRow(
    Guid Id, long Sequence, QueuedMessageOrigin Origin, DateTime CreatedAt, DateTime? HoldUntil,
    bool Attempted, bool Claimed, bool OpenTask, bool Land, bool Notice)
{
    /// <summary>How the audit record of a prune of this session begins.</summary>
    public static string RecordKey(Guid sessionId) => $"queue-prune; session={sessionId:D};";
}

public partial interface ISessionMessageQueueStore
{
    /// <summary>Every Pending row of the session in sequence order, in one statement.</summary>
    Task<List<PruneRow>> ListPruneRowsAsync(Guid sessionId, CancellationToken ct);

    /// <summary>Cancels those of <paramref name="ids"/> that are still Pending, never typed and not held, in one statement.</summary>
    Task<int> CancelUntypedAsync(Guid sessionId, IReadOnlyList<Guid> ids, DateTime now, CancellationToken ct);

    Task<AuditRecord?> FindAuditAsync(Guid id, CancellationToken ct);

    /// <summary>Canceled messages after <paramref name="since"/>, oldest first, each with the record of its cancellation.</summary>
    Task<List<CanceledNoteDto>> ListCanceledNotesAsync(Guid sessionId, long since, int take, CancellationToken ct);
}
