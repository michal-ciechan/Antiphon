using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

internal sealed class StandingSpecialistSeatStore(AppDbContext db) : IStandingSpecialistSeatStore
{
    public Task<List<Agent>> ReadOwnersAsync(string compatibilitySlug, CancellationToken ct) =>
        db.Agents.AsNoTracking().Where(StandingSpecialistSeats.OwnerOrSlug(compatibilitySlug)).ToListAsync(ct);

    public Task<List<Agent>> ReadAlternatesAsync(CancellationToken ct) =>
        db.Agents.AsNoTracking().Where(StandingSpecialistSeats.Alternate).ToListAsync(ct);

    public Task<Agent?> FindOwnerAsync(Guid? id, CancellationToken ct) =>
        db.Agents.AsNoTracking().SingleOrDefaultAsync(a => a.Id == id, ct);

    public Task<Agent> ReadTrackedOwnerAsync(Guid id, CancellationToken ct) =>
        db.Agents.SingleAsync(a => a.Id == id, ct);

    public Task<StandingSpecialistRouting?> FindRoutingAsync(Guid ownerId, CancellationToken ct) =>
        db.StandingSpecialistRoutings.AsNoTracking().SingleOrDefaultAsync(r => r.AgentId == ownerId, ct);

    public Task<List<StandingSpecialistCandidateState>> ReadTrackedCandidatesAsync(Guid ownerId, CancellationToken ct) =>
        db.StandingSpecialistCandidateStates.Where(c => c.AgentId == ownerId).ToListAsync(ct);

    public Task<bool> HasEnabledRoutingAsync(Guid ownerId, CancellationToken ct) =>
        db.StandingSpecialistRoutings.AnyAsync(r => r.AgentId == ownerId && r.Enabled, ct);

    public Task<bool> HasEnabledCandidateAsync(Guid seatId, CancellationToken ct) =>
        db.StandingSpecialistCandidateStates.AnyAsync(c => c.PhysicalAgentId == seatId && c.Enabled, ct);

    public Task<bool> HasOwnedWorkAsync(Guid seatId, CancellationToken ct) =>
        db.AgentTasks.AnyAsync(t => t.AgentId == seatId
            && (t.Status == AgentTaskStatus.Dispatched || t.Status == AgentTaskStatus.Working || t.Status == AgentTaskStatus.Blocked), ct);

    public Task<bool> HasRunningSessionAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AnyAsync(s => s.Id == sessionId && s.Status == SessionStatus.Running, ct);

    public void AddCandidate(StandingSpecialistCandidateState candidate) => db.StandingSpecialistCandidateStates.Add(candidate);

    public void AddAgent(Agent agent) => db.Agents.Add(agent);
}
