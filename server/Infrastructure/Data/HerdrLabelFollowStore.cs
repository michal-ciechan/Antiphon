using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class HerdrLabelFollowStore(AppDbContext db) : IHerdrLabelFollowStore
{
    public Task<List<Guid>> ListCandidatesAsync(CancellationToken ct) =>
        db.Agents.AsNoTracking().Where(a => !a.IsPoolDelegate && a.SessionBackend == SessionBackend.Herdr
            && a.PersistentSessionId != null && (a.HerdrTabLabel != null || a.HerdrWorkspaceLabel != null)
            && db.AgentSessions.Any(s => s.Id.ToString() == a.PersistentSessionId && s.StandingAgentId == a.Id
                && s.CardId == null && s.SessionBackend == SessionBackend.Herdr && s.EndedAt == null
                && (s.Status == SessionStatus.Starting || s.Status == SessionStatus.Running)))
            .OrderBy(a => a.Id).Select(a => a.Id).ToListAsync(ct);

    public Task<string?> ReadPointerAsync(Guid agentId, CancellationToken ct) =>
        db.Agents.AsNoTracking().Where(a => a.Id == agentId).Select(a => a.PersistentSessionId).SingleOrDefaultAsync(ct);

    public Task<Agent?> LockPlacementAsync(Guid agentId, CancellationToken ct) =>
        HerdrPlacementLock.LoadAsync(db, agentId, ct);

    public Task<AgentSession?> ReadSessionAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().SingleOrDefaultAsync(s => s.Id == sessionId, ct);

    public Task<int> TryFollowAsync(Guid agentId, string? pointer, Guid editToken, Guid sessionId,
        DateTime generation, long sequence, string? tab, string? workspace, DateTime updatedAt, CancellationToken ct) =>
        db.Agents.Where(a => a.Id == agentId && a.PersistentSessionId == pointer
            && a.HerdrPlacementEditToken == editToken
            && db.AgentSessions.Any(s => s.Id == sessionId && s.StartedAt == generation && s.StandingAgentId == agentId
                && s.CardId == null && s.SessionBackend == SessionBackend.Herdr && s.EndedAt == null
                && (s.Status == SessionStatus.Starting || s.Status == SessionStatus.Running)))
            .ExecuteUpdateAsync(u => u.SetProperty(a => a.HerdrTabLabel, tab)
                .SetProperty(a => a.HerdrWorkspaceLabel, workspace).SetProperty(a => a.UpdatedAt, updatedAt)
                .SetProperty(a => a.HerdrLabelFollowSessionId, sessionId)
                .SetProperty(a => a.HerdrLabelFollowStartedAt, generation)
                .SetProperty(a => a.HerdrLabelFollowSequence, sequence), ct);

    public Task ReloadAsync(Agent agent, CancellationToken ct) => db.Entry(agent).ReloadAsync(ct);
}
