using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>GitHub #188: the AlwaysOn Herdr seats the recovery action reports on, read detached.</summary>
public sealed class AlwaysOnSeatRecoveryStore(AppDbContext db) : IAlwaysOnSeatRecoveryStore
{
    public async Task<IReadOnlyList<AlwaysOnSeatSnapshot>> ListHerdrSeatsAsync(CancellationToken ct)
    {
        var agents = await db.Agents.AsNoTracking()
            .Where(a => a.AlwaysOn && !a.IsPoolDelegate && a.SessionBackend == SessionBackend.Herdr)
            .OrderBy(a => a.CreatedAt).ThenBy(a => a.Id)
            .Select(a => new { a.Id, a.Name, a.PersistentSessionId })
            .ToListAsync(ct);
        if (agents.Count == 0)
            return [];

        var agentIds = agents.Select(a => a.Id).ToList();
        var states = await db.AgentSupervisionStates.AsNoTracking()
            .Where(s => agentIds.Contains(s.AgentId))
            .ToDictionaryAsync(s => s.AgentId, ct);
        var priorIds = agents
            .Select(a => Guid.TryParse(a.PersistentSessionId, out var id) ? id : (Guid?)null)
            .Where(id => id is not null).Select(id => id!.Value).ToList();
        var sessions = await db.AgentSessions.AsNoTracking()
            .Where(s => priorIds.Contains(s.Id))
            .Select(s => new { s.Id, s.Status, s.RestartFailureKind, s.HerdrSupervisionFailureKind })
            .ToDictionaryAsync(s => s.Id, ct);

        return agents.Select(a =>
        {
            Guid? prior = Guid.TryParse(a.PersistentSessionId, out var id) ? id : null;
            var session = prior is { } key ? sessions.GetValueOrDefault(key) : null;
            var state = states.GetValueOrDefault(a.Id);
            return new AlwaysOnSeatSnapshot(a.Id, a.Name, prior, session?.Status, session?.RestartFailureKind,
                session?.HerdrSupervisionFailureKind, state?.Suspended ?? false, state?.HerdrFailureHeldAt,
                state?.LastHerdrFailureKind, state?.ContinuityHeldAt, state?.ContinuityReason);
        }).ToList();
    }
}
