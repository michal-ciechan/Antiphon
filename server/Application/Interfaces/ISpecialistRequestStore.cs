using System.Runtime.CompilerServices;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

public interface ISpecialistRequestStore
{
    Task<Agent?> FindAgentAsync(Guid? id, CancellationToken ct);
    Task<AgentSession?> FindSessionAsync(Guid id, CancellationToken ct);
    Task<AgentTask?> FindTaskAsync(Guid? id, CancellationToken ct);
    Task<StandingSpecialistRouting?> FindRoutingAsync(Guid id, CancellationToken ct);
    Task<StandingSpecialistHealth?> FindHealthAsync(Guid id, CancellationToken ct);
    Task<StandingSpecialistCandidateState> FindCandidateRequiredAsync(Guid id, CancellationToken ct);
    Task<StandingSpecialistCandidateState?> FindCandidateAsync(Guid? id, CancellationToken ct);
    Task<StandingSpecialistCandidateState> FindCandidateTrackedRequiredAsync(Guid id, CancellationToken ct);
    Task<StandingSpecialistCandidateState?> FindCandidateTrackedAsync(Guid? id, CancellationToken ct);
    Task<SpecialistRequest> FindRequestRequiredAsync(Guid id, CancellationToken ct);
    Task<SpecialistRequest> FindRequestTrackedRequiredAsync(Guid id, CancellationToken ct);
    Task<SpecialistAttempt> FindAttemptTrackedRequiredAsync(Guid id, CancellationToken ct);
    Task<Agent?> FindOwnerAsync(CancellationToken ct);
    Task<SpecialistRequest?> FindCheckAsync(Guid taskId, int checkNumber, CancellationToken ct);
    Task<List<SpecialistAttempt>> ListAttemptsAsync(Guid requestId, CancellationToken ct);
    Task<SpecialistAttempt?> FindPendingAttemptAsync(Guid requestId, CancellationToken ct);
    Task<bool> HasPendingAttemptAsync(Guid requestId, CancellationToken ct);
    Task<List<Guid>> ListTriedCandidatesAsync(Guid requestId, CancellationToken ct);
    Task<SpecialistAttempt?> FindFirstAttemptAsync(Guid requestId, CancellationToken ct);
    Task<List<Guid>> ListPendingTaskIdsAsync(Guid requestId, CancellationToken ct);
    Task<List<StandingSpecialistCandidateState>> ListEnabledCandidatesAsync(Guid ownerId, CancellationToken ct);
    Task<bool> HasPendingQualificationAsync(Guid candidateId, CancellationToken ct);
    Task<List<Guid>> ListPendingRequestIdsAsync(CancellationToken ct);
    Task<List<Guid>> ListQualificationCandidateIdsAsync(CancellationToken ct);
    Task<SessionQueuedMessage?> FindLatestMessageAsync(Guid taskId, CancellationToken ct);
    Task<List<TranscriptEntry>> ReadTranscriptAsync(Guid sessionId, long afterSequence, CancellationToken ct);
    Task<bool> HasActiveTaskAsync(Guid seatId, CancellationToken ct);
    Task<bool> HasPendingMessageAsync(Guid sessionId, CancellationToken ct);
    Task<int> CountBacklogAsync(Guid ownerId, CancellationToken ct);
    Task<string?> StartRefusalAsync(Agent seat, DelegationSettings settings, CancellationToken ct, bool requireCapability = true);
    Task<bool> ClosesSeatAsync(Guid seatId, CancellationToken ct);
    Task<bool> IsWorkingAsync(Guid sessionId, CancellationToken ct,
        [CallerFilePath] string callerFile = "", [CallerMemberName] string callerMember = "");
    Task CompleteRequestAsync(SpecialistRequest request, SpecialistAttemptOutcome outcome, string reason, DateTime now, CancellationToken ct);
    Task ResetFailedQualificationAsync(SpecialistRequest request, string reason, CancellationToken ct);
    Task<int> CancelRequestAsync(Guid requestId, SpecialistAttemptOutcome outcome, DateTime now, CancellationToken ct);
    Task CancelAttemptsAsync(Guid requestId, SpecialistAttemptOutcome outcome, DateTime now, CancellationToken ct);
    Task ResetCanceledQualificationAsync(SpecialistRequest request, CancellationToken ct);
    Task CancelQueuedTaskAsync(Guid taskId, DateTime now, CancellationToken ct);
    Task CancelUnsubmittedMessageAsync(Guid taskId, DateTime now, CancellationToken ct);
    Task<int> InvalidateQualificationAsync(StandingSpecialistCandidateState expected, DateTime updatedAt, CancellationToken ct);
    void Add(SpecialistRequest entity);
    void Add(SpecialistAttempt entity);
    void Add(AgentTask entity);
    void Add(AgentTaskEvent entity);
    void Detach(object entity);
}
