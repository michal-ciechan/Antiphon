using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public interface ISeatOccupancyStore
{
    Task<int> CountLocalActiveAsync(CancellationToken ct);
    Task<List<SeatDesktopSession>> ListLiveSessionsAsync(string hostId, CancellationToken ct);
    Task<int> CountPendingLaunchesAsync(string hostId, CancellationToken ct);
    Task<int> CountDispatchedWorkingAsync(string hostId, CancellationToken ct);
    Task<Dictionary<Guid, SeatDesktopRow>> LoadDesktopAsync(Guid[] sessionIds, CancellationToken ct);
    void AddSample(HostOccupancySample sample);
}

public readonly record struct SeatDesktopSession(Guid Id, DateTime StartedAt);
