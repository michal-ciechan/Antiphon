using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

public interface IOutputDistillationStore
{
    Task<AgentTask?> FindSourceAsync(Guid id, CancellationToken ct);
    Task<DistillationRunState?> FindRunStateAsync(Guid id, CancellationToken ct);
    Task<OutputDistillationRecord?> FindLatestAsync(Guid taskId, CancellationToken ct);
    Task<List<OutputDistillationRecord>> ListAsync(
        DateTime? sinceUtc, DistillationOutcome? outcome, DistillationFeedback? feedback, int? take, CancellationToken ct);
    Task<Dictionary<Guid, AgentTask>> FindTasksAsync(IReadOnlyList<Guid> ids, CancellationToken ct);
    Task<Guid?> ReleaseHoldAsync(Guid messageId, CancellationToken ct);
    void AddRecord(OutputDistillationRecord record);
    void AddEvent(AgentTaskEvent taskEvent);
}

public sealed record DistillationRunState(AgentTaskStatus Status, DateTime? DispatchedAt, string? FailureReason);
