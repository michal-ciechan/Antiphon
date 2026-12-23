using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

public interface IHostLoadCapacityStore
{
    /// <summary>One row per non-retained Dispatched or Working task across all runners and projects.</summary>
    Task<IReadOnlyList<HostLoadCapacityTaskRow>> ListOpenTasksAsync(CancellationToken ct);
}

public sealed record HostLoadCapacityTaskRow(string? RunnerId, Guid? ProjectId, AgentTaskRole Role);
