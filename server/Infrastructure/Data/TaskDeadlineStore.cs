using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class TaskDeadlineStore(AppDbContext db) : ITaskDeadlineStore
{
    public Task<List<TaskDeadlineEvent>> ListBlockIntervalsAsync(Guid[] ids, DateTime now, CancellationToken ct) =>
        (from e in db.AgentTaskEvents.AsNoTracking().TagWith("TaskDeadline.BlockedIntervals")
         join task in db.AgentTasks on e.AgentTaskId equals task.Id
         where ids.Contains(e.AgentTaskId) && e.At >= task.DispatchedAt && e.At <= now
             && (e.Type == AgentTaskEventType.Blocked || e.Type == AgentTaskEventType.Conflicted
                 || e.Type == AgentTaskEventType.Replied)
         orderby e.At, e.Id
         select new TaskDeadlineEvent(e.AgentTaskId, e.Id, e.Type, e.At,
             // One optional authority prefix and the longest legacy discriminator fit in 96 characters.
             e.Type == AgentTaskEventType.Replied ? e.Detail.Substring(0, 96) : null))
        .ToListAsync(ct);

    public Task<bool> GrokRulesUnsettledAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AnyAsync(s => s.Id == sessionId
            && (s.GrokRulesState == GrokRulesState.Pending || s.GrokRulesState == GrokRulesState.Failed), ct);

    public Task<TaskDeadlineLaunch?> LoadLaunchAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .Where(s => s.Id == sessionId)
            .Select(s => new TaskDeadlineLaunch(s.LaunchResumedAt, (DateTime?)s.StartedAt))
            .FirstOrDefaultAsync(ct);

    public Task<DateTime?> LoadCodexTokenCountAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking()
            .Where(s => s.Id == sessionId)
            .Select(s => s.CodexTokenCountAt)
            .FirstOrDefaultAsync(ct);

    public async Task<TaskDeadlineTranscriptEntry?> LoadLastEntryAsync(Guid sessionId, CancellationToken ct)
    {
        var entry = await DeadlineTranscript.LoadLastEntryAsync(db, sessionId, ct);
        return entry is null ? null : new TaskDeadlineTranscriptEntry(entry.Sequence, entry.Kind, entry.At);
    }

    public async Task<bool> IsWorkingAsync(Guid sessionId, CancellationToken ct) =>
        (await TranscriptWorkingStateQuery.ReadAsync(db, [sessionId], ct, "taskdeadlinepolicy.evaluateasync"))[sessionId];

    public IBootReplyStore BootReplies { get; } = new BootReplyStore(db);
}
