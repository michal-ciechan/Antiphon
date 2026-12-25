using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class CallerWakeStore(AppDbContext db) : ICallerWakeStore
{
    public Task<Agent?> FindAgentAsync(Guid agentId, CancellationToken ct) =>
        db.Agents.AsNoTracking().SingleOrDefaultAsync(a => a.Id == agentId, ct);

    public Task<AgentSession?> FindStandingSessionAsync(Guid sessionId, string hash, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().SingleOrDefaultAsync(s =>
            s.Id == sessionId && s.DelegationTokenHash == hash && s.Status == SessionStatus.Running, ct);

    public Task<AgentSession?> FindTaskSessionAsync(Guid agentId, string hash, CancellationToken ct)
    {
        var ownSessions = db.AgentTasks.Where(t => t.TokenHash == hash && t.AgentId == agentId
            && t.Kind == AgentTaskKind.Orchestrator
            && (t.Status == AgentTaskStatus.Dispatched || t.Status == AgentTaskStatus.Working))
            .Select(t => t.AgentSessionId);
        return db.AgentSessions.AsNoTracking().SingleOrDefaultAsync(s =>
            ownSessions.Contains(s.Id) && s.Status == SessionStatus.Running, ct);
    }

    public Task<bool> IsStandingOrchestratorAsync(Guid agentId, string bundle, AgentTaskRole specialistRole, CancellationToken ct) =>
        StandingOrchestrators(db, bundle, specialistRole).AnyAsync(a => a.Id == agentId, ct);

    public async Task<long> LastSequenceAsync(Guid sessionId, CancellationToken ct) =>
        await db.TranscriptEntries.Where(e => e.AgentSessionId == sessionId).MaxAsync(e => (long?)e.Sequence, ct) ?? 0;

    public Task<bool> HasTurnEndAsync(Guid sessionId, DateTime started, CancellationToken ct) =>
        db.TranscriptEntries.AnyAsync(e => e.AgentSessionId == sessionId
            && e.Kind == TranscriptKinds.TurnEnd && (e.Timestamp ?? e.CreatedAt) >= started, ct);

    public async Task<bool> IsWorkingAsync(Guid sessionId, CancellationToken ct) =>
        (await TranscriptWorkingStateQuery.ReadAsync(db, [sessionId], ct, "callerwakeservice.pollasync"))[sessionId];

    // CARD-2382. The horizon applies to the listing only: OwedReports (and the attention feed)
    // keep every unread report. The remainder count runs only when something is listed, so the
    // idle poll with nothing to list costs no extra statement.
    public async Task<OwedReportPage> ListOwedReportsAsync(DateTime cutoff, DateTime horizon, Guid sessionId, CancellationToken ct)
    {
        var ids = await OwedReports(db, cutoff, sessionId).Where(t => t.CompletedAt >= horizon)
            .OrderBy(t => t.CompletedAt).ThenBy(t => t.Id).Select(t => t.Id).Take(16).ToListAsync(ct);
        if (ids.Count == 0) return new([], 0);
        // A receipt between the two statements can lower the total; never report a negative remainder.
        return new(ids, Math.Max(0, await OwedReports(db, cutoff, sessionId).CountAsync(ct) - ids.Count));
    }

    public Task<KeepSixOrchestrator?> FindReminderAsync(Guid agentId, Guid sessionId, DateTime now, DateTime cutoff,
        string noteHeader, CancellationToken ct) =>
        EligibleReminder(agentId, sessionId, now, cutoff, noteHeader).AsNoTracking().SingleOrDefaultAsync(ct);

    public Task<int> ClaimReminderAsync(Guid agentId, Guid sessionId, DateTime now, DateTime cutoff, string noteHeader,
        Guid? outstandingMessageId, long revision, long observed, CancellationToken ct) =>
        EligibleReminder(agentId, sessionId, now, cutoff, noteHeader)
            .Where(r => r.OutstandingMessageId == outstandingMessageId && r.Revision == revision
                && !db.TranscriptEntries.Any(e => e.AgentSessionId == sessionId && e.Sequence > observed))
            .ExecuteUpdateAsync(setters => setters.SetProperty(r => r.LastReminderEnqueuedAt, now), ct);

    public Task<bool> HasTranscriptAfterAsync(Guid sessionId, long observed, CancellationToken ct) =>
        db.TranscriptEntries.AnyAsync(e => e.AgentSessionId == sessionId && e.Sequence > observed, ct);

    public Task<bool> IsCurrentSessionAsync(Guid sessionId, DateTime started, CancellationToken ct) =>
        db.AgentSessions.AnyAsync(s => s.Id == sessionId && s.Status == SessionStatus.Running && s.StartedAt == started, ct);

    private IQueryable<KeepSixOrchestrator> EligibleReminder(Guid agentId, Guid sessionId, DateTime now, DateTime cutoff, string noteHeader)
    {
        // Only the job creates a reminder. Native delivery can repeat that same outstanding
        // reminder when terminal input was withheld and its durable interval has elapsed.
        return db.KeepSixOrchestrators.Where(r => r.AgentId == agentId && r.Enabled
            && (r.HoldUntil == null || r.HoldUntil <= now)
            && r.LastReminderEnqueuedAt <= cutoff && (r.LastAcknowledgedAt == null || r.LastAcknowledgedAt <= cutoff)
            && db.SessionQueuedMessages.Any(m => m.Id == r.OutstandingMessageId && m.AgentSessionId == sessionId
                && m.NoteHeader == noteHeader && m.Origin == QueuedMessageOrigin.System
                && m.Status == QueuedMessageStatus.Pending && m.WithholdCount > 0));
    }

    internal static IQueryable<Agent> StandingOrchestrators(AppDbContext db, string bundle, AgentTaskRole specialistRole)
    {
        var bundleIds = db.AgentBundleAttachments.AsNoTracking()
            .Where(attachment => attachment.BundleKey == bundle)
            .Select(attachment => attachment.AgentId);
        return db.Agents.AsNoTracking()
            .Where(agent => bundleIds.Contains(agent.Id) && !agent.IsPoolDelegate)
            .Where(agent => agent.StandingSpecialistRole == null
                || agent.StandingSpecialistRole != specialistRole);
    }

    internal static IQueryable<AgentTask> OwedReports(AppDbContext db, DateTime cutoff, Guid? callerId = null)
    {
        var candidates = db.AgentTasks.AsNoTracking().Where(AgentTaskRoles.NotSpecialist)
            .Where(t => t.ReplyTo == AgentTaskReplyTo.Session && t.ParentSessionId != null
                && t.Result != null && t.Result != "" && t.CompletedAt <= cutoff
                && (t.Status == AgentTaskStatus.Succeeded || t.Status == AgentTaskStatus.Failed
                    || t.Status == AgentTaskStatus.Blocked || t.Status == AgentTaskStatus.Canceled)
                && (t.ReceivedReportCompletedAt == null || t.ReceivedReportCompletedAt != t.CompletedAt
                    || t.ReceivedReportSessionId != t.ParentSessionId));
        if (callerId is Guid id) candidates = candidates.Where(t => t.ParentSessionId == id);
        else
        {
            var running = db.AgentSessions.Where(s => s.Status == SessionStatus.Running).Select(s => s.Id);
            candidates = candidates.Where(t => running.Contains(t.ParentSessionId!.Value));
        }

        // Only observations belonging to this settlement can close it. A task may have
        // returned Blocked, received a Reply and produced a different final report.
        // A Canceled row is the exception: it is not a new report when its current Result
        // was already confirmed. N is a confirmed TaskCompletion whose snapshot rawResult
        // equals Result, even when the source event is older than CompletedAt. P is a parent
        // receipt of the prior Blocked, Completed or Failed settlement with no later one of
        // those before the cancel. A Replied event is not a settlement. A malformed snapshot
        // is not N: the cast runs only in the true branch of the validity guard.
        var confirmedIdentical = ConfirmedIdenticalSnapshots(db);
        return candidates.Where(t => !db.AgentTaskLandNotifications.Any(n =>
            n.TaskId == t.Id && n.ParentSessionId == t.ParentSessionId
            && n.Kind == LandNotificationKind.TaskCompletion && db.AgentTaskEvents.Any(e =>
                e.Id == n.SourceEventId && e.AgentTaskId == t.Id && e.At == t.CompletedAt) && n.ConfirmedAt != null && n.ConfirmingPromptSequence != null)
            && !(t.Status == AgentTaskStatus.Canceled && (
                confirmedIdentical.Any(n => n.TaskId == t.Id && n.ParentSessionId == t.ParentSessionId
                    && n.Kind == LandNotificationKind.TaskCompletion
                    && n.ConfirmedAt != null && n.ConfirmingPromptSequence != null)
                || (t.ReceivedReportSessionId == t.ParentSessionId
                    && db.AgentTaskEvents.Any(e => e.AgentTaskId == t.Id && e.At == t.ReceivedReportCompletedAt
                        && (e.Type == AgentTaskEventType.Blocked || e.Type == AgentTaskEventType.Completed
                            || e.Type == AgentTaskEventType.Failed))
                    && !db.AgentTaskEvents.Any(e => e.AgentTaskId == t.Id
                        && (e.Type == AgentTaskEventType.Blocked || e.Type == AgentTaskEventType.Completed
                            || e.Type == AgentTaskEventType.Failed)
                        && e.At > t.ReceivedReportCompletedAt && e.At < t.CompletedAt)))));
    }

    // Server-side only. pg_input_is_valid guards the jsonb cast; CASE does not evaluate
    // the cast when the guard is false, so a null, empty or invalid snapshot cannot abort the wake.
    private static IQueryable<AgentTaskLandNotification> ConfirmedIdenticalSnapshots(AppDbContext db) =>
        db.AgentTaskLandNotifications.FromSqlRaw(
            """
            SELECT n.*
            FROM "AgentTaskLandNotifications" AS n
            INNER JOIN "AgentTasks" AS t ON t."Id" = n."TaskId"
            WHERE CASE
                    WHEN pg_input_is_valid(n."CompletionSnapshotJson", 'jsonb')
                    THEN (n."CompletionSnapshotJson"::jsonb ->> 'rawResult') COLLATE "C"
                        = t."Result" COLLATE "C"
                    ELSE FALSE
                  END
            """);
}
