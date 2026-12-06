using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class TaskDeadlineStore(AppDbContext db) : ITaskDeadlineStore
{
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
