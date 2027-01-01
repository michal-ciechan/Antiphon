using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-0079 legacy Check publication. Capture freezes identity; Produce commits
/// the body, Check event and outbox together. A Produced row never re-renders.
/// </summary>
public sealed class LegacyCheckNotePublicationService
{
    private readonly ILegacyCheckNotePublicationStore _store;
    private readonly IUnitOfWork _unitOfWork;
    private readonly TimeProvider _time;
    private readonly AgentTaskLandNotificationService? _notifications;
    private readonly CheckCompactionBoundary _boundary;
    private readonly DelegationSettings _settings;

    public LegacyCheckNotePublicationService(
        ILegacyCheckNotePublicationStore store,
        IUnitOfWork unitOfWork,
        TimeProvider time,
        AgentTaskLandNotificationService? notifications = null,
        CheckCompactionBoundary? boundary = null,
        IOptions<DelegationSettings>? settings = null)
    {
        _store = store;
        _unitOfWork = unitOfWork;
        _time = time;
        _notifications = notifications;
        _boundary = boundary ?? new CheckCompactionBoundary();
        _settings = settings?.Value ?? new DelegationSettings();
    }

    public enum PublishResult { NotAssociated, Published, Suppressed }

    public async Task<PublishResult> TryPublishAsync(
        AgentTask checkedTask,
        int checkNumber,
        string body,
        string? eventDetail,
        Guid? interpretationTaskId,
        bool suppress,
        string? suppressionReason,
        CancellationToken ct,
        Guid? associatedRecoveryId = null)
    {
        if (associatedRecoveryId is not Guid recoveryId)
            return PublishResult.NotAssociated;
        if (checkedTask.DispatchedAt is not DateTime dispatched || interpretationTaskId is not Guid runId)
            return PublishResult.NotAssociated;
        if (checkedTask.ParentSessionId is not Guid parent)
            return PublishResult.NotAssociated;

        var run = await _store.FindTaskAsync(runId, ct);
        if (run?.AgentId is not Guid seat || run.AgentSessionId is not Guid interpreterSession)
            return PublishResult.NotAssociated;
        var session = await _store.FindSessionAsync(interpreterSession, ct);
        if (session is null)
            return PublishResult.NotAssociated;
        var generation = SessionGeneration.Normalize(session.StartedAt);
        var episode = await _store.FindAwaitingRecoveryAsync(recoveryId, seat, interpreterSession, generation, ct);
        if (episode is null)
            return PublishResult.NotAssociated;

        var attempt = checkedTask.Attempt;
        var dispatchedAt = SessionGeneration.Normalize(dispatched);
        var existing = await _store.FindExecutionAsync(checkedTask.Id, attempt, dispatchedAt, checkNumber, ct);
        var publication = existing ?? await CaptureAsync(
            checkedTask, attempt, dispatchedAt, checkNumber, episode, interpreterSession, generation, parent, runId,
            run.Status == AgentTaskStatus.Succeeded ? run.Result : null, ct);
        if (publication is null)
            return PublishResult.NotAssociated;
        if (publication.State == LegacyCheckNoteState.Produced)
            return PublishResult.Published;
        if (publication.State == LegacyCheckNoteState.Suppressed)
            return PublishResult.Suppressed;

        await ProduceAsync(publication, body, eventDetail, suppress, suppressionReason, ct);
        return suppress ? PublishResult.Suppressed : PublishResult.Published;
    }

    public async Task<LegacyCheckNotePublication?> CaptureOnceAsync(
        AgentTask checkedTask,
        int attempt,
        DateTime dispatchedAt,
        int checkNumber,
        CheckCompactionRecovery episode,
        Guid interpreterSessionId,
        DateTime interpreterGeneration,
        Guid parentSessionId,
        Guid interpretationTaskId,
        Func<CancellationToken, Task>? probe,
        CancellationToken ct)
    {
        var existing = await _store.FindExecutionAsync(checkedTask.Id, attempt, dispatchedAt, checkNumber, ct);
        if (existing is not null)
            return existing;
        if (probe is not null)
            await probe(ct);
        return await CaptureAsync(
            checkedTask, attempt, dispatchedAt, checkNumber, episode, interpreterSessionId,
            interpreterGeneration, parentSessionId, interpretationTaskId, null, ct);
    }

    public async Task<LegacyCheckNotePublication?> CaptureAsync(
        AgentTask checkedTask,
        int attempt,
        DateTime dispatchedAt,
        int checkNumber,
        CheckCompactionRecovery episode,
        Guid interpreterSessionId,
        DateTime interpreterGeneration,
        Guid parentSessionId,
        Guid interpretationTaskId,
        string? interpretationResult,
        CancellationToken ct)
    {
        await _store.ReloadTaskAsync(checkedTask, ct);
        if (checkedTask.Attempt != attempt
            || checkedTask.CheckCount != checkNumber
            || checkedTask.DispatchedAt is not DateTime dispatched
            || !SessionGeneration.Equal(SessionGeneration.Normalize(dispatched), dispatchedAt))
            return null;

        var now = UtcNow();
        var publication = new LegacyCheckNotePublication
        {
            Id = Guid.NewGuid(),
            CheckedTaskId = checkedTask.Id,
            CheckedTaskAttempt = attempt,
            CheckedTaskDispatchedAt = dispatchedAt,
            CheckNumber = checkNumber,
            RecoveryId = episode.Id,
            PhysicalAgentId = episode.PhysicalAgentId,
            InterpreterSessionId = interpreterSessionId,
            InterpreterAcceptedStartedAt = interpreterGeneration,
            ParentSessionId = parentSessionId,
            CapturedAt = now,
            FactsSnapshotJson = JsonSerializer.Serialize(new { checkNumber, checkedTask.Id }),
            RenderContextJson = JsonSerializer.Serialize(new { parentSessionId }),
            InterpretationTaskId = interpretationTaskId,
            InterpretationSnapshotJson = CheckInterpretationValidator.FirstValidReading(interpretationResult),
            InterpretationDeadlineAt = now.AddSeconds(Math.Max(1, _settings.CheckInterpreterWaitSeconds)),
            State = LegacyCheckNoteState.Captured,
            SourceEventId = Guid.NewGuid(),
            NotificationId = Guid.NewGuid(),
            NextAttemptAt = now,
        };
        _store.AddPublication(publication);
        await _unitOfWork.SaveAsync(ct);
        await _boundary.ReachedAsync("legacy-capture-committed", publication.Id, ct);
        return publication;
    }

    public async Task ProduceAsync(
        LegacyCheckNotePublication publication,
        string body,
        string? eventDetail,
        bool suppress,
        string? suppressionReason,
        CancellationToken ct,
        ISet<Guid>? busySessions = null)
    {
        await _store.ReloadPublicationAsync(publication, ct);
        if (publication.State == LegacyCheckNoteState.Produced)
            return;
        if (publication.State == LegacyCheckNoteState.Suppressed)
            return;

        var canonical = Canonical(body);
        var now = UtcNow();
        var detail = eventDetail ?? canonical;
        _store.AddEvent(new AgentTaskEvent
        {
            Id = publication.SourceEventId,
            AgentTaskId = publication.CheckedTaskId,
            Type = AgentTaskEventType.Check,
            Detail = detail.Length <= 4000 ? detail : detail[..4000],
            At = now,
        });
        if (suppress)
        {
            publication.State = LegacyCheckNoteState.Suppressed;
            publication.SuppressionReason = suppressionReason;
            publication.SuppressedAt = now;
            publication.EventDetail = detail;
        }
        else
        {
            var digest = DelegationNoteDigest.Compute(canonical);
            publication.State = LegacyCheckNoteState.Produced;
            publication.ProducedAt = now;
            publication.Body = canonical;
            publication.ContentDigest = digest;
            publication.EventDetail = detail;
            _store.AddNotification(new AgentTaskLandNotification
            {
                Id = publication.NotificationId,
                IsLegacy = false,
                TaskId = publication.CheckedTaskId,
                SourceEventId = publication.SourceEventId,
                Kind = LandNotificationKind.LegacyCheckNote,
                ReplyTo = AgentTaskReplyTo.Session,
                ParentSessionId = publication.ParentSessionId,
                Body = canonical,
                ContentDigest = digest,
                CreatedAt = now,
                NextAttemptAt = now,
                State = LandNotificationState.Queued,
            });
        }

        publication.ConcurrencyToken = Guid.NewGuid();
        await _boundary.ReachedAsync("legacy-before-produce-commit", publication.Id, ct);
        await _unitOfWork.SaveAsync(ct);
        await _boundary.ReachedAsync("legacy-note-produced", publication.Id, ct);
        if (publication.State == LegacyCheckNoteState.Produced && _notifications is not null)
            await _notifications.ReconcileAsync(publication.NotificationId, ct, busySessions);
    }

    public async Task BindInterpretationAsync(Guid publicationId, CancellationToken ct)
    {
        var publication = await _store.GetPublicationAsync(publicationId, ct);
        if (publication.State != LegacyCheckNoteState.Captured)
            return;
        if (publication.InterpretationTaskId is Guid linked
            && await _store.TaskExistsAsync(linked, ct))
        {
            await _boundary.ReachedAsync("legacy-run-link-committed", publication.Id, ct);
            return;
        }

        if (!await AdmissionStillHoldsAsync(publication, ct) || !ChecksEnabled())
            return;
        if (UtcNow() >= publication.InterpretationDeadlineAt)
            return;

        var now = UtcNow();
        var runId = Guid.NewGuid();
        var deadline = publication.InterpretationDeadlineAt;
        _store.AddTask(new AgentTask
        {
            Id = runId,
            RootTaskId = runId,
            Title = "captured check",
            Goal = "interpret the captured observation",
            Role = StandingSpecialistSeatPolicy.Role,
            Kind = AgentTaskKind.Worker,
            Status = AgentTaskStatus.Queued,
            // CARD-0644 D-9. The captured interpreter stays on its standing seat. Workspace is
            // explicit Shared so a fresh Worktree default cannot move this row.
            Workspace = WorkspaceMode.Shared,
            AgentId = publication.PhysicalAgentId,
            AgentSessionId = publication.InterpreterSessionId,
            WorkingDirectory = "",
            CreatedAt = now,
        });
        _store.AddEvent(new AgentTaskEvent
        {
            Id = Guid.NewGuid(),
            AgentTaskId = runId,
            Type = AgentTaskEventType.Created,
            Detail = "captured interpretation",
            At = now,
        });
        publication.InterpretationTaskId = runId;
        publication.InterpretationDeadlineAt = deadline;
        publication.ConcurrencyToken = Guid.NewGuid();
        await _unitOfWork.SaveAsync(ct);
        await _boundary.ReachedAsync("legacy-run-link-committed", publication.Id, ct);
    }

    public async Task SelectOutcomeAsync(Guid publicationId, string snapshot, CancellationToken ct)
    {
        var publication = await _store.GetPublicationAsync(publicationId, ct);
        await _store.ReloadPublicationAsync(publication, ct);
        if (!string.IsNullOrEmpty(publication.InterpretationSnapshotJson))
            return;
        await SaveSelectionAsync(publication, snapshot, ct);
    }

    private async Task<bool> SaveSelectionAsync(LegacyCheckNotePublication publication, string? snapshot, CancellationToken ct)
    {
        publication.InterpretationSnapshotJson = snapshot;
        publication.ConcurrencyToken = Guid.NewGuid();
        await _boundary.ReachedAsync("legacy-outcome-selected", publication.Id, ct);
        if (await _store.TrySaveSelectionAsync(ct))
            return true;
        _unitOfWork.Discard();
        return false;
    }

    public async Task<string?> ConflictingReplayAsync(
        Guid publicationId, string? body, int? checkNumber, int? attempt, DateTime? dispatchedAt, CancellationToken ct)
    {
        var publication = await _store.GetPublicationSnapshotAsync(publicationId, ct);
        var canonical = body is null ? null : Canonical(body);
        var changed = (checkNumber is int number && number != publication.CheckNumber)
            || (attempt is int nextAttempt && nextAttempt != publication.CheckedTaskAttempt)
            || (dispatchedAt is DateTime dispatched
                && !SessionGeneration.Equal(dispatched, publication.CheckedTaskDispatchedAt))
            || (canonical is not null && publication.Body is not null && canonical != publication.Body);
        return changed ? "conflict" : null;
    }

    /// <param name="busySessions">
    /// CARD-1705: the hosted scan's per-pass busy set. The produced note is committed Queued before its
    /// inline enqueue, so a caller whose queue lock stays held keeps the note for a later pass.
    /// </param>
    public async Task RecoverCapturedAsync(Guid publicationId, CancellationToken ct, ISet<Guid>? busySessions = null)
    {
        await _boundary.ReachedAsync("legacy-captured-scan", publicationId, ct);
        var publication = await _store.FindPublicationAsync(publicationId, ct);
        if (publication is null || publication.State != LegacyCheckNoteState.Captured)
            return;

        const string degraded = "Captured check could not be interpreted.";
        if (publication.InterpretationTaskId is Guid runId)
        {
            var run = await _store.FindTaskAsync(runId, ct);
            if (run?.Status != AgentTaskStatus.Succeeded)
                return;

            // Older captures may have saved the entire report or only linked the run.
            // A lost selection race leaves the winning snapshot for the next scan.
            var snapshot = publication.InterpretationSnapshotJson;
            var reading = CheckInterpretationValidator.FirstValidReading(snapshot ?? run.Result);
            if (snapshot != reading && !await SaveSelectionAsync(publication, reading, ct))
                return;
            await ProduceAsync(publication, reading ?? degraded, reading is null ? "degraded" : "recovered",
                false, null, ct, busySessions);
            return;
        }

        if (!ChecksEnabled() || UtcNow() >= publication.InterpretationDeadlineAt || !await AdmissionStillHoldsAsync(publication, ct))
        {
            await ProduceAsync(publication, degraded, "degraded", false, null, ct, busySessions);
            return;
        }
    }

    private bool ChecksEnabled() => _settings.Enabled && _settings.CheckEnabled && _settings.CheckInterpreterEnabled;

    private async Task<bool> AdmissionStillHoldsAsync(LegacyCheckNotePublication publication, CancellationToken ct)
    {
        var session = await _store.FindSessionAsync(publication.InterpreterSessionId, ct);
        return session is not null
            && SessionGeneration.Equal(session.StartedAt, publication.InterpreterAcceptedStartedAt);
    }

    private static string Canonical(string body) =>
        body.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Trim();

    private DateTime UtcNow()
    {
        var now = _time.GetUtcNow().UtcDateTime;
        return now.Kind == DateTimeKind.Utc ? now : DateTime.SpecifyKind(now, DateTimeKind.Utc);
    }
}
