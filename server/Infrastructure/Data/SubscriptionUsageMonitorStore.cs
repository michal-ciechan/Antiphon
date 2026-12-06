using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class SubscriptionUsageMonitorStore(AppDbContext db) : ISubscriptionUsageMonitorStore
{
    public async Task<List<(Guid Id, AgentKind Kind)>> ListEligibleSessionsAsync(AgentKind[] eligibleKinds, CancellationToken ct)
    {
        var rows = await db.AgentSessions.AsNoTracking()
            .Where(s => s.Status == SessionStatus.Running && eligibleKinds.Contains(s.AgentKind))
            .Select(s => new { s.Id, s.AgentKind })
            .ToListAsync(ct);
        return rows.Select(s => (s.Id, s.AgentKind)).ToList();
    }

    public Task<List<Agent>> ListClaimingAgentsAsync(IReadOnlyCollection<string> sessionIdTexts, CancellationToken ct)
    {
        var idTexts = sessionIdTexts.ToList();
        return db.Agents.AsNoTracking()
            .Where(a => a.PersistentSessionId != null && idTexts.Contains(a.PersistentSessionId))
            .ToListAsync(ct);
    }

    public Task<Dictionary<Guid, DateTime>> NewestSampleAtAsync(IReadOnlyCollection<Guid> sessionIds, CancellationToken ct)
    {
        var ids = sessionIds.ToList();
        return db.SubscriptionUsageSamples.AsNoTracking()
            .Where(s => ids.Contains(s.AgentSessionId))
            .GroupBy(s => s.AgentSessionId)
            .Select(g => new { SessionId = g.Key, At = g.Max(x => x.ObservedAt) })
            .ToDictionaryAsync(x => x.SessionId, x => x.At, ct);
    }

    public Task<bool> IsRunningAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .AnyAsync(s => s.Id == sessionId && s.Status == SessionStatus.Running, ct);

    public async Task<bool> IsWorkingAsync(Guid sessionId, CancellationToken ct) =>
        (await TranscriptWorkingStateQuery.ReadAsync(db, [sessionId], ct, "subscriptionusagemon.pollsessionasync"))[sessionId];

    public Task<bool> HasPendingMessagesAsync(Guid sessionId, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .AnyAsync(m => m.AgentSessionId == sessionId && m.Status == QueuedMessageStatus.Pending, ct);

    public void AddSample(SubscriptionUsageSample sample) => db.SubscriptionUsageSamples.Add(sample);
}
