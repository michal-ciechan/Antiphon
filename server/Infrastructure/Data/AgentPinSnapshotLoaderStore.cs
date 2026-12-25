using Antiphon.Server.Application.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class AgentPinSnapshotLoaderStore(AppDbContext db) : IAgentPinSnapshotLoaderStore
{
    public async Task<List<AgentPinSnapshotRow>> ListSnapshotRowsAsync(
        IReadOnlyCollection<Guid> agentIds, CancellationToken ct)
    {
        var rows = await (
            from agent in db.Agents.AsNoTracking()
            where agentIds.Contains(agent.Id) && !agent.IsPoolDelegate
            join state in db.AgentPinnedInstructionStates.AsNoTracking() on agent.Id equals state.AgentId into states
            from state in states.DefaultIfEmpty()
            join pin in db.AgentPinnedInstructions.AsNoTracking().Where(p => p.RevokedAt == null)
                on agent.Id equals pin.AgentId into pins
            from pin in pins.DefaultIfEmpty()
            select new { agent.Id, Revision = (int?)state.Revision, Hash = state.ContentHash, Pin = pin })
            .ToListAsync(ct);
        return rows.Select(r => new AgentPinSnapshotRow(r.Id, r.Revision, r.Hash, r.Pin)).ToList();
    }
}
