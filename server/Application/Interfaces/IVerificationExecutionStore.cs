using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public interface IVerificationExecutionStore
{
    Task<bool> HasUnresolvedExecutionAsync(Guid taskId, CancellationToken ct);
    void AddExecution(VerificationExecution execution);
    Task<List<VerificationExecution>> ReadAttemptsAsync(Guid sessionId, CancellationToken ct);
    Task<Guid?> FindSourcedTaskAsync(Guid sessionId, CancellationToken ct);
    Task<List<VerificationSnapshotPath>> ReadSnapshotPathsAsync(CancellationToken ct);
    Task<AgentTask> ReadLockedTaskAsync(Guid taskId, CancellationToken ct);
    Task<AgentSession> ReadSessionAsync(Guid sessionId, CancellationToken ct);
}

public sealed record VerificationSnapshotPath(Guid Id, string? WorktreePath);
