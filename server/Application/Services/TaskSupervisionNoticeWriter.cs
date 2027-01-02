using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

/// <summary>The failure transaction owns this debt, independently of caller completion.</summary>
internal static class TaskSupervisionNoticeWriter
{
    internal static async Task RecordFailureAsync(ITaskSupervisionNoticeWriterStore store, AgentTask task,
        AgentTaskEvent failed, DateTime now, bool historical, bool reported, CancellationToken ct)
    {
        if (await store.HasFailureNoticeAsync(task.Id, task.Attempt, failed.Id, ct)) return;
        var session = task.AgentSessionId is { } sid ? await store.FindSessionAsync(sid, ct) : null;
        var parent = task.ParentSessionId is { } pid ? await store.FindSessionAsync(pid, ct) : null;
        var parentGeneration = historical
            ? await store.FindCeilingParentGenerationAsync(task.Id, task.Attempt, task.ParentSessionId, ct)
            : parent?.StartedAt;
        // New saves follow their existing generation-fenced writer. Old rows must carry an
        // original accepted coordinate; the current session row alone cannot reconstruct one.
        DateTime? generation = historical
            ? task.CeilingHoldAttempt == task.Attempt && task.CeilingHoldSessionId == task.AgentSessionId
                && task.CeilingHoldDispatchedAt == task.DispatchedAt ? task.CeilingHoldSessionStartedAt : null
            : store.RuntimeActionFenceGeneration ?? (session is { } known && known.StartedAt != default ? known.StartedAt : null);
        var frontier = session is null ? 0
            : await store.MaxTranscriptSequenceAsync(session.Id, historical, failed.At, ct) ?? 0;
        var id = Guid.NewGuid();
        var why = task.FailureReason ?? failed.Detail;
        if (why.Length > 600) why = why[..600] + "…";
        var body = $"[task-supervision:{id:D}] {DelegationReportFormatter.TaskMarker(task.Id)}\n"
            + $"task={task.Id:D}; attempt={task.Attempt}; session={task.AgentSessionId}; generation={generation:O}; failure-event={failed.Id:D}\n"
            + $"Why Failed: {why}\nYour task is Failed. Stop starting further work, preserve/push your authorized work, "
            + "and return a complete report. That report is evidence for triage; it will not automatically change "
            + "this Failed outcome or launch a next stage.";
        // Only settlement knows that this attempt returned a report. Retry keeps the previous result.
        // Preserve the failure identity and independent late-report watch in either case.
        var reason = generation is null ? "legacy_identity_unknown" : task.AgentSessionId is null ? "no_accepted_session"
            : reported ? "delegate_already_reported"
            : session is { EndedAt: not null } && session.Status is SessionStatus.Stopped or SessionStatus.Failed
                ? "session_exit_recorded" : null;
        store.Add(new TaskSupervisionNotice
        {
            Id = id, TaskId = task.Id, Attempt = task.Attempt, SourceEventId = failed.Id,
            Purpose = TaskSupervisionNoticePurpose.FailureDelegate, SessionId = task.AgentSessionId,
            SessionStartedAt = generation, DispatchedAt = task.DispatchedAt,
            ParentSessionId = task.ParentSessionId, ParentStartedAt = parentGeneration,
            RecipientSessionId = task.AgentSessionId, RecipientStartedAt = generation,
            RecipientFloor = frontier, FailureFrontier = frontier,
            ReportFloor = task.RepliedAtSequence ?? 0, ScanFrontier = frontier,
            Body = body, Digest = DelegationNoteDigest.Compute(body), CreatedAt = now,
            State = reason is null ? TaskSupervisionNoticeState.Pending : TaskSupervisionNoticeState.NotApplicable,
            ReasonCode = reason,
            ReportWatchClosedAt = generation is null ? now : null,
            ReportWatchCloseReason = generation is null ? "legacy_identity_unknown" : null,
            NextReportScanAt = generation is null ? DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc) : now,
            NextAttemptAt = generation is null ? DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc) : now,
        });
    }

    internal static Task RecordFailureAsync(ITaskSupervisionNoticeWriterStore store, AgentTask task,
        AgentTaskEvent failed, DateTime now, CancellationToken ct) =>
        RecordFailureAsync(store, task, failed, now, historical: false, reported: false, ct);
}
