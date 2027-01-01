using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class ProviderWaitWarningStore(AppDbContext db) : IProviderWaitWarningStore
{
    public Task<AgentTask?> LockTaskAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.FromSqlInterpolated($"SELECT * FROM \"AgentTasks\" WHERE \"Id\" = {taskId} FOR UPDATE")
            .AsNoTracking().SingleOrDefaultAsync(ct);

    public Task<AgentSession?> TryShareLockSessionAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.FromSqlInterpolated($"SELECT * FROM \"AgentSessions\" WHERE \"Id\" = {sessionId} FOR SHARE SKIP LOCKED")
            .AsNoTracking().SingleOrDefaultAsync(ct);

    public Task<List<string>> ReadWarningDetailsAsync(Guid taskId, string prefix, CancellationToken ct) =>
        db.AgentTaskEvents.AsNoTracking().Where(e => e.AgentTaskId == taskId
            && e.Type == AgentTaskEventType.Warning && e.Detail.StartsWith(prefix)).Select(e => e.Detail).ToListAsync(ct);

    public Task<long?> ReadLatestPromptAsync(Guid sessionId, CancellationToken ct) =>
        db.TranscriptEntries.Where(e => e.AgentSessionId == sessionId && e.Kind == TranscriptKinds.UserPrompt)
            .MaxAsync(e => (long?)e.Sequence, ct);

    public async Task<TranscriptEntry?> ReadLatestUnfinishedCallAsync(Guid sessionId, long? prompt, CancellationToken ct)
    {
        var call = await db.TranscriptEntries.AsNoTracking().Where(e => e.AgentSessionId == sessionId
            && e.Kind == TranscriptKinds.ToolCall && (!prompt.HasValue || e.Sequence > prompt.Value))
            .OrderByDescending(e => e.Sequence).FirstOrDefaultAsync(ct);
        if (call is not null && await db.TranscriptEntries.AnyAsync(e => e.AgentSessionId == sessionId
            && e.Kind == TranscriptKinds.ToolResult && e.Sequence > call.Sequence
            && (call.ToolUseId == null || e.ToolUseId == call.ToolUseId), ct))
            return null;
        return call;
    }

    public Task<string?> ReadCardLabelAsync(Guid cardId, CancellationToken ct) =>
        db.Cards.Where(c => c.Id == cardId).Select(c => (string?)c.Identifier).FirstOrDefaultAsync(ct);

    public Task<List<SessionQueuedMessage>> ReadRefinementsAsync(Guid sessionId, DateTime dispatchedAt, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking().Where(m => m.AgentSessionId == sessionId
            && m.CreatedAt >= dispatchedAt && m.Status != QueuedMessageStatus.Canceled).ToListAsync(ct);

    public async Task<bool> HasReceiptAsync(
        AgentSession session, SessionQueuedMessage message, int clockToleranceSeconds, CancellationToken ct)
    {
        var prompts = LandNoteReceipt.Prompts(db.TranscriptEntries.AsNoTracking(), session.Id, false,
            LandNotificationKind.ProviderInputWait, message.LastDeliveryBaselineSequence, message.LastDeliveryStartedAt,
            clockToleranceSeconds);
        return message.Status == QueuedMessageStatus.Sent && message.DeliveryAttempts > 0
            && message.LastDeliveryGeneration is DateTime delivered && SessionGeneration.Equal(delivered, session.StartedAt)
            && prompts is not null && await LandNoteReceipt.FirstReceiptAsync(db, prompts, message.Body, ct) is not null;
    }

    public async Task<string?> ReadLastEntryKindAsync(Guid sessionId, CancellationToken ct) =>
        (await DeadlineTranscript.LoadLastEntryAsync(db, sessionId, ct))?.Kind;

    public void AddWarning(AgentTaskEvent warning) => db.AgentTaskEvents.Add(warning);

    public void AddNotification(AgentTaskLandNotification notification) => db.AgentTaskLandNotifications.Add(notification);

    public bool HasChanges => db.ChangeTracker.HasChanges();
}
