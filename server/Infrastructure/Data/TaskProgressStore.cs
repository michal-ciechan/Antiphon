using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class TaskProgressStore(AppDbContext db) : ITaskProgressStore
{
    public async Task<bool> IsWorkingAsync(Guid sessionId, CancellationToken ct) =>
        (await TranscriptWorkingStateQuery.ReadAsync(db, [sessionId], ct, "taskprogresspolicy.evaluateasync"))[sessionId];

    public Task<List<TaskProgressTranscriptRow>> LoadTranscriptAsync(Guid sessionId, CancellationToken ct) =>
        db.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId)
            .Select(t => new TaskProgressTranscriptRow(
                t.Sequence,
                t.Kind,
                t.ToolName,
                t.ToolInput,
                t.Text,
                t.Timestamp ?? t.CreatedAt))
            .ToListAsync(ct);

    public Task<List<long>> ListSupervisionPromptSequencesAsync(Guid sessionId, CancellationToken ct) =>
        db.TaskSupervisionNotices.AsNoTracking()
            .Where(n => n.RecipientSessionId == sessionId && n.ConfirmingPromptSequence != null)
            .Select(n => n.ConfirmingPromptSequence!.Value).ToListAsync(ct);

    public Task<int> CountPendingDelegationsAsync(Guid sessionId, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .CountAsync(m => m.AgentSessionId == sessionId
                && m.Origin == QueuedMessageOrigin.Delegation
                && m.Status == QueuedMessageStatus.Pending, ct);
}
