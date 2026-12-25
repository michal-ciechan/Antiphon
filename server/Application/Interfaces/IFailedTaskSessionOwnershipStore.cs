using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the two untracked binding reads behind <c>FailedTaskSessionOwnership</c>, on the
/// caller's context.
/// </summary>
public interface IFailedTaskSessionOwnershipStore
{
    /// <summary>Every task bound to one of <paramref name="sessionIds"/>.</summary>
    Task<List<FailedTaskBindingRow>> ListTasksOnSessionsAsync(List<Guid> sessionIds, CancellationToken ct);

    /// <summary>Every task bound to one of <paramref name="agentIds"/>.</summary>
    Task<List<FailedTaskBindingRow>> ListTasksOnAgentsAsync(List<Guid> agentIds, CancellationToken ct);
}

/// <summary>One task's ownership facts: its session binding, status and the stamps that order it.</summary>
public sealed record FailedTaskBindingRow(
    Guid Id,
    Guid? AgentId,
    Guid? SessionId,
    AgentTaskStatus Status,
    DateTime CreatedAt,
    DateTime? DispatchedAt);
