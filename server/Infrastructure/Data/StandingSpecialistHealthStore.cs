using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class StandingSpecialistHealthStore(AppDbContext db) : IStandingSpecialistHealthStore
{
    public Task<List<Guid>> ListOwnerIdsAsync(CancellationToken ct) =>
        db.Agents.AsNoTracking().Where(StandingSpecialistSeats.Owner)
            .Select(a => a.Id).ToListAsync(ct);

    public Task<StandingSpecialistHealth?> LoadHealthAsync(Guid ownerId, CancellationToken ct) =>
        db.StandingSpecialistHealths.SingleOrDefaultAsync(h => h.AgentId == ownerId, ct);

    public Task<StandingSpecialistRouting?> ReadRoutingAsync(Guid ownerId, CancellationToken ct) =>
        db.StandingSpecialistRoutings.AsNoTracking().SingleOrDefaultAsync(r => r.AgentId == ownerId, ct);

    public Task<bool> IsSuspendedAsync(Guid ownerId, CancellationToken ct) =>
        db.AgentSupervisionStates.AsNoTracking().AnyAsync(s => s.AgentId == ownerId
            && (s.Suspended || s.LivenessLatchedAt != null || s.HerdrFailureHeldAt != null), ct);

    public Task<List<SpecialistRequest>> LoadCompletedChecksAsync(Guid ownerId, CancellationToken ct) =>
        db.SpecialistRequests.Where(r => r.AgentId == ownerId
            && r.Purpose == SpecialistRequestPurpose.Check && r.CompletedAt != null && r.HealthAppliedAt == null)
            .OrderBy(r => r.CompletedAt).ThenBy(r => r.Id).ToListAsync(ct);

    public Task<SpecialistAttempt?> ReadAttemptAsync(Guid winnerId, CancellationToken ct) =>
        db.SpecialistAttempts.AsNoTracking().SingleOrDefaultAsync(a => a.Id == winnerId, ct);

    public Task<List<StandingSpecialistCandidateState>> ReadCandidatesAsync(Guid ownerId, CancellationToken ct) =>
        db.StandingSpecialistCandidateStates.AsNoTracking().Where(c => c.AgentId == ownerId && c.Enabled).ToListAsync(ct);

    public Task<List<AgentSession>> ReadSessionsAsync(Guid[] sessionIds, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().Where(s => sessionIds.Contains(s.Id)).ToListAsync(ct);

    public Task<List<ModelAvailabilityHold>> ReadCurrentHoldsAsync(DateTime now, CancellationToken ct) =>
        db.ModelAvailabilityHolds.AsNoTracking().Where(h => h.ClearedAt == null
            && (h.DisabledUntil == null || h.DisabledUntil > now)).ToListAsync(ct);

    public Task<DateTime?> ReadOldestWorkAsync(Guid[] physical, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().Where(StandingSpecialistSeats.SeatWork)
            .Where(t => t.AgentId != null && physical.Contains(t.AgentId.Value)
            && (t.Status == AgentTaskStatus.Dispatched || t.Status == AgentTaskStatus.Working))
            .MinAsync(t => (DateTime?)t.CreatedAt, ct);

    public Task<Agent?> ReadOwnerAsync(Guid ownerId, CancellationToken ct) =>
        db.Agents.AsNoTracking().SingleOrDefaultAsync(a => a.Id == ownerId, ct);

    public async Task<HashSet<Guid>> ReadClosedSeatsAsync(CancellationToken ct)
    {
        var rows = await db.AgentSupervisionStates.AsNoTracking()
            .Where(s => s.ActiveCompactionRecoveryId != null)
            .Join(
                db.CheckCompactionRecoveries.AsNoTracking(),
                s => s.ActiveCompactionRecoveryId,
                r => r.Id,
                (s, r) => new { s.AgentId, r.State })
            .ToListAsync(ct);
        var closed = new HashSet<Guid>();
        foreach (var row in rows)
        {
            if (CheckCompactionRecoveryStates.ClosesAdmission(row.State))
                closed.Add(row.AgentId);
        }

        return closed;
    }

    public void AddHealth(StandingSpecialistHealth row) => db.StandingSpecialistHealths.Add(row);

    public void AddIncident(AgentIncident row) => db.AgentIncidents.Add(row);
}
