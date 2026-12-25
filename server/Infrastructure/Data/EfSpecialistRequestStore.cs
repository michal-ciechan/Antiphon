using Antiphon.Server.Application.Services;
using Microsoft.EntityFrameworkCore;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Infrastructure.Data;

public class EfSpecialistRequestStore(AppDbContext db)
{
    protected AppDbContext Context { get; } = db;

    public Task<Agent?> FindAgentAsync(Guid? id, CancellationToken ct) =>
        Context.Agents.AsNoTracking().SingleOrDefaultAsync(a => a.Id == id, ct);

    public Task<AgentSession?> FindSessionAsync(Guid id, CancellationToken ct) =>
        Context.AgentSessions.AsNoTracking().SingleOrDefaultAsync(s => s.Id == id, ct);

    public Task<AgentTask?> FindTaskAsync(Guid? id, CancellationToken ct) =>
        Context.AgentTasks.AsNoTracking().SingleOrDefaultAsync(t => t.Id == id, ct);

    public Task<StandingSpecialistRouting?> FindRoutingAsync(Guid id, CancellationToken ct) =>
        Context.StandingSpecialistRoutings.AsNoTracking().SingleOrDefaultAsync(r => r.AgentId == id, ct);

    public Task<StandingSpecialistHealth?> FindHealthAsync(Guid id, CancellationToken ct) =>
        Context.StandingSpecialistHealths.AsNoTracking().SingleOrDefaultAsync(h => h.AgentId == id, ct);

    public Task<StandingSpecialistCandidateState> FindCandidateRequiredAsync(Guid id, CancellationToken ct) =>
        Context.StandingSpecialistCandidateStates.AsNoTracking().SingleAsync(c => c.Id == id, ct);

    public Task<StandingSpecialistCandidateState?> FindCandidateAsync(Guid? id, CancellationToken ct) =>
        Context.StandingSpecialistCandidateStates.AsNoTracking().SingleOrDefaultAsync(c => c.Id == id, ct);

    public Task<StandingSpecialistCandidateState> FindCandidateTrackedRequiredAsync(Guid id, CancellationToken ct) =>
        Context.StandingSpecialistCandidateStates.SingleAsync(c => c.Id == id, ct);

    public Task<StandingSpecialistCandidateState?> FindCandidateTrackedAsync(Guid? id, CancellationToken ct) =>
        Context.StandingSpecialistCandidateStates.SingleOrDefaultAsync(c => c.Id == id, ct);

    public Task<SpecialistRequest> FindRequestRequiredAsync(Guid id, CancellationToken ct) =>
        Context.SpecialistRequests.AsNoTracking().SingleAsync(r => r.Id == id, ct);

    public Task<SpecialistRequest> FindRequestTrackedRequiredAsync(Guid id, CancellationToken ct) =>
        Context.SpecialistRequests.SingleAsync(r => r.Id == id, ct);

    public Task<SpecialistAttempt> FindAttemptTrackedRequiredAsync(Guid id, CancellationToken ct) =>
        Context.SpecialistAttempts.SingleAsync(a => a.Id == id, ct);

    public Task<Agent?> FindOwnerAsync(CancellationToken ct) =>
        Context.Agents.AsNoTracking().Where(StandingSpecialistSeats.Owner).FirstOrDefaultAsync(ct);

    public Task<SpecialistRequest?> FindCheckAsync(Guid taskId, int checkNumber, CancellationToken ct) =>
        Context.SpecialistRequests.AsNoTracking().SingleOrDefaultAsync(r => r.CheckedTaskId == taskId
                && r.CheckNumber == checkNumber && r.Purpose == SpecialistRequestPurpose.Check, ct);

    public Task<List<SpecialistAttempt>> ListAttemptsAsync(Guid requestId, CancellationToken ct) =>
        Context.SpecialistAttempts.AsNoTracking().Where(a => a.RequestId == requestId).ToListAsync(ct);

    public Task<SpecialistAttempt?> FindPendingAttemptAsync(Guid requestId, CancellationToken ct) =>
        Context.SpecialistAttempts.AsNoTracking().SingleOrDefaultAsync(a => a.RequestId == requestId && a.CompletedAt == null, ct);

    public Task<bool> HasPendingAttemptAsync(Guid requestId, CancellationToken ct) =>
        Context.SpecialistAttempts.AnyAsync(a => a.RequestId == requestId && a.CompletedAt == null, ct);

    public Task<List<Guid>> ListTriedCandidatesAsync(Guid requestId, CancellationToken ct) =>
        Context.SpecialistAttempts.AsNoTracking().Where(a => a.RequestId == requestId).Select(a => a.CandidateId).ToListAsync(ct);

    public Task<SpecialistAttempt?> FindFirstAttemptAsync(Guid requestId, CancellationToken ct) =>
        Context.SpecialistAttempts.AsNoTracking().SingleOrDefaultAsync(a => a.RequestId == requestId && a.Ordinal == 1, ct);

    public Task<List<Guid>> ListPendingTaskIdsAsync(Guid requestId, CancellationToken ct) =>
        Context.SpecialistAttempts.Where(a => a.RequestId == requestId && a.CompletedAt == null).Select(a => a.TaskId).ToListAsync(ct);

    public Task<List<StandingSpecialistCandidateState>> ListEnabledCandidatesAsync(Guid ownerId, CancellationToken ct) =>
        Context.StandingSpecialistCandidateStates.AsNoTracking().Where(c => c.AgentId == ownerId && c.Enabled).ToListAsync(ct);

    public Task<bool> HasPendingQualificationAsync(Guid candidateId, CancellationToken ct) =>
        Context.SpecialistRequests.AnyAsync(r => r.QualificationCandidateId == candidateId && r.CompletedAt == null, ct);

    public Task<List<Guid>> ListPendingRequestIdsAsync(CancellationToken ct) =>
        Context.SpecialistRequests.AsNoTracking().Where(r => r.CompletedAt == null)
            .OrderBy(r => r.DeadlineAt).Take(32).Select(r => r.Id).ToListAsync(ct);

    public Task<List<Guid>> ListQualificationCandidateIdsAsync(CancellationToken ct) =>
        Context.StandingSpecialistCandidateStates.AsNoTracking().Where(c => c.Enabled
            && c.PhysicalAgentId != null && c.AgentKind == AgentKind.ClaudeCode
            && c.Status != StandingSpecialistCandidateStatus.PendingDependency && c.Status != StandingSpecialistCandidateStatus.Disabled)
            .OrderBy(c => c.UpdatedAt).Take(32).Select(c => c.Id).ToListAsync(ct);

    public Task<SessionQueuedMessage?> FindLatestMessageAsync(Guid taskId, CancellationToken ct) =>
        Context.SessionQueuedMessages.AsNoTracking().Where(m => m.ExecutionTaskId == taskId)
                .OrderByDescending(m => m.Sequence).FirstOrDefaultAsync(ct);

    public Task<List<TranscriptEntry>> ReadTranscriptAsync(Guid sessionId, long afterSequence, CancellationToken ct) =>
        Context.TranscriptEntries.AsNoTracking().Where(e => e.AgentSessionId == sessionId
                && e.Sequence > afterSequence)
                .OrderBy(e => e.Sequence).ToListAsync(ct);

    public Task<bool> HasActiveTaskAsync(Guid seatId, CancellationToken ct) =>
        Context.AgentTasks.AnyAsync(t => t.AgentId == seatId && (t.Status == AgentTaskStatus.Queued
                || t.Status == AgentTaskStatus.Dispatched || t.Status == AgentTaskStatus.Working || t.Status == AgentTaskStatus.Blocked), ct);

    public Task<bool> HasPendingMessageAsync(Guid sessionId, CancellationToken ct) =>
        Context.SessionQueuedMessages.AnyAsync(m => m.AgentSessionId == sessionId && m.Status == QueuedMessageStatus.Pending, ct);

    public Task<int> CountBacklogAsync(Guid ownerId, CancellationToken ct)
    {
        var physicalSeats = Context.Agents.Where(a => a.StandingSpecialistOwnerId == ownerId).Select(a => a.Id);
        return Context.AgentTasks.Where(StandingSpecialistSeats.SeatWork).CountAsync(t => t.AgentId != null
            && physicalSeats.Contains(t.AgentId.Value) && (t.Status == AgentTaskStatus.Queued
                || t.Status == AgentTaskStatus.Dispatched || t.Status == AgentTaskStatus.Working || t.Status == AgentTaskStatus.Blocked), ct);
    }

    public Task<bool> ClosesSeatAsync(Guid seatId, CancellationToken ct) =>
        CheckCompactionAdmission.ClosesSeatAsync(Context, seatId, ct);

    public Task CompleteRequestAsync(SpecialistRequest request, SpecialistAttemptOutcome outcome, string reason, DateTime now, CancellationToken ct) =>
        Context.SpecialistRequests.Where(r => r.Id == request.Id && r.CompletedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, now >= request.DeadlineAt ? SpecialistRequestStatus.Expired : SpecialistRequestStatus.Failed)
                .SetProperty(r => r.Outcome, outcome).SetProperty(r => r.Reason, reason).SetProperty(r => r.CompletedAt, now), ct);

    public Task ResetFailedQualificationAsync(SpecialistRequest request, string reason, CancellationToken ct) =>
        Context.StandingSpecialistCandidateStates.Where(c => c.Id == request.QualificationCandidateId
                && c.Status == StandingSpecialistCandidateStatus.Qualifying && c.ClaimedQualificationAuthorization == request.QualificationAuthorization)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.Status, StandingSpecialistCandidateStatus.Unqualified)
                    .SetProperty(c => c.Reason, "Qualification failed; awaiting authorized revalidate. " + reason), ct);

    public Task<int> CancelRequestAsync(Guid requestId, SpecialistAttemptOutcome outcome, DateTime now, CancellationToken ct) =>
        Context.SpecialistRequests.Where(r => r.Id == requestId && r.CompletedAt == null).ExecuteUpdateAsync(s =>
            s.SetProperty(r => r.Status, SpecialistRequestStatus.Canceled).SetProperty(r => r.Outcome, outcome).SetProperty(r => r.CompletedAt, now), ct);

    public Task CancelAttemptsAsync(Guid requestId, SpecialistAttemptOutcome outcome, DateTime now, CancellationToken ct) =>
        Context.SpecialistAttempts.Where(a => a.RequestId == requestId && a.CompletedAt == null).ExecuteUpdateAsync(s =>
            s.SetProperty(a => a.CompletedAt, now).SetProperty(a => a.Outcome, outcome)
                .SetProperty(a => a.Reason, "The owning request stopped waiting; active task ownership is retained."), ct);

    public Task ResetCanceledQualificationAsync(SpecialistRequest request, CancellationToken ct) =>
        Context.StandingSpecialistCandidateStates.Where(c => c.Id == request.QualificationCandidateId
                && c.Status == StandingSpecialistCandidateStatus.Qualifying && c.ClaimedQualificationAuthorization == request.QualificationAuthorization)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.Status, StandingSpecialistCandidateStatus.Unqualified)
                    .SetProperty(c => c.Reason, "Qualification stopped; awaiting authorized revalidate."), ct);

    public Task CancelQueuedTaskAsync(Guid taskId, DateTime now, CancellationToken ct) =>
        Context.AgentTasks.Where(t => t.Id == taskId && t.Status == AgentTaskStatus.Queued).ExecuteUpdateAsync(s =>
            s.SetProperty(t => t.Status, AgentTaskStatus.Canceled).SetProperty(t => t.CompletedAt, now)
                .SetProperty(t => t.FailureReason, "The owning Check attempt stopped waiting.").SetProperty(t => t.ConcurrencyToken, Guid.NewGuid()), ct);

    public Task CancelUnsubmittedMessageAsync(Guid taskId, DateTime now, CancellationToken ct) =>
        Context.SessionQueuedMessages.Where(m => m.ExecutionTaskId == taskId && m.Status == QueuedMessageStatus.Pending && m.DeliveryAttempts == 0)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.Status, QueuedMessageStatus.Canceled).SetProperty(m => m.CanceledAt, now), ct);

    public Task<int> InvalidateQualificationAsync(StandingSpecialistCandidateState expected, DateTime updatedAt, CancellationToken ct) =>
        Context.StandingSpecialistCandidateStates.Where(c => c.Id == expected.Id
            && c.Status == StandingSpecialistCandidateStatus.Qualified && c.Fingerprint == expected.Fingerprint
            && c.SessionId == expected.SessionId && c.SessionStartedAt == expected.SessionStartedAt
            && c.QualificationAuthorization == expected.QualificationAuthorization)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.Status, StandingSpecialistCandidateStatus.Unqualified)
                .SetProperty(c => c.QualifiedAt, (DateTime?)null)
                .SetProperty(c => c.Reason, "Current execution capability or fingerprint cannot be verified; qualification is invalid.")
                .SetProperty(c => c.UpdatedAt, updatedAt), ct);

    public void Add(SpecialistRequest entity) =>
        Context.SpecialistRequests.Add(entity);

    public void Add(SpecialistAttempt entity) =>
        Context.SpecialistAttempts.Add(entity);

    public void Add(AgentTask entity) =>
        Context.AgentTasks.Add(entity);

    public void Add(AgentTaskEvent entity) =>
        Context.AgentTaskEvents.Add(entity);

    public void Detach(object entity) =>
        Context.Entry(entity).State = EntityState.Detached;
}
