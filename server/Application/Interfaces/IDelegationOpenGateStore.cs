using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

public interface IDelegationOpenGateStore
{
    /// <summary>The project's queued, dispatched and working tasks, without specialists. Null is its own bucket.</summary>
    Task<List<TaskPopulationRow>> ReadOpenAsync(Guid? projectId, CancellationToken ct);
    Task<List<OpenGateFinding>> ReadFindingsAsync(IReadOnlyList<Guid> taskIds, CancellationToken ct);
}

public sealed record OpenGateFinding(Guid TaskId, string Detail, WorktreeHealthShape Shape);
