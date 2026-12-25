using Antiphon.Server.Domain.Entities;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>Committed seat-custody reads and revision-fenced mutations.</summary>
public interface ITerminalRunnerSeatReleaseStore
{
    Task<AgentTask?> FindTaskAsync(Guid? id, CancellationToken ct);
    Task<AgentTask> ReadTaskAsync(Guid id, CancellationToken ct);
    Task<AgentSession?> FindSessionAsync(Guid id, CancellationToken ct);
    Task<AgentTaskPark> ReadParkAsync(Guid id, CancellationToken ct);
    Task<AgentTaskPark?> FindParkAsync(Guid id, CancellationToken ct);
    Task<int> CountBlockedAsync(CancellationToken ct);
    Task<AgentTask?> FindLatestTaskAsync(Guid sessionId, CancellationToken ct);
    Task<RunnerSeatRelease> ReadReleaseAsync(Guid releaseId, CancellationToken ct);
    Task<RunnerSeatRelease?> FindReleaseAsync(Guid releaseId, CancellationToken ct);
    Task<RunnerSeatRelease> ReadGenerationAsync(string runnerId, Guid storeId, Guid sessionId, DateTime startedAt, CancellationToken ct);
    Task<RunnerSeatRelease?> FindGenerationAsync(string runnerId, Guid storeId, Guid sessionId, DateTime startedAt, CancellationToken ct);
    Task<int> InsertRowlessAsync(Guid id, string runnerId, Guid sessionId, TerminalSeatObservationRequest request, DateTime now, CancellationToken ct);
    Task<int> InsertAttemptAsync(Guid id, string runnerId, Guid sessionId, TerminalSeatObservationRequest observation, AgentTask task, Guid? settlementEventId, DateTime now, CancellationToken ct);
    Task<bool> HasRowlessOwnerAsync(Guid sessionId, CancellationToken ct);
    Task<List<Guid>> ListAttentionIdsAsync(DateTime since, CancellationToken ct);
    Task<DateTime?> LatestBlockedAtAsync(Guid taskId, CancellationToken ct);
    Task<Guid?> SettlementEventAsync(AgentTask task, CancellationToken ct);
    Task<bool> HasPendingDeliveryAsync(Guid sessionId, CancellationToken ct);
    Task<AgentTaskPark?> FindCurrentParkAsync(AgentTask task, Guid? blockId, CancellationToken ct);
    Task<List<AgentTask>> ReadOtherOwnersAsync(AgentTask task, Guid sessionId, Guid[] agentIds, CancellationToken ct);
    Task<List<Agent>> ReadAgentsAsync(Guid? agentId, string sessionKey, CancellationToken ct);
    Task<List<Agent>> ReadAgentsAsync(Guid? agentId, Guid? standingAgentId, string sessionKey, CancellationToken ct);
    Task<int> ReserveRowlessAsync(RunnerSeatRelease release, TerminalSeatObservation observed, DateTime now, CancellationToken ct);
    Task<int> MarkSendIntentAsync(RunnerSeatRelease release, DateTime updatedAt, CancellationToken ct);
    Task<int> ReserveRetryAsync(RunnerSeatRelease release, Guid actionId, TerminalSeatObservation fresh, DateTime updatedAt, CancellationToken ct);
    Task<int> ConfirmAsync(RunnerSeatRelease release, TerminalSeatReleaseOutcome outcome, DateTime now, CancellationToken ct);
    Task<int> StopSessionAsync(RunnerSeatRelease release, DateTime now, CancellationToken ct);
    Task<int> MarkParkedAsync(RunnerSeatRelease release, DateTime now, CancellationToken ct);
    Task<int> StopParkedAgentAsync(RunnerSeatRelease release, DateTime now, CancellationToken ct);
    Task<int> MarkPendingAsync(RunnerSeatRelease release, string outcome, DateTime updatedAt, CancellationToken ct);
    Task<int> RecordHoldAsync(RunnerSeatRelease expected, string reason, DateTime now, CancellationToken ct);
    Task<int> ReserveAttemptAsync(RunnerSeatRelease expected, AgentTask task, Guid actionId, TerminalSeatObservation observed, DateTime now, CancellationToken ct);
    Task<int> LinkParkAsync(AgentTaskPark park, RunnerSeatRelease expected, DateTime now, CancellationToken ct);
    Task<bool> AmbiguousOwnershipAsync(AgentTask task, CancellationToken ct);
    Task<bool> RequiresPublicationAsync(RunnerSeatRelease release, bool recoveryOnly, CancellationToken ct);
    Task<RunnerSeatRelease?> FindAttemptReleaseAsync(AgentTask task, CancellationToken ct);
}
