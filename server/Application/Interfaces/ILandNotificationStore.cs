using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>Tracked note reloads, queue snapshots and committed transcript receipts for land reconciliation.</summary>
public interface ILandNotificationStore
{
    Task<AgentTaskLandNotification> LoadNoteAsync(Guid id, CancellationToken ct);
    Task<ReceiptPrompt?> FindReceiptAsync(Guid session, AgentTaskLandNotification note, SessionQueuedMessage row,
        string expected, int tolerance, CancellationToken ct);
    Task<LandSessionScan?> SessionScanByIdAsync(Guid id, CancellationToken ct);
    Task<SessionStatus> SessionStatusByIdAsync(Guid id, CancellationToken ct);
    Task<DateTime> SessionStartedAtByIdAsync(Guid id, CancellationToken ct);
    Task<DateTime?> SessionStartedAtOrDefaultByIdAsync(Guid id, CancellationToken ct);
    /// <summary>The session with only its id and its two folders. Untracked.</summary>
    Task<AgentSession?> SessionFolderByIdAsync(Guid id, CancellationToken ct);
    Task<CurrentTaskEnd?> CurrentEndAsync(Guid notificationId, CancellationToken ct);
    Task<Guid?> StandingSuccessorAsync(Guid sessionId, CancellationToken ct);
    /// <summary>True when both sessions are conversations of one standing agent.</summary>
    Task<bool> SameStandingAgentAsync(Guid first, Guid second, CancellationToken ct);
    Task<Guid> RootTaskIdByIdAsync(Guid id, CancellationToken ct);
    Task<SessionQueuedMessage?> MessageBySourceNotificationAsync(Guid id, CancellationToken ct);
    Task<SessionQueuedMessage> MessageByIdAsync(Guid id, CancellationToken ct);
    Task<SessionQueuedMessage?> MessageOrDefaultByIdAsync(Guid id, CancellationToken ct);
    Task<List<SpillNoteMember>> ListSpillMembersAsync(Guid session, string wire, CancellationToken ct);
    Task StampCompletionAsync(Guid taskId, string digest, DateTime at, CancellationToken ct);
    Task<AgentTaskStatus?> TaskStatusAsync(Guid taskId, CancellationToken ct);
    Task<bool?> RequestPendingAsync(Guid requestId, CancellationToken ct);
}

public sealed record CurrentTaskEnd
{
    public required Guid NotificationId { get; init; }
    public required Guid RootTaskId { get; init; }
    public string? FailureReason { get; init; }
}

public sealed record SpillNoteMember(SessionQueuedMessage Row, AgentTaskLandNotification? Note);

public sealed record LandSessionScan(SessionStatus Status, DateTime StartedAt);

public readonly record struct ReceiptPrompt(long Sequence, string Text);
