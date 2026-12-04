using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public interface IProviderWaitWarningStore
{
    Task<AgentTask?> LockTaskAsync(Guid taskId, CancellationToken ct);
    Task<AgentSession?> TryShareLockSessionAsync(Guid sessionId, CancellationToken ct);
    Task<List<string>> ReadWarningDetailsAsync(Guid taskId, string prefix, CancellationToken ct);
    Task<long?> ReadLatestPromptAsync(Guid sessionId, CancellationToken ct);
    Task<TranscriptEntry?> ReadLatestUnfinishedCallAsync(Guid sessionId, long? prompt, CancellationToken ct);
    Task<string?> ReadCardLabelAsync(Guid cardId, CancellationToken ct);
    Task<List<SessionQueuedMessage>> ReadRefinementsAsync(Guid sessionId, DateTime dispatchedAt, CancellationToken ct);
    Task<bool> HasReceiptAsync(AgentSession session, SessionQueuedMessage message, int clockToleranceSeconds, CancellationToken ct);
    Task<string?> ReadLastEntryKindAsync(Guid sessionId, CancellationToken ct);
    void AddWarning(AgentTaskEvent warning);
    void AddNotification(AgentTaskLandNotification notification);
    bool HasChanges { get; }
}
