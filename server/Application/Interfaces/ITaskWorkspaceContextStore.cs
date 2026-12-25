using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public interface ITaskWorkspaceContextStore
{
    Task<AgentSession?> ReadSessionAsync(Guid? sessionId, CancellationToken ct);
    Task<bool> HasExecutionOwnerAsync(AgentTask task, CancellationToken ct);
    Task<AgentTask?> ReadTaskAsync(Guid taskId, CancellationToken ct);
    Task<AgentTask> RequireTaskAsync(Guid taskId, CancellationToken ct);
    Task<TaskRefWorkspaceBinding?> ReadBindingAsync(Guid bindingId, CancellationToken ct);
    Task<bool> HasBindingAsync(Guid taskId, CancellationToken ct);
    Task<IReadOnlyList<LegacyWorkspaceOwner>> ReadLegacyOwnersAsync(Guid taskId, string fullRef, CancellationToken ct);
    Task<IReadOnlyList<string>> ReadBindingOwnersAsync(string fullRef, CancellationToken ct);
    void AddBinding(TaskRefWorkspaceBinding binding);
    void DetachBinding(TaskRefWorkspaceBinding binding);
}

public sealed record LegacyWorkspaceOwner(string? RepoPath, string? WorktreeBranch);
