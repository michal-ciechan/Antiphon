using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class StaleWorkingTranscriptStore(AppDbContext db) : IStaleWorkingTranscriptStore
{
    public Task<List<StaleWorkingOwnerRow>> ListLocalRunningPageAsync(Guid? after, int pageSize, CancellationToken ct)
    {
        var query = db.AgentSessions.AsNoTracking().Where(s => s.Status == SessionStatus.Running && s.StartedAt != default
            && (s.RunnerId == null || s.RunnerId.Trim() == "" || s.RunnerId == PhoneHomeProtocol.LocalRunnerId)
            && s.RunnerStoreId == null && s.RunnerCwd == null);
        if (after is Guid cursor) query = query.Where(s => s.Id.CompareTo(cursor) > 0);
        return query.OrderBy(s => s.Id).Take(pageSize).TagWith("stale-working.discovery")
            .Select(s => new StaleWorkingOwnerRow(s.Id, s.StartedAt, s.Status, s.RunnerId, s.RunnerStoreId, s.RunnerCwd))
            .ToListAsync(ct);
    }

    public Task<List<StaleWorkingOwnerRow>> ListOwnersAsync(Guid[] sessionIds, int pageSize, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().Where(s => sessionIds.Contains(s.Id)).Take(pageSize)
            .TagWith("stale-working.reconcile")
            .Select(s => new StaleWorkingOwnerRow(s.Id, s.StartedAt, s.Status, s.RunnerId, s.RunnerStoreId, s.RunnerCwd))
            .ToListAsync(ct);

    public Task<IReadOnlyDictionary<Guid, bool>> ReadWorkingAsync(Guid[] sessionIds, CancellationToken ct) =>
        TranscriptWorkingStateQuery.ReadAsync(db, sessionIds, ct);
}
