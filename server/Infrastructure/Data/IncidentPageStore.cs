using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class IncidentPageStore(AppDbContext db) : IIncidentPageStore
{
    public Task<List<Guid>> ListDigestChannelIdsAsync(CancellationToken ct) =>
        db.ChatChannels.AsNoTracking()
            .Where(c => c.DigestEnabled)
            .Select(c => c.Id)
            .ToListAsync(ct);

    public Task<List<AgentIncident>> ListCandidatesAsync(List<AgentIncidentKind> kinds, DateTime cutoff, CancellationToken ct) =>
        db.AgentIncidents
            .Where(i => kinds.Contains(i.Kind)
                && i.Severity == AlertSeverity.Critical
                && i.HumanNotifiedAt == null
                && i.CreatedAt >= cutoff
                && i.AgentId != null
                && i.FailureReason != IIncidentPageStore.ProviderCapacityReason)
            .OrderBy(i => i.CreatedAt)
            .ToListAsync(ct);

    public async Task<List<IncidentPageAgent>> ListAlwaysOnAgentsAsync(List<Guid> agentIds, CancellationToken ct) =>
        (await db.Agents.AsNoTracking()
            .Where(a => agentIds.Contains(a.Id) && a.AlwaysOn)
            .Select(a => new { a.Id, a.Name })
            .ToListAsync(ct))
        .Select(a => new IncidentPageAgent(a.Id, a.Name)).ToList();

    public Task<List<Guid>> ListBoundAgentIdsAsync(List<Guid> agentIds, CancellationToken ct) =>
        db.ChatChannels.AsNoTracking()
            .Where(c => c.AgentId != null && c.Enabled && agentIds.Contains(c.AgentId.Value))
            .Select(c => c.AgentId!.Value)
            .Distinct()
            .ToListAsync(ct);
}
