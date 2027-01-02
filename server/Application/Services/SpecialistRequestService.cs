using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Durable logical Check requests. A poll may advance a request but owns no private retry clock:
/// every attempt, winner and consequence is committed under the same logical owner lock used by
/// routing edits. Process starts and qualification are deliberately outside the Check path.
/// </summary>
public sealed partial class SpecialistRequestService(ISpecialistRequestStore store, IUnitOfWork unitOfWork,
    IRowLocks rowLocks, IAdvisoryLocks advisoryLocks, IOptions<DelegationSettings> settings,
    TimeProvider time, IModelAvailability availability, ISpecialistExecutionEvidenceReader evidenceReader,
    SubscriptionQuotaGate quota, AgentSessionRuntime runtime, IEventBus events, ILogger<SpecialistRequestService> logger,
    IHostApplicationLifetime? lifetime = null)
{
    public async Task<SpecialistRun> RunCheckAsync(AgentTask checkedTask, int checkNumber, string digest, CancellationToken ct,
        DelegateCheckProbe.CheckFacts? snapshot = null)
    {
        var began = time.GetUtcNow().UtcDateTime;
        var owner = await store.FindOwnerAsync(ct);
        if (owner is null) return new(SpecialistRunOutcome.ProvisionFailed, null, 0, 0, null, "No managed interpreter exists.");
        Guid requestId;
        await using (var transaction = await unitOfWork.BeginAsync(ct, joinExisting: false))
        {
            await rowLocks.LockAsync<Agent>(owner.Id, ct);
            var request = await store.FindCheckAsync(checkedTask.Id, checkNumber, ct);
            if (request is null)
            {
                var routing = await store.FindRoutingAsync(owner.Id, ct);
                request = new SpecialistRequest
                {
                    Id = Guid.NewGuid(), AgentId = owner.Id, CheckedTaskId = checkedTask.Id, CheckNumber = checkNumber,
                    Purpose = SpecialistRequestPurpose.Check, Status = SpecialistRequestStatus.Pending,
                    ConfigurationRevision = routing?.ConcurrencyToken, StartedAt = began,
                    DeadlineAt = began.AddSeconds(Math.Max(1, settings.Value.CheckInterpreterWaitSeconds)),
                    Title = CheckInterpretation.BuildTitle(checkedTask, checkNumber),
                    Facts = CheckInterpretation.BuildGoal(checkedTask, checkNumber, digest),
                    FactsSnapshotJson = snapshot is null ? null : JsonSerializer.Serialize(snapshot), CallerMessageId = Guid.NewGuid(),
                };
                store.Add(request);
                await unitOfWork.SaveAsync(ct);
                store.Detach(request);
            }
            requestId = request.Id;
            await transaction.CommitAsync(ct);
        }
        try
        {
            while (true)
            {
                await AdvanceAsync(requestId, ct);
                var request = await store.FindRequestRequiredAsync(requestId, ct);
                if (request.CompletedAt is not null)
                {
                    var attempts = await store.ListAttemptsAsync(requestId, ct);
                    var last = attempts.OrderBy(a => a.Ordinal).LastOrDefault();
                    return new(request.Status == SpecialistRequestStatus.Succeeded ? SpecialistRunOutcome.Succeeded
                        : request.Outcome == SpecialistAttemptOutcome.Busy ? SpecialistRunOutcome.Busy
                        : request.Outcome == SpecialistAttemptOutcome.Disabled ? SpecialistRunOutcome.Disabled
                        : request.Status == SpecialistRequestStatus.Expired ? SpecialistRunOutcome.Timeout : SpecialistRunOutcome.Failed,
                        request.Reading, attempts.Sum(a => a.CostUsd), (int)Math.Max(0, (time.GetUtcNow().UtcDateTime - began).TotalMilliseconds),
                        last?.TaskId, request.Reason, RequestId: request.Id);
                }
                var remaining = request.DeadlineAt - time.GetUtcNow().UtcDateTime;
                if (remaining > TimeSpan.Zero)
                    await Task.Delay(remaining < TimeSpan.FromSeconds(1) ? remaining : TimeSpan.FromSeconds(1), time, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Persist the caller's loss of interest; active work remains owned and may settle its
            // own task. It can never become this request's winner after cancellation.
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await CancelAsync(requestId, lifetime?.ApplicationStopping.IsCancellationRequested == true
                ? SpecialistAttemptOutcome.HostShutdown : SpecialistAttemptOutcome.CallerCanceled, cleanup.Token);
            throw;
        }
    }

    public async Task AdvanceAsync(Guid requestId, CancellationToken ct)
    {
        var request = await store.FindRequestRequiredAsync(requestId, ct);
        if (request.CompletedAt is not null) return;
        var pending = await store.FindPendingAttemptAsync(requestId, ct);
        if (pending is not null)
        {
            await ObserveAttemptAsync(request, pending, ct);
            return;
        }
        if (request.Purpose == SpecialistRequestPurpose.Qualification)
        {
            await AdvanceQualificationAsync(request, ct);
            return;
        }
        if (time.GetUtcNow().UtcDateTime >= request.DeadlineAt)
        {
            await CompleteWithoutAttemptAsync(request, SpecialistAttemptOutcome.ExpiredBeforeDispatch, "The Check deadline expired.", ct);
            return;
        }
        var owner = await store.FindAgentAsync(request.AgentId, ct);
        if (owner is null || await store.StartRefusalAsync(owner, settings.Value, ct) is not null)
        {
            await CompleteWithoutAttemptAsync(request, SpecialistAttemptOutcome.Disabled, "Check interpretation is disabled or requires human continuation.", ct);
            return;
        }
        var routing = await store.FindRoutingAsync(owner.Id, ct);
        if (routing?.ConcurrencyToken != request.ConfigurationRevision)
        {
            await CompleteWithoutAttemptAsync(request, SpecialistAttemptOutcome.Disabled, "Routing changed after this Check was captured.", ct);
            return;
        }
        var pairs = routing is null ? new[] { new RoutingCandidate(owner.Kind, owner.ModelLevel) }
            : RoutingCandidate.Parse(routing.CandidatesJson).ToArray();
        var candidates = await store.ListEnabledCandidatesAsync(owner.Id, ct);
        var tried = await store.ListTriedCandidatesAsync(requestId, ct);
        if (tried.Count >= 2)
        {
            await CompleteWithoutAttemptAsync(request, SpecialistAttemptOutcome.TaskFailedUnknown, "Both submitted Check attempts failed.", ct);
            return;
        }
        var health = await store.FindHealthAsync(owner.Id, ct);
        // A recovered primary does not thrash a working fallback before its residence is up.
        var preferActive = health?.ActiveSince is DateTime since && time.GetUtcNow().UtcDateTime - since < TimeSpan.FromMinutes(5);
        var ordered = candidates.Where(c => pairs.Contains(new(c.AgentKind, c.ModelLevel)) && !tried.Contains(c.Id))
            .OrderBy(c => preferActive && c.Id == health!.ActiveCandidateId ? -1 : Array.IndexOf(pairs, new(c.AgentKind, c.ModelLevel)));
        var refusal = SpecialistAttemptOutcome.DeclaredButUnprovisioned;
        foreach (var candidate in ordered)
        {
            if (candidate.Status != StandingSpecialistCandidateStatus.Qualified || candidate.QualifiedAt is null) continue;
            var seat = await store.FindAgentAsync(candidate.PhysicalAgentId, ct);
            if (seat is null || !Guid.TryParse(seat.PersistentSessionId, out var sessionId)) continue;
            var session = await store.FindSessionAsync(sessionId, ct);
            if (session?.Status != SessionStatus.Running || candidate.SessionId != sessionId || candidate.SessionStartedAt != session.StartedAt) continue;
            if (await store.StartRefusalAsync(seat, settings.Value, ct) is not null) continue;
            if (await store.ClosesSeatAsync(seat.Id, ct)) continue;
            SpecialistExecutionEvidence? evidence;
            try
            {
                if (await availability.IsHeldAsync(candidate.AgentKind, candidate.ModelAlias, ct)) { refusal = SpecialistAttemptOutcome.Held; continue; }
                if (await quota.EvaluateAsync(seat.Kind, SubscriptionUsageKey.For(seat, seat.Kind), ct) is not null)
                { refusal = SpecialistAttemptOutcome.QuotaUnavailable; continue; }
                evidence = await evidenceReader.ReadAsync(seat, session, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Check eligibility could not be verified for candidate {CandidateId}", candidate.Id);
                refusal = SpecialistAttemptOutcome.Held; // unavailable evidence never authorizes work
                continue;
            }
            if (!Qualified(candidate, evidence)) continue;
            if (await store.IsWorkingAsync(sessionId, ct)) { refusal = SpecialistAttemptOutcome.Busy; continue; }
            if (await ClaimAsync(request, candidate, seat, session, evidence!, ct)) return;
            refusal = SpecialistAttemptOutcome.Busy;
        }
        await CompleteWithoutAttemptAsync(request, refusal, refusal == SpecialistAttemptOutcome.Busy
            ? "All qualified candidates are busy." : "No declared candidate is currently eligible for this Check.", ct);
    }

    private bool Qualified(StandingSpecialistCandidateState candidate, SpecialistExecutionEvidence? current)
    {
        if (current is null || candidate.Fingerprint != current.Fingerprint || candidate.CapabilityFingerprint != current.CapabilityFingerprint
            || candidate.MaxInputUtf8Bytes != current.MaxInputUtf8Bytes || candidate.QualificationEvidenceJson is null) return false;
        try
        {
            var qualification = JsonSerializer.Deserialize<SpecialistQualificationEvidence>(candidate.QualificationEvidenceJson);
            return qualification is not null && qualification.Fingerprint == current.Fingerprint && evidenceReader.Trusts(qualification);
        }
        catch (JsonException) { return false; }
    }

    private async Task<bool> ClaimAsync(SpecialistRequest expected, StandingSpecialistCandidateState selected,
        Agent seat, AgentSession session, SpecialistExecutionEvidence evidence, CancellationToken ct)
    {
        await using var transaction = await unitOfWork.BeginAsync(ct, joinExisting: false);
        await advisoryLocks.AcquireAsync("antiphon.capacity.counted-tasks", ct);
        await rowLocks.LockAsync<Agent>(expected.AgentId, ct);
        var request = await store.FindRequestTrackedRequiredAsync(expected.Id, ct);
        var candidate = await store.FindCandidateAsync(selected.Id, ct);
        var currentSeat = await store.FindAgentAsync(seat.Id, ct);
        var currentSession = await store.FindSessionAsync(session.Id, ct);
        var routing = await store.FindRoutingAsync(expected.AgentId, ct);
        var attempts = await store.ListAttemptsAsync(request.Id, ct);
        var now = time.GetUtcNow().UtcDateTime;
        var qualification = request.Purpose == SpecialistRequestPurpose.Qualification;
        var backlog = await store.CountBacklogAsync(expected.AgentId, ct);
        if (request.CompletedAt is not null || now >= request.DeadlineAt || attempts.Count >= 2
            || backlog >= Math.Max(1, settings.Value.CheckInterpreterMaxBacklog)
            || attempts.Any(a => a.CompletedAt == null || (!qualification && a.CandidateId == selected.Id))
            || candidate is not { Enabled: true }
            || candidate.Status != (qualification ? StandingSpecialistCandidateStatus.Qualifying : StandingSpecialistCandidateStatus.Qualified)
            || (qualification && (candidate.Id != request.QualificationCandidateId
                || candidate.ClaimedQualificationAuthorization != request.QualificationAuthorization))
            || candidate.Fingerprint != evidence.Fingerprint || candidate.QualificationAuthorization != selected.QualificationAuthorization
            || routing?.ConcurrencyToken != request.ConfigurationRevision || routing is { Enabled: false }
            || currentSeat is null || currentSeat.PersistentSessionId != seat.PersistentSessionId || currentSeat.UpdatedAt != seat.UpdatedAt
            || currentSession?.StartedAt != session.StartedAt || currentSession.Status != SessionStatus.Running
            || await store.StartRefusalAsync(currentSeat, settings.Value, ct) is not null
            || await store.HasActiveTaskAsync(seat.Id, ct)
            || await store.HasPendingMessageAsync(session.Id, ct))
        {
            store.Detach(request);
            return false;
        }
        var taskId = Guid.NewGuid();
        var deadline = request.DeadlineAt;
        if (qualification)
            deadline = new[] { deadline, now.AddSeconds(Math.Max(1, settings.Value.CheckInterpreterWaitSeconds)) }.Min();
        // A configured split is not measured calibration. No certificate means the primary
        // retains the full request budget (the observed normal tail exceeds thirty seconds).
        else if (attempts.Count == 0 && evidence.CertifiedFirstAttemptSeconds is int first
            && settings.Value.CheckInterpreterFirstAttemptSeconds == first)
            deadline = new[] { deadline, request.StartedAt.AddSeconds(first) }.Min();
        var goal = qualification ? JsonSerializer.Deserialize<SpecialistQualificationFixture[]>(request.Facts)![attempts.Count].Goal : request.Facts;
        var task = new AgentTask
        {
            Id = taskId, RootTaskId = taskId, Title = request.Title, Goal = goal,
            Kind = AgentTaskKind.Worker, Role = StandingSpecialistSeatPolicy.Role, AgentKind = seat.Kind, ModelLevel = seat.ModelLevel,
            SpecialistModelAlias = selected.ModelAlias, SpecialistModelId = seat.ModelId,
            SpecialistEffectiveModelId = session.EffectiveModelId, SpecialistSessionId = session.Id,
            SpecialistSessionStartedAt = session.StartedAt, SpecialistProfileRevisionId = session.TuiProfileRevisionId,
            // CARD-0644 D-9. Explicit Shared on the standing seat. A fresh Worktree default must not move this run.
            Workspace = WorkspaceMode.Shared, WorkingDirectory = seat.WorkingDirectory, AgentId = seat.Id, AgentName = seat.Name,
            Ephemeral = false, ReplyTo = AgentTaskReplyTo.None, Status = AgentTaskStatus.Queued, CreatedAt = now, ExecutionDeadlineAt = deadline,
            SpecialistInputPolicyJson = new SpecialistInputPolicy(1, taskId, session.Id, session.StartedAt, seat.Kind,
                DeliveryBackend.ModernConPty, evidence.MaxInputUtf8Bytes, evidence.CapabilityFingerprint).Serialize(),
        };
        store.Add(task);
        store.Add(new SpecialistAttempt
        {
            Id = Guid.NewGuid(), RequestId = request.Id, CandidateId = selected.Id, PhysicalAgentId = seat.Id,
            TaskId = taskId, Ordinal = attempts.Count + 1, SessionId = session.Id, SessionStartedAt = session.StartedAt,
            Fingerprint = evidence.Fingerprint, CapabilityFingerprint = evidence.CapabilityFingerprint, StartedAt = now, DeadlineAt = deadline,
        });
        store.Add(new AgentTaskEvent { Id = Guid.NewGuid(), AgentTaskId = taskId, Type = AgentTaskEventType.Created,
            ModelLevel = seat.ModelLevel, At = now, Detail = $"Check request {request.Id:D}, attempt {attempts.Count + 1}, {seat.Kind}/{seat.ModelLevel}/{selected.ModelAlias}." });
        request.Status = SpecialistRequestStatus.Running;
        await unitOfWork.SaveAsync(ct);
        await transaction.CommitAsync(ct);
        store.Detach(request);
        return true;
    }

    private async Task ObserveAttemptAsync(SpecialistRequest request, SpecialistAttempt attempt, CancellationToken ct)
    {
        var task = await store.FindTaskAsync(attempt.TaskId, ct);
        var seat = await store.FindAgentAsync(attempt.PhysicalAgentId, ct);
        var session = await store.FindSessionAsync(attempt.SessionId, ct);
        SpecialistExecutionEvidence? current = null;
        var evidenceUnavailable = false;
        try
        {
            if (seat is not null && session is not null) current = await evidenceReader.ReadAsync(seat, session, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Check execution evidence is temporarily unavailable for attempt {AttemptId}", attempt.Id);
            evidenceUnavailable = true;
        }
        var sameGeneration = seat?.PersistentSessionId == attempt.SessionId.ToString() && session?.StartedAt == attempt.SessionStartedAt
            && (current?.Fingerprint == attempt.Fingerprint || evidenceUnavailable);
        SpecialistAttemptVerdict? verdict;
        if (evidenceUnavailable) verdict = new(SpecialistAttemptOutcome.TaskFailedTransport, Reason: "Current execution evidence could not be read.");
        else if (!sameGeneration) verdict = new(SpecialistAttemptOutcome.IdentityMismatch, Reason: "The selected execution generation changed.");
        else if (task is null) verdict = new(SpecialistAttemptOutcome.TaskFailedUnknown, Reason: "The owned Check task is missing.");
        else
        {
            // A missing streamed row is not proof of missing input: pull the native transcript
            // before deciding delivery, timeout, tools or final-response absence.
            try { await runtime.CatchUpTranscriptAsync(attempt.SessionId, ct); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // HttpClient timeouts do not cancel the caller or stop the worker. Preserve
                // ownership and let the original deadline govern another observation.
                return;
            }
            var message = await store.FindLatestMessageAsync(task.Id, ct);
            var entries = SpecialistAttemptEvidence.ReadAfter(message) is long after
                ? await store.ReadTranscriptAsync(attempt.SessionId, after, ct)
                : [];
            verdict = SpecialistAttemptEvidence.Evaluate(attempt, task, message, entries, time.GetUtcNow().UtcDateTime);
        }
        if (verdict is null) return;
        await using var transaction = await unitOfWork.BeginAsync(ct, joinExisting: false);
        await rowLocks.LockAsync<Agent>(request.AgentId, ct);
        var liveRequest = await store.FindRequestTrackedRequiredAsync(request.Id, ct);
        var liveAttempt = await store.FindAttemptTrackedRequiredAsync(attempt.Id, ct);
        if (liveAttempt.CompletedAt is not null || liveRequest.CompletedAt is not null)
        { store.Detach(liveRequest); store.Detach(liveAttempt); return; }
        var now = time.GetUtcNow().UtcDateTime;
        // External reads precede the owner transaction. Recheck the database incarnation
        // after acquiring it so a concurrent restart/edit cannot publish an old win.
        var currentSeat = await store.FindAgentAsync(attempt.PhysicalAgentId, ct);
        var currentSession = await store.FindSessionAsync(attempt.SessionId, ct);
        sameGeneration &= currentSeat is not null && currentSession is not null
            && currentSeat.PersistentSessionId == seat?.PersistentSessionId && currentSeat.UpdatedAt == seat?.UpdatedAt
            && currentSession.StartedAt == session?.StartedAt && currentSession.Status == SessionStatus.Running
            && currentSession.EffectiveModelId == session?.EffectiveModelId
            && currentSession.TuiProfileRevisionId == session?.TuiProfileRevisionId
            && currentSession.CompactionRecoveryWatermark == session?.CompactionRecoveryWatermark;
        var owner = await store.FindAgentAsync(request.AgentId, ct);
        var routing = await store.FindRoutingAsync(request.AgentId, ct);
        var publicationAllowed = owner is not null && routing?.ConcurrencyToken == request.ConfigurationRevision
            && await store.StartRefusalAsync(owner, settings.Value, ct) is null;
        if (request.Purpose == SpecialistRequestPurpose.Check)
        {
            var checkedTask = await store.FindTaskAsync(request.CheckedTaskId, ct);
            publicationAllowed &= checkedTask is not null && Math.Max(1, checkedTask.CheckCount) == request.CheckNumber
                && !AgentTaskService.IsSettled(checkedTask.Status);
        }
        if (now >= attempt.DeadlineAt && verdict.Outcome == SpecialistAttemptOutcome.ValidReading)
            verdict = new(SpecialistAttemptOutcome.TimedOutAfterDispatch, Reason: "The reading arrived after its deadline.");
        liveAttempt.CompletedAt = now;
        liveAttempt.Outcome = verdict.Outcome;
        liveAttempt.Reason = verdict.Reason;
        liveAttempt.Reading = verdict.Reading;
        liveAttempt.PromptSequence = verdict.PromptSequence;
        liveAttempt.ReportSequence = verdict.ReportSequence;
        liveAttempt.CostUsd = task?.CostUsd ?? 0;
        var candidate = await store.FindCandidateTrackedAsync(attempt.CandidateId, ct);
        var qualification = request.Purpose == SpecialistRequestPurpose.Qualification;
        if (qualification && verdict.Outcome == SpecialistAttemptOutcome.ValidReading)
        {
            var fixtures = JsonSerializer.Deserialize<SpecialistQualificationFixture[]>(request.Facts)!;
            if (!SpecialistQualificationContract.Validate(fixtures[attempt.Ordinal - 1], verdict.Reading))
                verdict = verdict with { Outcome = SpecialistAttemptOutcome.InvalidReading, Reading = null,
                    Reason = "Qualification reading did not explain the current fixture's evidence." };
            liveAttempt.Outcome = verdict.Outcome;
            liveAttempt.Reading = verdict.Reading;
            liveAttempt.Reason = verdict.Reason;
        }
        var validBatch = false;
        SpecialistQualificationEvidence? batchEvidence = null;
        if (qualification && attempt.Ordinal == 2 && verdict.Outcome == SpecialistAttemptOutcome.ValidReading && current is not null)
        {
            var first = await store.FindFirstAttemptAsync(request.Id, ct);
            var fixtures = JsonSerializer.Deserialize<SpecialistQualificationFixture[]>(request.Facts)!;
            if (first?.Outcome == SpecialistAttemptOutcome.ValidReading && first.Fingerprint == current.Fingerprint)
            {
                batchEvidence = new(current.Fingerprint, current.Provenance, [first.TaskId, attempt.TaskId], fixtures.Select(f => f.Nonce).ToArray());
                validBatch = evidenceReader.Trusts(batchEvidence);
            }
            if (!validBatch)
                verdict = verdict with { Outcome = SpecialistAttemptOutcome.InvalidReading, Reading = null,
                    Reason = "Qualification evidence has no trusted current provider provenance." };
        }
        if (candidate is not null)
        {
            var decision = SpecialistFailurePolicy.Evaluate(validBatch ? SpecialistAttemptOutcome.ValidQualificationBatch : verdict.Outcome, candidate.TransientFailures,
                settings.Value.CheckInterpreterTransientFailureThreshold,
                publicationAllowed && (!qualification || verdict.Outcome != SpecialistAttemptOutcome.ValidReading || validBatch)
                    && sameGeneration && candidate.Fingerprint == attempt.Fingerprint
                    && candidate.SessionStartedAt == attempt.SessionStartedAt, true);
            candidate.TransientFailures = decision.TransientFailures;
            if (decision.Quarantine)
            {
                candidate.Status = StandingSpecialistCandidateStatus.Quarantined;
                candidate.QualifiedAt = null;
                candidate.Reason = verdict.Reason;
            }
            candidate.UpdatedAt = now;
        }
        if (qualification)
        {
            var authorized = publicationAllowed && sameGeneration && candidate is { Enabled: true }
                && candidate.Fingerprint == attempt.Fingerprint && candidate.SessionStartedAt == attempt.SessionStartedAt
                && candidate.QualificationAuthorization == request.QualificationAuthorization
                && candidate.ClaimedQualificationAuthorization == request.QualificationAuthorization;
            if (authorized && validBatch && now < request.DeadlineAt)
            {
                candidate!.Status = StandingSpecialistCandidateStatus.Qualified;
                candidate.QualifiedAt = now;
                candidate.QualificationEvidenceJson = JsonSerializer.Serialize(batchEvidence);
                candidate.Reason = "Two current-generation semantic qualification fixtures passed; awaiting a real Check.";
                liveRequest.Status = SpecialistRequestStatus.Succeeded;
                liveRequest.Outcome = SpecialistAttemptOutcome.ValidQualificationBatch;
                liveRequest.CompletedAt = now;
            }
            else if (!authorized || verdict.Outcome != SpecialistAttemptOutcome.ValidReading || now >= request.DeadlineAt)
            {
                liveRequest.Status = authorized ? SpecialistRequestStatus.Failed : SpecialistRequestStatus.Canceled;
                liveRequest.Outcome = authorized ? verdict.Outcome : SpecialistAttemptOutcome.Disabled;
                liveRequest.Reason = verdict.Reason;
                liveRequest.CompletedAt = now;
                if (candidate is { Status: StandingSpecialistCandidateStatus.Qualifying })
                {
                    candidate.Status = StandingSpecialistCandidateStatus.Unqualified;
                    candidate.QualifiedAt = null;
                    candidate.Reason = "Qualification failed; awaiting authorized revalidate. " + verdict.Reason;
                }
            }
        }
        else if (publicationAllowed && sameGeneration && verdict.Outcome == SpecialistAttemptOutcome.ValidReading && now < request.DeadlineAt
            && candidate is { Enabled: true, Status: StandingSpecialistCandidateStatus.Qualified }
            && candidate.Fingerprint == attempt.Fingerprint && candidate.SessionStartedAt == attempt.SessionStartedAt)
        {
            liveRequest.WinnerAttemptId = attempt.Id;
            liveRequest.Reading = verdict.Reading;
            liveRequest.Status = SpecialistRequestStatus.Succeeded;
            liveRequest.Outcome = verdict.Outcome;
            liveRequest.CompletedAt = now;
        }
        else if (!publicationAllowed || now >= request.DeadlineAt)
        {
            liveRequest.Status = publicationAllowed ? SpecialistRequestStatus.Expired : SpecialistRequestStatus.Canceled;
            liveRequest.Outcome = publicationAllowed ? verdict.Outcome : SpecialistAttemptOutcome.Disabled;
            liveRequest.Reason = verdict.Reason;
            liveRequest.CompletedAt = now;
        }
        liveAttempt.Outcome = verdict.Outcome;
        liveAttempt.Reading = verdict.Reading;
        liveAttempt.Reason = verdict.Reason;
        await CancelUnsubmittedAsync(attempt.TaskId, now, ct);
        await unitOfWork.SaveAsync(ct);
        await transaction.CommitAsync(ct);
        store.Detach(liveRequest);
        store.Detach(liveAttempt);
        if (candidate is not null) store.Detach(candidate);
        await PublishChangedAsync(request.AgentId, ct);
    }

    private async Task CompleteWithoutAttemptAsync(SpecialistRequest request, SpecialistAttemptOutcome outcome, string reason, CancellationToken ct)
    {
        await using var transaction = await unitOfWork.BeginAsync(ct, joinExisting: false);
        await rowLocks.LockAsync<Agent>(request.AgentId, ct);
        if (await store.HasPendingAttemptAsync(request.Id, ct)) return;
        var now = time.GetUtcNow().UtcDateTime;
        await store.CompleteRequestAsync(request, outcome, reason, now, ct);
        if (request.Purpose == SpecialistRequestPurpose.Qualification)
            await store.ResetFailedQualificationAsync(request, reason, ct);
        await transaction.CommitAsync(ct);
    }

    public async Task CancelAsync(Guid requestId, SpecialistAttemptOutcome outcome, CancellationToken ct)
    {
        var request = await store.FindRequestRequiredAsync(requestId, ct);
        await using var transaction = await unitOfWork.BeginAsync(ct, joinExisting: false);
        await rowLocks.LockAsync<Agent>(request.AgentId, ct);
        var now = time.GetUtcNow().UtcDateTime;
        var canceled = await store.CancelRequestAsync(requestId, outcome, now, ct);
        if (canceled == 0) { await transaction.CommitAsync(ct); return; }
        var tasks = await store.ListPendingTaskIdsAsync(requestId, ct);
        foreach (var taskId in tasks) await CancelUnsubmittedAsync(taskId, now, ct);
        await store.CancelAttemptsAsync(requestId, outcome, now, ct);
        if (request.Purpose == SpecialistRequestPurpose.Qualification)
            await store.ResetCanceledQualificationAsync(request, ct);
        await transaction.CommitAsync(ct);
    }

    private async Task CancelUnsubmittedAsync(Guid taskId, DateTime now, CancellationToken ct)
    {
        await store.CancelQueuedTaskAsync(taskId, now, ct);
        await store.CancelUnsubmittedMessageAsync(taskId, now, ct);
    }

    private async Task PublishChangedAsync(Guid ownerId, CancellationToken ct)
    {
        try { await events.PublishToAllAsync("AgentChanged", new { agentId = ownerId }, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { logger.LogWarning(ex, "Specialist transition for {AgentId} committed; notification failed", ownerId); }
    }
}
