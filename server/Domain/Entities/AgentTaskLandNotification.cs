using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Domain.Entities;

/// <summary>
/// Immutable event payload and durable delivery obligation. Receipt is a complete submitted
/// UserPrompt, or, for a non-legacy Held, Aged, Conflict or Outcome note, a submitted QueuedUserPrompt.
/// An inbox page its recipient acknowledged settles it too (<see cref="CollectedBySessionId"/>).
/// </summary>
public sealed class AgentTaskLandNotification
{
    public Guid Id { get; set; }
    public bool IsLegacy { get; set; }
    public Guid? RequestId { get; set; }
    public Guid TaskId { get; set; }
    public Guid? LandingOperationId { get; set; }
    public Guid SourceEventId { get; set; }
    public LandNotificationKind Kind { get; set; }
    public AgentTaskReplyTo ReplyTo { get; set; }
    public Guid? ParentSessionId { get; set; }
    public string Body { get; set; } = "";
    public string ContentDigest { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public DateTime NextAttemptAt { get; set; }
    public int EnqueueAttempts { get; set; }
    public LandNotificationState State { get; set; }
    public string? LastErrorCode { get; set; }
    public DateTime? LastErrorAt { get; set; }
    public Guid? QueueMessageId { get; set; }
    public DateTime? EnqueuedAt { get; set; }
    public DateTime? ConfirmedAt { get; set; }
    public long? ConfirmingPromptSequence { get; set; }

    /// <summary>
    /// CARD-2955. The session that fetched this note's message as an inbox page and acknowledged the page, which is when
    /// the note was confirmed. A receipt of its own kind: <see cref="ConfirmingPromptSequence"/> stays null, so whoever
    /// asks for proof by transcript does not find it here. Null on every other note.
    /// </summary>
    public Guid? CollectedBySessionId { get; set; }
    public DateTime? WarningAt { get; set; }
    public DateTime? ErrorAt { get; set; }
    public Guid ConcurrencyToken { get; set; } = Guid.NewGuid();

    /// <summary>
    /// CARD-0544 D-9. Immutable per-settlement completion snapshot (raw result, profile, header).
    /// Null on every kind other than <see cref="LandNotificationKind.TaskCompletion"/>.
    /// </summary>
    public string? CompletionSnapshotJson { get; set; }

    /// <summary>
    /// CARD-0544 D-9. The rendering frozen with the first typed attempt (wire text/hash, batch
    /// membership, spill identity). Null until that attempt commits; null on other kinds.
    /// </summary>
    public string? CompletionDeliveryJson { get; set; }
}
