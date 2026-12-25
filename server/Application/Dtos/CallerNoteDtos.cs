namespace Antiphon.Server.Application.Dtos;

// CARD-2719. A live session collects its own held notes without anything being typed into its
// terminal. Collect leases a page of never-typed Pending rows (HoldUntil, which the flush already
// skips); the caller prints them and then acknowledges them. Nothing new is stored: the rows stay
// SessionQueuedMessage rows and an acknowledged completion note stamps the existing parent-read receipt.

public sealed partial record AgentTaskCreatedDto
{
    /// <summary>
    /// CARD-2719. Why notes to the caller's own session are being withheld right now (for example
    /// <c>Claude dialog observation unavailable: adopted session</c>), or null when they are not or
    /// when the task routes no reply. The task is created either way; the CLI says the report will
    /// not be typed and names the routes that still work.
    /// </summary>
    public string? CallerNotesWithheld { get; init; }
}

/// <summary>POST /api/agent-tasks/caller-notes/collect.</summary>
public sealed record CollectCallerNotesRequest(int? Limit = null);

/// <summary>POST /api/agent-tasks/caller-notes/ack: the ids and the <c>leaseUntil</c> of the collected page they came from.</summary>
public sealed record AcknowledgeCallerNotesRequest(IReadOnlyList<Guid>? Ids, DateTime? LeaseUntil = null);

/// <summary>One held note, oldest first.</summary>
public sealed record CallerNoteDto(
    Guid Id, long Sequence, string Body, DateTime CreatedAt, string Origin, string? NoteHeader, Guid? SourceTaskId);

/// <summary>
/// A leased page of the caller's never-typed Pending notes. <see cref="Remaining"/> counts the
/// session's other Pending notes (the next pages, and notes the queue is still holding or retrying).
/// Until <see cref="LeaseUntil"/> the automatic flush does not type these rows.
/// </summary>
public sealed record CallerNotePageDto(
    Guid SessionId, IReadOnlyList<CallerNoteDto> Notes, int Remaining, string? WithholdReason, DateTime? LeaseUntil);

/// <summary>
/// <see cref="Received"/> were handed out by that page, still untyped, and are now Sent.
/// <see cref="NotTaken"/> are everything else: typed, canceled, re-leased by a later collect, never
/// collectable, or not this session's. Nothing about them changed; the queue still owns them.
/// </summary>
public sealed record CallerNoteAckDto(IReadOnlyList<Guid> Received, IReadOnlyList<Guid> NotTaken);
