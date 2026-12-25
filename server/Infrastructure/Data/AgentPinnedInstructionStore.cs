using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class AgentPinnedInstructionStore(AppDbContext db) : IAgentPinnedInstructionStore
{
    public Task<Agent> GetAgentAsync(Guid agentId, CancellationToken ct) =>
        db.Agents.SingleAsync(a => a.Id == agentId, ct);

    public Task<Agent> ReadAgentAsync(Guid agentId, CancellationToken ct) =>
        db.Agents.AsNoTracking().SingleAsync(a => a.Id == agentId, ct);

    public Task<Agent?> FindAgentAsync(Guid agentId, CancellationToken ct) =>
        db.Agents.SingleOrDefaultAsync(a => a.Id == agentId, ct);

    public Task<List<AgentPinnedInstruction>> ActivePinsAsync(Guid agentId, CancellationToken ct) =>
        db.AgentPinnedInstructions
            .Where(p => p.AgentId == agentId && p.RevokedAt == null)
            .OrderBy(p => p.CreatedAt)
            .ThenBy(p => p.Id)
            .ToListAsync(ct);

    public Task<List<AgentPinnedInstruction>> OtherActivePinsAsync(Guid agentId, Guid pinId, CancellationToken ct) =>
        db.AgentPinnedInstructions
            .Where(p => p.AgentId == agentId && p.RevokedAt == null && p.Id != pinId)
            .OrderBy(p => p.CreatedAt)
            .ThenBy(p => p.Id)
            .ToListAsync(ct);

    public Task<AgentPinnedInstruction?> FindPinAsync(Guid agentId, Guid pinId, CancellationToken ct) =>
        db.AgentPinnedInstructions
            .SingleOrDefaultAsync(p => p.Id == pinId && p.AgentId == agentId, ct);

    public Task<AgentPinnedInstruction?> LatestRevokedSourceAsync(Guid agentId, string sourceNamespace, string? sourceKey, CancellationToken ct) =>
        db.AgentPinnedInstructions
            .Where(p => p.AgentId == agentId
                && p.SourceNamespace == sourceNamespace
                && p.SourceKey == sourceKey
                && p.RevokedAt != null)
            .OrderByDescending(p => p.RevokedAt)
            .FirstOrDefaultAsync(ct);

    public Task<AgentPinnedInstructionState?> ReadStateAsync(Guid agentId, CancellationToken ct) =>
        db.AgentPinnedInstructionStates.AsNoTracking()
            .SingleOrDefaultAsync(s => s.AgentId == agentId, ct);

    public Task<AgentPinnedInstructionState?> FindStateAsync(Guid agentId, CancellationToken ct) =>
        db.AgentPinnedInstructionStates
            .SingleOrDefaultAsync(s => s.AgentId == agentId, ct);

    public Task<AgentPinProjection?> FindProjectionAsync(Guid projectionId, CancellationToken ct) =>
        db.AgentPinProjections
            .SingleOrDefaultAsync(p => p.Id == projectionId, ct);

    public Task<List<AgentPinProjection>> FindProjectionsAsync(Guid agentId, CancellationToken ct) =>
        db.AgentPinProjections
            .Where(p => p.AgentId == agentId)
            .ToListAsync(ct);

    public Task<AgentPinOperation?> FindOperationAsync(Guid agentId, Guid requestId, CancellationToken ct) =>
        db.AgentPinOperations.AsNoTracking()
            .SingleOrDefaultAsync(o => o.AgentId == agentId && o.RequestId == requestId, ct);

    public Task<AgentPinReconciliation?> ReadReconciliationAsync(Guid agentId, CancellationToken ct) =>
        db.AgentPinReconciliations.AsNoTracking()
            .SingleOrDefaultAsync(r => r.AgentId == agentId, ct);

    public Task<List<AgentPinProjection>> ReadProjectionsAsync(Guid agentId, CancellationToken ct) =>
        db.AgentPinProjections.AsNoTracking()
            .Where(p => p.AgentId == agentId)
            .OrderBy(p => p.CreatedAt)
            .ToListAsync(ct);

    public Task<int> PendingCleanupCountAsync(Guid agentId, CancellationToken ct) =>
        db.AgentPinCleanupRecords.AsNoTracking()
            .CountAsync(c => c.OriginalAgentId == agentId && c.Status == PinCleanupStatus.Pending, ct);

    public Task<AgentSession?> ReadSessionAsync(Guid sid, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .SingleOrDefaultAsync(s => s.Id == sid, ct);

    public Task<AgentPinnedInstructionState?> LockStateAsync(Guid agentId, CancellationToken ct) =>
        db.AgentPinnedInstructionStates
            .FromSqlInterpolated($"SELECT * FROM \"AgentPinnedInstructionStates\" WHERE \"AgentId\" = {agentId} FOR UPDATE")
            .SingleOrDefaultAsync(ct);

    public Task<AgentPinReconciliation?> FindReconciliationAsync(Guid agentId, CancellationToken ct) =>
        db.AgentPinReconciliations
            .SingleOrDefaultAsync(r => r.AgentId == agentId, ct);

    public Task<AgentPinProjection?> FindLocationAsync(Guid agentId, string host, string cwd, CancellationToken ct) =>
        db.AgentPinProjections
            .SingleOrDefaultAsync(
                p => p.AgentId == agentId && p.CanonicalHost == host && p.CanonicalCwd == cwd,
                ct);

    public Task<int?> MaxLocationGenerationAsync(Guid agentId, CancellationToken ct) =>
        db.AgentPinProjections
            .Where(p => p.AgentId == agentId)
            .Select(p => (int?)p.LocationGeneration)
            .MaxAsync(ct);

    public Task<List<AgentPinnedInstruction>> ReadPinsAsync(Guid agentId, bool includeRevoked, CancellationToken ct)
    {
        var query = db.AgentPinnedInstructions.AsNoTracking().Where(p => p.AgentId == agentId);
        if (!includeRevoked)
            query = query.Where(p => p.RevokedAt == null);
        return query
            .OrderBy(p => p.CreatedAt)
            .ThenBy(p => p.Id)
            .ToListAsync(ct);
    }

    public Task ReloadStateAsync(AgentPinnedInstructionState state, CancellationToken ct) => db.Entry(state).ReloadAsync(ct);

    public void Add(AgentPinnedInstruction row) => db.AgentPinnedInstructions.Add(row);
    public void Add(AgentPinnedInstructionState row) => db.AgentPinnedInstructionStates.Add(row);
    public void Add(AgentPinProjection row) => db.AgentPinProjections.Add(row);
    public void Add(AgentPinReconciliation row) => db.AgentPinReconciliations.Add(row);
    public void Add(AgentPinCleanupRecord row) => db.AgentPinCleanupRecords.Add(row);
    public void Add(AgentPinOperation row) => db.AgentPinOperations.Add(row);
}
