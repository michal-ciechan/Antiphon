using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Infrastructure.HostLoad;

public sealed class HostLoadCapacityReader(IHostLoadCapacityStore store, HostBudgetService budgets,
    ISessionRunnerDirectory directory, TimeProvider time, DispatchConcurrencySettingsService? concurrency = null,
    HostLoadRunnerKeys? keys = null) : IHostLoadCapacityReader
{
    public async Task<HostLoadCapacityInput> ReadAsync(string runnerId, Guid? projectId, AgentTaskRole? role, CancellationToken ct)
    {
        var fold = keys ?? HostLoadRunnerKeys.Default;
        var canonical = fold.Canonical(runnerId);
        var open = await store.ListOpenTasksAsync(ct);
        var host = await budgets.EffectiveAsync(fold.IsDirect(canonical) ? "local" : canonical, ct);
        var hostOccupied = open.Count(t => fold.Canonical(t.RunnerId ?? "desktop") == canonical);
        // Directory calls for the direct runner stay on the desktop alias.
        var directoryId = fold.IsDirect(canonical) ? "desktop" : canonical;
        var descriptor = await directory.DescribeAsync(directoryId, ct);
        var declared = directory.DeclaredCapacity(directoryId);
        if (declared is null && descriptor is { Available: true, DispatchEligible: true, Stale: false, Capacity: { } described })
            declared = described;
        int? runnerRemaining = null;
        if (declared is int seats)
        {
            var inventory = await directory.GetInventoryAsync(directoryId, ct);
            if (inventory is RunnerInventory.Available available)
                runnerRemaining = Math.Max(0, seats - available.Sessions.Count(s => RunnerSlotService.OccupiesCapacity(s.Status)));
        }
        int? projectRemaining = null, stageRemaining = null;
        if (projectId is { } project && role is { } selected && concurrency is not null)
        {
            var policy = await concurrency.ReadEffectiveAsync(project, ct);
            projectRemaining = Math.Max(0, policy.MaxParallel - open.Count(t => t.ProjectId == project));
            var roleLimit = policy.CombinedParallel(selected);
            stageRemaining = roleLimit is null ? projectRemaining
                : Math.Max(0, roleLimit.Value - open.Count(t => t.ProjectId == project && t.Role == selected));
        }
        return new(time.GetUtcNow(), host.Effective is { } limit ? Math.Max(0, limit - hostOccupied) : null,
            runnerRemaining, projectRemaining, stageRemaining);
    }
}
