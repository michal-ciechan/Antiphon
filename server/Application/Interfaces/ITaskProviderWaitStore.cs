using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>CARD-1729 Phase 9, round (d): the reads behind <c>TaskProviderWaitReader</c>'s binding. Both are untracked.</summary>
public interface ITaskProviderWaitStore
{
    Task<AgentTask?> FindTaskAsync(Guid taskId, CancellationToken ct);

    Task<AgentSession?> FindSessionAsync(Guid sessionId, CancellationToken ct);
}
