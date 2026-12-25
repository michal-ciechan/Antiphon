using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class HerdrStatusCorroborationStore(AppDbContext db) : IHerdrStatusCorroborationStore
{
    public Task<List<Guid>> ListRunningHerdrSessionIdsAsync(CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .Where(s => s.Status == SessionStatus.Running && s.SessionBackend == SessionBackend.Herdr)
            .Select(s => s.Id)
            .ToListAsync(ct);

    public Task<Guid?> FindOwnerAgentIdAsync(Guid sessionId, CancellationToken ct)
    {
        var sessionIdText = sessionId.ToString("D");
        return db.Agents.AsNoTracking()
            .Where(a => a.PersistentSessionId == sessionIdText)
            .Select(a => (Guid?)a.Id)
            .FirstOrDefaultAsync(ct);
    }

    public async Task<bool> IsWorkingAsync(Guid sessionId, string caller, CancellationToken ct) =>
        (await TranscriptWorkingStateQuery.ReadAsync(db, [sessionId], ct, caller))[sessionId];

    public async Task<DateTime?> FindLatestDisagreementAtAsync(Guid sessionId, CancellationToken ct) =>
        (await db.AgentIncidents.AsNoTracking()
            .Where(i => i.SessionId == sessionId && i.Kind == AgentIncidentKind.HerdrStatusDisagreement)
            .OrderByDescending(i => i.CreatedAt)
            .Select(i => new { i.CreatedAt })
            .FirstOrDefaultAsync(ct))?.CreatedAt;

    public async Task<bool> IsChannelBoundAsync(Guid sessionId, CancellationToken ct)
    {
        var sessionIdText = sessionId.ToString("D");
        var agentId = await db.Agents
            .Where(a => a.PersistentSessionId == sessionIdText)
            .Select(a => (Guid?)a.Id)
            .FirstOrDefaultAsync(ct);
        if (agentId is not Guid id)
            return false;

        return await db.ChatChannels.AsNoTracking().AnyAsync(c => c.AgentId == id, ct);
    }
}
