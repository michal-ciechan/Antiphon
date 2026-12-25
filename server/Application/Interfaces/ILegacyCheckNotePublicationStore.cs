using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public interface ILegacyCheckNotePublicationStore
{
    Task<AgentTask?> FindTaskAsync(Guid id, CancellationToken ct);
    Task<AgentSession?> FindSessionAsync(Guid id, CancellationToken ct);
    Task<CheckCompactionRecovery?> FindAwaitingRecoveryAsync(
        Guid recoveryId, Guid seat, Guid interpreterSession, DateTime generation, CancellationToken ct);
    Task<LegacyCheckNotePublication?> FindExecutionAsync(
        Guid checkedTaskId, int attempt, DateTime dispatchedAt, int checkNumber, CancellationToken ct);
    Task<LegacyCheckNotePublication> GetPublicationAsync(Guid id, CancellationToken ct);
    Task<LegacyCheckNotePublication> GetPublicationSnapshotAsync(Guid id, CancellationToken ct);
    Task<LegacyCheckNotePublication?> FindPublicationAsync(Guid id, CancellationToken ct);
    Task<bool> TaskExistsAsync(Guid id, CancellationToken ct);
    Task ReloadTaskAsync(AgentTask task, CancellationToken ct);
    Task ReloadPublicationAsync(LegacyCheckNotePublication publication, CancellationToken ct);
    void AddPublication(LegacyCheckNotePublication publication);
    void AddEvent(AgentTaskEvent taskEvent);
    void AddTask(AgentTask task);
    void AddNotification(AgentTaskLandNotification notification);

    /// <summary>Saves the selection, returning false on a concurrency conflict. Other errors propagate.</summary>
    Task<bool> TrySaveSelectionAsync(CancellationToken ct);
}
