using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>A fresh, owned context for one boot warning read or write.</summary>
internal interface IBootStallWarningStore : IAsyncDisposable
{
    IUnitOfWork UnitOfWork { get; }
    Task<AgentTask?> LockTaskAsync(Guid taskId, CancellationToken ct);
    Task<BootStallSessionClock?> TryShareLockSessionAsync(Guid sessionId, CancellationToken ct);
    Task<(long? Sequence, DateTime? At)?> ReadAcceptedPromptAsync(Guid sessionId, DateTime clock, CancellationToken ct);
    Task<List<string>> ReadDetailsAsync(Guid taskId, CancellationToken ct);
    void AddWarning(AgentTaskEvent warning);
}

internal sealed record BootStallSessionClock(DateTime StartedAt, DateTime? LaunchResumedAt);
