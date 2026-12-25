using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class DelegateCheckProbeStore(AppDbContext db) : IDelegateCheckProbeStore
{
    public ITaskDeadlineStore Deadlines { get; } = new TaskDeadlineStore(db);

    public IBootReplyStore BootReplies { get; } = new BootReplyStore(db);

    public ISessionContextUsageStore ContextUsage { get; } = new SessionContextUsageStore(db);

    public ITaskWorkspaceContextStore Workspaces { get; } = new TaskWorkspaceContextStore(db);

    public IUnitOfWork Work { get; } = new EfUnitOfWork(db);

    public IRowLocks RowLocks { get; } = new EfRowLocks(db);

    public Task<DateTime?> FindPreviousCheckAtAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTaskEvents.AsNoTracking()
            .Where(e => e.AgentTaskId == taskId && e.Type == AgentTaskEventType.Check)
            .MaxAsync(e => (DateTime?)e.At, ct);

    public async Task<DelegateCheckCardRow?> FindCardAsync(Guid cardId, CancellationToken ct)
    {
        var row = await db.Cards.AsNoTracking()
            .Where(c => c.Id == cardId)
            .Select(c => new { c.Identifier, c.Alias })
            .FirstOrDefaultAsync(ct);
        return row is null ? null : new DelegateCheckCardRow(row.Identifier, row.Alias);
    }

    public Task<ContextDiagnosticSession?> FindSessionAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .Where(s => s.Id == sessionId)
            .Select(s => new ContextDiagnosticSession(s.Id, s.AgentKind, s.EffectiveModelId,
                s.Status, s.StartedAt, s.LaunchResumedAt, s.EndedAt))
            .FirstOrDefaultAsync(ct);

    public Task<int> CountTranscriptAsync(Guid sessionId, CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking().CountAsync(e => e.AgentSessionId == sessionId, ct);

    public Task<DateTime?> FindLastTranscriptAtAsync(Guid sessionId, CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking()
            .Where(e => e.AgentSessionId == sessionId)
            .MaxAsync(e => (DateTime?)e.CreatedAt, ct);

    public async Task<bool> IsWorkingAsync(Guid sessionId, string caller, CancellationToken ct) =>
        (await TranscriptWorkingStateQuery.ReadAsync(db, [sessionId], ct, caller))[sessionId];

    public async Task<List<DelegateCheckTranscriptRow>> ListTranscriptTailAsync(Guid sessionId, CancellationToken ct) =>
        (await db.TranscriptEntries.AsNoTracking()
            .Where(e => e.AgentSessionId == sessionId)
            .OrderByDescending(e => e.Sequence)
            .Take(IDelegateCheckProbeStore.TranscriptTailSize)
            .Select(e => new { e.Sequence, e.Kind, e.Text, e.ToolName, e.Timestamp, e.ToolInput, e.ToolIsError })
            .ToListAsync(ct))
        .Select(e => new DelegateCheckTranscriptRow(e.Sequence, e.Kind, e.Text, e.ToolName, e.Timestamp, e.ToolInput,
            e.ToolIsError))
        .ToList();

    public async Task<List<DelegateCheckPendingRow>> ListPendingMessagesAsync(Guid sessionId, CancellationToken ct) =>
        (await db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.AgentSessionId == sessionId && m.Status == QueuedMessageStatus.Pending)
            .Select(m => new { m.Sequence, m.Origin, m.CreatedAt, m.Body, m.DeliveryAttempts, m.LastDeliveryStartedAt })
            .ToListAsync(ct))
        .Select(m => new DelegateCheckPendingRow(m.Sequence, m.Origin, m.CreatedAt, m.Body, m.DeliveryAttempts,
            m.LastDeliveryStartedAt))
        .ToList();

    public async Task<List<DelegateCheckIncidentRow>> ListIncidentsAsync(Guid sessionId, CancellationToken ct) =>
        (await db.AgentIncidents.AsNoTracking()
            .Where(i => i.SessionId == sessionId)
            .OrderByDescending(i => i.CreatedAt)
            .Select(i => new { i.Kind, i.Severity, i.Message, i.CreatedAt })
            .ToListAsync(ct))
        .Select(i => new DelegateCheckIncidentRow(i.Kind, i.Severity, i.Message, i.CreatedAt))
        .ToList();
}
