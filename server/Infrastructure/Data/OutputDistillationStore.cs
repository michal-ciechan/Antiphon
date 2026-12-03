using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Application.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class OutputDistillationStore(AppDbContext db) : IOutputDistillationStore
{
    public Task<AgentTask?> FindSourceAsync(Guid id, CancellationToken ct) =>
        db.AgentTasks.FirstOrDefaultAsync(t => t.Id == id, ct);

    public Task<DistillationRunState?> FindRunStateAsync(Guid id, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().Where(t => t.Id == id)
            .Select(t => new DistillationRunState(t.Status, t.DispatchedAt, t.FailureReason)).SingleOrDefaultAsync(ct);

    public Task<OutputDistillationRecord?> FindLatestAsync(Guid taskId, CancellationToken ct) =>
        db.OutputDistillations.Where(d => d.TaskId == taskId)
            .OrderByDescending(d => d.CreatedAt).FirstOrDefaultAsync(ct);

    public Task<List<OutputDistillationRecord>> ListAsync(
        DateTime? sinceUtc, DistillationOutcome? outcome, DistillationFeedback? feedback, int? take, CancellationToken ct)
    {
        var query = db.OutputDistillations.AsNoTracking().AsQueryable();
        if (sinceUtc is DateTime start)
            query = query.Where(d => d.CreatedAt >= start);

        if (outcome is DistillationOutcome o)
            query = query.Where(d => d.Outcome == o);
        if (feedback is DistillationFeedback f)
            query = query.Where(d => d.Feedback == f);

        return take is int count
            ? query.OrderByDescending(d => d.CreatedAt).Take(count).ToListAsync(ct)
            : query.ToListAsync(ct);
    }

    public Task<Dictionary<Guid, AgentTask>> FindTasksAsync(IReadOnlyList<Guid> ids, CancellationToken ct) =>
        ids.Count == 0
            ? Task.FromResult(new Dictionary<Guid, AgentTask>())
            : db.AgentTasks.AsNoTracking().Where(t => ids.Contains(t.Id)).ToDictionaryAsync(t => t.Id, ct);

    public async Task<Guid?> ReleaseHoldAsync(Guid messageId, CancellationToken ct)
    {
        var session = await db.SessionQueuedMessages.Where(m => m.Id == messageId)
            .Select(m => (Guid?)m.AgentSessionId).SingleOrDefaultAsync(ct);
        await db.SessionQueuedMessages
            // CARD-0544 D-9: a Completion obligation's hold is released like a direct note's.
            .Where(m => m.Id == messageId && m.HoldUntil != null && (m.SourceLandNotificationId == null
                || db.AgentTaskLandNotifications.Any(n => n.Id == m.SourceLandNotificationId
                    && n.Kind == LandNotificationKind.TaskCompletion && n.CompletionSnapshotJson != null)))
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.HoldUntil, (DateTime?)null), ct);
        return session;
    }

    public void AddRecord(OutputDistillationRecord record) => db.OutputDistillations.Add(record);

    public void AddEvent(AgentTaskEvent taskEvent) => db.AgentTaskEvents.Add(taskEvent);
}
