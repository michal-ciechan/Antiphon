using System.Text.Json;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

public sealed partial class SpecialistRequestService
{
    /// <summary>Called by the dedicated worker, never by a Check request or the supervisor's launch lane.</summary>
    public async Task ReconcileAsync(CancellationToken ct)
    {
        var pending = await store.ListPendingRequestIdsAsync(ct);
        foreach (var id in pending) await AdvanceAsync(id, ct);
        var candidates = await store.ListQualificationCandidateIdsAsync(ct);
        foreach (var id in candidates) await AuthorizeQualificationAsync(id, ct);
    }

    public async Task<bool> AuthorizeQualificationAsync(Guid candidateId, CancellationToken ct)
    {
        var candidate = await store.FindCandidateRequiredAsync(candidateId, ct);
        var seat = await store.FindAgentAsync(candidate.PhysicalAgentId, ct);
        if (!candidate.Enabled || seat is null || !Guid.TryParse(seat.PersistentSessionId, out var sessionId)
            || await store.StartRefusalAsync(seat, settings.Value, ct, requireCapability: false) is not null) return false;
        var session = await store.FindSessionAsync(sessionId, ct);
        if (session?.Status != SessionStatus.Running || session.AgentKind != AgentKind.ClaudeCode) return false;
        var evidence = await evidenceReader.ReadAsync(seat, session, ct);
        if (evidence is null || candidate.Fingerprint != evidence.Fingerprint)
            await InvalidateQualificationAsync(candidate, ct);
        if (evidence is null) return false;
        var changed = candidate.Fingerprint != evidence.Fingerprint;
        if (!changed && candidate.QualificationAuthorization == candidate.ClaimedQualificationAuthorization) return false;
        if (await availability.IsHeldAsync(candidate.AgentKind, candidate.ModelAlias, ct)
            || await quota.EvaluateAsync(seat.Kind, SubscriptionUsageKey.For(seat, seat.Kind), ct) is not null) return false;
        await runtime.CatchUpTranscriptAsync(sessionId, ct);
        if (await store.IsWorkingAsync(sessionId, ct)) return false;

        await using var transaction = await unitOfWork.BeginAsync(ct, joinExisting: false);
        await advisoryLocks.AcquireAsync("antiphon.capacity.counted-tasks", ct);
        await rowLocks.LockAsync<Agent>(candidate.AgentId, ct);
        var current = await store.FindCandidateTrackedRequiredAsync(candidate.Id, ct);
        var owner = await store.FindAgentAsync(candidate.AgentId, ct);
        var currentSeat = await store.FindAgentAsync(seat.Id, ct);
        var currentSession = await store.FindSessionAsync(sessionId, ct);
        if (!current.Enabled || current.Fingerprint != candidate.Fingerprint
            || current.QualificationAuthorization != candidate.QualificationAuthorization
            || current.ClaimedQualificationAuthorization != candidate.ClaimedQualificationAuthorization
            || owner is null || currentSeat?.UpdatedAt != seat.UpdatedAt || currentSeat.PersistentSessionId != seat.PersistentSessionId
            || currentSession?.StartedAt != session.StartedAt || currentSession.Status != SessionStatus.Running
            || await store.StartRefusalAsync(currentSeat, settings.Value, ct, requireCapability: false) is not null
            || await store.HasPendingQualificationAsync(current.Id, ct)
            || await store.HasActiveTaskAsync(seat.Id, ct)
            || await store.HasPendingMessageAsync(sessionId, ct))
        { store.Detach(current); return false; }
        var now = time.GetUtcNow().UtcDateTime;
        if (changed) current.QualificationAuthorization = Guid.NewGuid();
        current.ClaimedQualificationAuthorization = current.QualificationAuthorization;
        current.Status = StandingSpecialistCandidateStatus.Qualifying;
        current.QualifiedAt = null;
        current.Fingerprint = evidence.Fingerprint;
        current.CapabilityFingerprint = evidence.CapabilityFingerprint;
        current.MaxInputUtf8Bytes = evidence.MaxInputUtf8Bytes;
        current.SessionId = sessionId;
        current.SessionStartedAt = session.StartedAt;
        current.ProfileRevisionId = session.TuiProfileRevisionId;
        current.UpdatedAt = now;
        current.Reason = "One authorized two-fixture qualification batch is pending.";
        var routing = await store.FindRoutingAsync(owner.Id, ct);
        store.Add(new SpecialistRequest
        {
            Id = Guid.NewGuid(), AgentId = owner.Id, Purpose = SpecialistRequestPurpose.Qualification,
            QualificationCandidateId = current.Id, QualificationAuthorization = current.QualificationAuthorization,
            ConfigurationRevision = routing?.ConcurrencyToken, Status = SpecialistRequestStatus.Pending,
            StartedAt = now, DeadlineAt = now.AddSeconds(2 * Math.Max(1, settings.Value.CheckInterpreterWaitSeconds)),
            Title = "Check interpreter qualification", Facts = JsonSerializer.Serialize(SpecialistQualificationContract.CreateBatch(now)),
        });
        await unitOfWork.SaveAsync(ct);
        await transaction.CommitAsync(ct);
        store.Detach(current);
        await PublishChangedAsync(owner.Id, ct);
        return true;
    }

    private async Task InvalidateQualificationAsync(StandingSpecialistCandidateState expected, CancellationToken ct)
    {
        if (expected.Status != StandingSpecialistCandidateStatus.Qualified) return;
        await using var transaction = await unitOfWork.BeginAsync(ct, joinExisting: false);
        await rowLocks.LockAsync<Agent>(expected.AgentId, ct);
        var updatedAt = time.GetUtcNow().UtcDateTime;
        var changed = await store.InvalidateQualificationAsync(expected, updatedAt, ct);
        await transaction.CommitAsync(ct);
        if (changed > 0) await PublishChangedAsync(expected.AgentId, ct);
    }

    private async Task AdvanceQualificationAsync(SpecialistRequest request, CancellationToken ct)
    {
        if (time.GetUtcNow().UtcDateTime >= request.DeadlineAt)
        {
            await CompleteWithoutAttemptAsync(request, SpecialistAttemptOutcome.ExpiredBeforeDispatch, "The authorized qualification batch expired.", ct);
            return;
        }
        var candidate = await store.FindCandidateAsync(request.QualificationCandidateId, ct);
        if (candidate is not { Enabled: true, Status: StandingSpecialistCandidateStatus.Qualifying }
            || candidate.ClaimedQualificationAuthorization != request.QualificationAuthorization)
        {
            await CancelAsync(request.Id, SpecialistAttemptOutcome.Disabled, ct);
            return;
        }
        var seat = await store.FindAgentAsync(candidate.PhysicalAgentId, ct);
        if (seat is null || !Guid.TryParse(seat.PersistentSessionId, out var sessionId)) return;
        var session = await store.FindSessionAsync(sessionId, ct);
        if (session?.Status != SessionStatus.Running) return;
        if (await store.StartRefusalAsync(seat, settings.Value, ct) is not null) return;
        var evidence = await evidenceReader.ReadAsync(seat, session, ct);
        if (evidence is null || evidence.Fingerprint != candidate.Fingerprint)
        {
            await CancelAsync(request.Id, SpecialistAttemptOutcome.IdentityMismatch, ct);
            return;
        }
        if (await availability.IsHeldAsync(candidate.AgentKind, candidate.ModelAlias, ct)
            || await quota.EvaluateAsync(seat.Kind, SubscriptionUsageKey.For(seat, seat.Kind), ct) is not null) return;
        if (await store.IsWorkingAsync(sessionId, ct)) return;
        await ClaimAsync(request, candidate, seat, session, evidence, ct);
    }
}
