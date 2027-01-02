using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed partial class SessionMessageQueueStore
{
    private const string ResumeKeyPrefix = "standing-resume-note:";
    private const string ResumeRefusalReason = "resume-receipt-unavailable";

    public Task<SessionQueuedMessage?> FindQueuedMessageAsync(Guid messageId, Guid sessionId, CancellationToken ct) =>
        db.SessionQueuedMessages.SingleOrDefaultAsync(m => m.Id == messageId && m.AgentSessionId == sessionId, ct);

    public Task<bool> AbandonAuditExistsAsync(Guid messageId, string auditKey, CancellationToken ct) =>
        db.AuditRecords.AnyAsync(i => i.Id == messageId
            && i.EventType == AuditEventType.ToolInvocation && i.Summary.StartsWith(auditKey), ct);

    public Task<SpecialistRequest> LockSpecialistRequestAsync(Guid requestId, CancellationToken ct) =>
        db.SpecialistRequests.FromSqlInterpolated(
            $"""SELECT * FROM "SpecialistRequests" WHERE "Id" = {requestId} FOR UPDATE""").SingleAsync(ct);

    public Task<AgentTask?> FindTaskUntrackedAsync(Guid id, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().SingleOrDefaultAsync(t => t.Id == id, ct);

    public async Task<JobWorkerFacts?> ReadJobWorkerAsync(Guid taskId, bool forUpdate, CancellationToken ct)
    {
        if (forUpdate)
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"""SELECT "Id" FROM "AgentTasks" WHERE "Id" = {taskId} FOR UPDATE""", ct);
        var task = await db.AgentTasks.AsNoTracking().Where(t => t.Id == taskId)
            .Select(t => new { t.AgentSessionId, t.Attempt, t.Status }).SingleOrDefaultAsync(ct);
        if (task is null)
            return null;
        var session = task.AgentSessionId is { } sessionId
            ? await db.AgentSessions.AsNoTracking().Where(s => s.Id == sessionId)
                .Select(s => new { s.Status, s.EndedAt }).SingleOrDefaultAsync(ct)
            : null;
        return new JobWorkerFacts(task.AgentSessionId, task.Attempt, task.Status, session?.Status, session?.EndedAt);
    }

    public Task<AgentTask?> FindTaskTrackedAsync(Guid id, CancellationToken ct) =>
        db.AgentTasks.FirstOrDefaultAsync(t => t.Id == id, ct);

    public Task<bool> EventExistsAsync(Guid id, CancellationToken ct) =>
        db.AgentTaskEvents.AnyAsync(e => e.Id == id, ct);

    public async Task<long> NextQueueSequenceAsync(Guid sessionId, CancellationToken ct) =>
        (await db.SessionQueuedMessages.Where(m => m.AgentSessionId == sessionId)
            .MaxAsync(m => (long?)m.Sequence, ct) ?? 0) + 1;

    public Task<TaskSupervisionNotice?> FindSupervisionNoticeAsync(Guid id, CancellationToken ct) =>
        db.TaskSupervisionNotices.SingleOrDefaultAsync(n => n.Id == id, ct);

    public Task<AgentSession?> FindSessionUntrackedAsync(Guid id, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().SingleOrDefaultAsync(s => s.Id == id, ct);

    public Task<bool> SessionExistsUntrackedAsync(Guid id, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().AnyAsync(s => s.Id == id, ct);

    public Task<bool> ModalEpisodeOpenAsync(Guid sessionId, DateTime generation, CancellationToken ct) =>
        db.RemoteControlModalEpisodes.AsNoTracking().AnyAsync(
            e => e.SessionId == sessionId && e.AcceptedStartedAt == generation && e.ResolvedAt == null, ct);

    public Task ChargeDurableWithholdAsync(Guid sessionId, string recordedReason, DateTime now, CancellationToken ct, IReadOnlyCollection<Guid>? only = null) =>
        (only is null ? db.SessionQueuedMessages : db.SessionQueuedMessages.Where(m => only.Contains(m.Id)))
            .Where(m => m.AgentSessionId == sessionId
                && m.Status == QueuedMessageStatus.Pending
                && (recordedReason == ISessionMessageQueueStore.InboxFileUnwritable
                    || recordedReason.StartsWith(ISessionMessageQueueStore.RecursiveInboxFile)
                    || m.DeliveryAttempts == 0 && m.LastDeliveryStartedAt == null
                        && m.LastDeliveryBaselineSequence == null && m.DeliveryVerdict == null)
                && (m.WithholdCount == 0 || m.LastWithholdReason != recordedReason))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(m => m.WithholdCount, m => m.WithholdCount + 1)
                .SetProperty(m => m.FirstWithheldAt, m => m.FirstWithheldAt == null ? now : m.FirstWithheldAt)
                .SetProperty(m => m.LastWithheldAt, now)
                .SetProperty(m => m.LastWithholdReason, recordedReason), ct);

    public Task<List<PendingNoteDto>> ListPendingNotePageAsync(
        Guid sessionId, long since, int limit, string? reason, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.AgentSessionId == sessionId
                && m.Status == QueuedMessageStatus.Pending
                && m.Sequence > since)
            .OrderBy(m => m.Sequence)
            .Take(limit)
            .Select(m => new PendingNoteDto(
                m.Id, m.Sequence, m.Body, m.CreatedAt, m.DeliveryAttempts, m.Origin.ToString(),
                m.NoteHeader, reason, m.WithholdCount, m.FirstWithheldAt, m.LastWithheldAt,
                m.LastWithholdReason))
            .ToListAsync(ct);

    // CARD-2719: the one test collect and acknowledge share. A never-typed Pending note Antiphon wrote
    // for the caller (completion, check or system note). Human turns (operator, channel, mention,
    // scheduled), supervision and runtime-owned rows (arms, keyed actions, rules and pin refreshes,
    // specialist briefs, deferred original work) keep their typed delivery.
    private static readonly Expression<Func<SessionQueuedMessage, bool>> CollectableNote = m =>
        m.Status == QueuedMessageStatus.Pending
        && m.DeliveryAttempts == 0
        && m.LastDeliveryStartedAt == null
        && (m.Origin == QueuedMessageOrigin.Delegation || m.Origin == QueuedMessageOrigin.Check
            || m.Origin == QueuedMessageOrigin.System)
        && m.MaintenanceKind == RemoteControlMaintenanceKind.None
        && m.RuntimeActionKey == null && m.RulesRefreshKey == null && m.PinRefreshKey == null
        && m.ExecutionTaskId == null && m.SpecialistInputPolicyJson == null
        && m.DeferredFromRunAttemptId == null;

    public Task<List<SessionQueuedMessage>> ListCollectableNotesAsync(
        Guid sessionId, DateTime now, int limit, CancellationToken ct) =>
        db.SessionQueuedMessages
            .Where(m => m.AgentSessionId == sessionId && (m.HoldUntil == null || m.HoldUntil <= now))
            .Where(CollectableNote)
            .OrderBy(m => m.Sequence)
            .Take(limit)
            .ToListAsync(ct);

    public Task<List<SessionQueuedMessage>> ListLeasedNotesAsync(
        Guid sessionId, IReadOnlyList<Guid> ids, DateTime leaseUntil, CancellationToken ct) =>
        db.SessionQueuedMessages
            .Where(m => m.AgentSessionId == sessionId && ids.Contains(m.Id) && m.HoldUntil == leaseUntil)
            .Where(CollectableNote)
            .ToListAsync(ct);

    public Task RecordCollectedReportReceiptsAsync(
        IReadOnlyList<SessionQueuedMessage> messages, DateTime now, CancellationToken ct) =>
        CompletionNoteStamp.RecordCollectedAsync(db, messages, now, ct);

    public async Task<ResumeObligationRow?> FindUnresolvedResumeAsync(Guid sessionId, string key, CancellationToken ct)
    {
        var row = await UnresolvedResume()
            .Where(m => m.AgentSessionId == sessionId && m.RuntimeActionKey == key)
            .Select(m => new
            {
                Note = m,
                Refused = db.AgentIncidents.Any(i => i.SessionId == sessionId
                    && i.FailureReason == ResumeRefusalReason && i.Id == m.Id)
            }).FirstOrDefaultAsync(ct);
        return row is null ? null : new ResumeObligationRow(row.Note, row.Refused);
    }

    public Task<bool> HasUnresolvedResumeAsync(Guid sessionId, string key, CancellationToken ct) =>
        UnresolvedResume().AnyAsync(m => m.AgentSessionId == sessionId && m.RuntimeActionKey == key, ct);

    public async Task<List<ReceiptDispositionRow>> ListReceiptDispositionsAsync(
        Guid sessionId, IReadOnlyList<Guid> ids, CancellationToken ct) =>
        await db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.AgentSessionId == sessionId && ids.Contains(m.Id))
            .Select(m => new ReceiptDispositionRow(m.Status, m.DeliveryVerdict, m.DeliveryVerdictAt))
            .ToListAsync(ct);

    public Task<List<SessionQueuedMessage>> ListTrackedMessagesAsync(
        Guid sessionId, IReadOnlyList<Guid> ids, CancellationToken ct) =>
        db.SessionQueuedMessages.Where(m => m.AgentSessionId == sessionId && ids.Contains(m.Id)).ToListAsync(ct);

    public async Task<List<string?>> ListPointerPromptTextsAsync(
        Guid sessionId, bool baselineObservable, long baselineMaxSequence, DateTime from, DateTime? acceptedGeneration,
        CancellationToken ct)
    {
        var prompts = db.TranscriptEntries.AsNoTracking().Where(t => t.AgentSessionId == sessionId
            && t.Kind == TranscriptKinds.UserPrompt);
        prompts = baselineObservable
            ? prompts.Where(t => t.Sequence > baselineMaxSequence)
            : prompts.Where(t => t.Timestamp != null && t.Timestamp >= from);
        if (acceptedGeneration is { } accepted)
            prompts = prompts.Where(t => t.Timestamp == null || t.Timestamp >= accepted);
        return await prompts.OrderBy(t => t.Sequence).Select(t => t.Text).ToListAsync(ct);
    }

    public Task<Agent?> FindAgentByPersistentSessionAsync(string persistentSessionId, CancellationToken ct) =>
        db.Agents.FirstOrDefaultAsync(a => a.PersistentSessionId == persistentSessionId, ct);

    public Task<bool> PointerIncidentExistsAsync(Guid sessionId, string key, CancellationToken ct) =>
        db.AgentIncidents.AnyAsync(i => i.SessionId == sessionId
            && i.Kind == AgentIncidentKind.DeliveryVerificationFailed && i.Message.Contains(key), ct);

    public Task<List<SessionQueuedMessage>> ListBriefRelatedAsync(
        Guid sessionId, Guid taskId, string correlationPrefix, string marker, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.AgentSessionId == sessionId
                && (m.ExecutionTaskId == taskId
                    || m.SourceTaskId == taskId
                    || (m.ConversationKey != null && m.ConversationKey.StartsWith(correlationPrefix))
                    || m.Body.Contains(marker)
                    || (m.RemoteSpillBody != null && m.RemoteSpillBody.Contains(marker))))
            .ToListAsync(ct);

    public Task<List<SessionQueuedMessage>> ListBriefCustodyAsync(
        Guid sessionId, IReadOnlyCollection<Guid> relatedIds, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.AgentSessionId == sessionId
                && m.RulesCoveredByMessageId != null && relatedIds.Contains(m.RulesCoveredByMessageId.Value))
            .ToListAsync(ct);

    public Task<List<DispatchBriefPromptRow>> ListBriefPromptsAsync(Guid sessionId, string marker, CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId
                && t.Text != null
                && t.Text.Contains(marker)
                && (t.Kind == TranscriptKinds.UserPrompt || t.Kind == TranscriptKinds.QueuedUserPrompt))
            .Select(t => new DispatchBriefPromptRow(t.AgentSessionId, t.Kind, t.Text, t.Timestamp, t.Sequence))
            .ToListAsync(ct);

    public Task<string?> FindAgentPersistentSessionIdAsync(Guid agentId, CancellationToken ct) =>
        db.Agents.AsNoTracking().Where(a => a.Id == agentId).Select(a => a.PersistentSessionId).FirstOrDefaultAsync(ct);

    public Task<bool> UnreconciledSentWithinAsync(Guid sessionId, DateTime windowFloor, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking().AnyAsync(m => m.AgentSessionId == sessionId
            && m.Status == QueuedMessageStatus.Sent
            && m.DeliveryVerdict == null
            && m.LastDeliveryStartedAt != null
            && m.LastDeliveryStartedAt >= windowFloor, ct);

    public Task<List<SessionQueuedMessage>> ListPendingUntrackedAsync(Guid sessionId, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.AgentSessionId == sessionId && m.Status == QueuedMessageStatus.Pending)
            .ToListAsync(ct);

    public Task<List<ExpectationPromptRow>> ListUserPromptsAfterAsync(
        Guid sessionId, long baselineSequence, CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId && t.Sequence > baselineSequence
                && t.Kind == TranscriptKinds.UserPrompt)
            .Select(t => new ExpectationPromptRow(t.Text, t.Sequence, t.Timestamp, t.CreatedAt))
            .ToListAsync(ct);

    public Task<List<ExpectationNudge>> ListHoldingNudgesAsync(Guid sessionId, CancellationToken ct) =>
        db.ExpectationNudges.AsNoTracking()
            .Where(n => n.DestinationSessionId == sessionId
                && (n.AttemptState == ExpectationAttemptState.Attempting
                    || n.AttemptState == ExpectationAttemptState.Uncertain
                    || n.AttemptState == ExpectationAttemptState.Unconfirmed))
            .ToListAsync(ct);

    public Task<DateTime?> FindSessionStartedAtAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().Where(s => s.Id == sessionId).Select(s => (DateTime?)s.StartedAt).FirstOrDefaultAsync(ct);

    public Task<AgentKind> FindSessionKindAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().Where(s => s.Id == sessionId).Select(s => s.AgentKind).FirstOrDefaultAsync(ct);

    public Task<int> ReleaseExpectationAttemptAsync(
        Guid id, ExpectationAttemptState state, Guid concurrencyToken, CancellationToken ct) =>
        SetBased.UpdateAsync<ExpectationNudge>(
            n => n.Id == id && n.AttemptState == state,
            [
                ColumnValue<ExpectationNudge>.Of(n => n.AttemptState, ExpectationAttemptState.Released),
                ColumnValue<ExpectationNudge>.Of(n => n.ConcurrencyToken, concurrencyToken),
            ],
            ct);

    public Task AddExpectationAuditAsync(
        Guid auditCommentId, string checkEventIdsJson, string text, string author, DateTime now, CancellationToken ct) =>
        ExpectationAuditWriter.AddAsync(db, auditCommentId, checkEventIdsJson, text, author, now, ct);

    private IQueryable<SessionQueuedMessage> UnresolvedResume() =>
        db.SessionQueuedMessages.Where(m => m.Origin == QueuedMessageOrigin.System
            && m.RuntimeActionKey != null && m.RuntimeActionKey.StartsWith(ResumeKeyPrefix)
            && (m.Status == QueuedMessageStatus.Pending || m.Status == QueuedMessageStatus.Sent)
            && m.DeliveryVerdict != DeliveryVerdict.Delivered
            && m.DeliveryVerdict != DeliveryVerdict.LateConfirmed);
}
