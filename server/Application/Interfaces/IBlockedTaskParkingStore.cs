using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

public interface IBlockedTaskParkingStore
{
    public const string UnloadedEpisodeReason = "park_episode_changed";

    bool HasPendingChanges { get; }
    Task<AgentTask?> ReadTaskAsync(Guid id, CancellationToken ct);
    Task<AgentTaskPark?> ReadParkAsync(Guid id, CancellationToken ct);
    Task<AgentTaskPark?> ReadEpisodeAsync(Guid taskId, int attempt, Guid blockEventId, CancellationToken ct);
    Task<AgentTaskEvent?> ReadLatestBlockAsync(Guid taskId, CancellationToken ct);
    Task<AgentSession?> ReadSessionAsync(Guid? id, CancellationToken ct);
    Task<long?> ReadTranscriptFloorAsync(Guid sessionId, CancellationToken ct);
    Task<string?> ReadHandoffDigestAsync(AgentTask task, long? floor, CancellationToken ct);
    Task<IReadOnlyList<Guid>> NextLegacyPageAsync(int pageSize, CancellationToken ct);
    Task<int> TransitionAsync(Guid parkId, long revision, AgentTaskParkState expected, AgentTaskParkState next,
        string reasonCode, DateTime now, DateTime? due, CancellationToken ct);
    void AddPark(AgentTaskPark park);
    Task StampHeldAttemptAsync(Guid parkId, long revision, DateTime? nextAttemptAt, string reasonCode,
        DateTime now, CancellationToken ct);
    Task<int> StampDueHeldAttemptAsync(Guid parkId, long revision, DateTime? next,
        DateTime now, CancellationToken ct);
    Task<int> UpdateCursorAsync(Guid taskId, DateTime now, CancellationToken ct);
    void AddCursor(BlockedTaskParkReclaimCursor cursor);
}
