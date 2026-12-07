using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

public interface IHostStatsAntiphonCounters
{
    Task<IReadOnlyDictionary<string, HostStatsAntiphonDto>> ReadAsync(CancellationToken ct);
}

/// <summary>
/// Antiphon's own per-host counters for the host stats projection. CARD-1729 Phase 9: each read resolves
/// <see cref="IHostStatsCountersStore"/> from its own scope; <see cref="HostStatsTaskRow"/> moved to Core beside it.
/// </summary>
public sealed class HostStatsAntiphonCounters(IServiceScopeFactory scopes) : IHostStatsAntiphonCounters
{
    public async Task<IReadOnlyDictionary<string, HostStatsAntiphonDto>> ReadAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IHostStatsCountersStore>();
        // One materialization over the small open-task set. Never load cards or session history.
        var rows = await store.ListOpenTaskRowsAsync(ct);
        return Group(rows);
    }

    public static IReadOnlyDictionary<string, HostStatsAntiphonDto> Group(IEnumerable<HostStatsTaskRow> rows) =>
        rows.GroupBy(r => string.IsNullOrWhiteSpace(r.RunnerId) ? "desktop" : r.RunnerId!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g =>
            {
                var active = g.Where(r => r.Status is AgentTaskStatus.Dispatched or AgentTaskStatus.Working).ToArray();
                return new HostStatsAntiphonDto(active.Length,
                    active.GroupBy(r => r.Role.ToString()).ToDictionary(x => x.Key, x => x.Count()),
                    active.GroupBy(r => r.AgentKind.ToString()).ToDictionary(x => x.Key, x => x.Count()),
                    g.Count(r => r.Status == AgentTaskStatus.Queued),
                    g.Count(r => r.CapacityWaitRetained),
                    g.Count(r => r.HasLand), null, null, null)
                { PendingLaunches = active.Count(r => r.AgentSessionId == null), PendingMirrors = active.Count(r => r.PendingMirror) };
            }, StringComparer.Ordinal);
}
