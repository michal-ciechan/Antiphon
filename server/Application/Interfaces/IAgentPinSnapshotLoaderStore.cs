using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// One named agent's pin state joined to one of its active pins: <see cref="Revision"/> and <see cref="Hash"/> are
/// null when the agent has no state row, <see cref="Pin"/> is null when it has no active pin.
/// </summary>
public sealed record AgentPinSnapshotRow(Guid Id, int? Revision, string? Hash, AgentPinnedInstruction? Pin);

/// <summary>
/// CARD-1729 Phase 9, round (d): the single-statement read behind <c>AgentPinSnapshotLoader</c>.
/// </summary>
public interface IAgentPinSnapshotLoaderStore
{
    /// <summary>
    /// The non-pool agents among <paramref name="agentIds"/>, each left-joined to its pin state and its unrevoked
    /// pins, untracked, in one SQL statement.
    /// </summary>
    Task<List<AgentPinSnapshotRow>> ListSnapshotRowsAsync(IReadOnlyCollection<Guid> agentIds, CancellationToken ct);
}
