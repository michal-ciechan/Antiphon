using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class AgentTaskDecisionQuestionStore(AppDbContext db) : IAgentTaskDecisionQuestionStore
{
    public async Task<AgentTask?> LockTaskAndBindingsAsync(Guid taskId, CancellationToken ct)
    {
        // The SHARE lock bars new bindings, including status-only updates to existing rows.
        // NOWAIT avoids cycling with a writer that owns the task row and still needs ROW EXCLUSIVE.
        await db.Database.ExecuteSqlRawAsync("LOCK TABLE \"AgentTasks\" IN SHARE MODE NOWAIT", ct);
        return await db.AgentTasks.FromSqlInterpolated(
                $"SELECT * FROM \"AgentTasks\" WHERE \"Id\" = {taskId} FOR UPDATE NOWAIT")
            .AsNoTracking().SingleOrDefaultAsync(ct);
    }

    public Task<AgentSession?> LockSessionForReadAsync(Guid? sessionId, CancellationToken ct) =>
        db.AgentSessions.FromSqlInterpolated(
                $"SELECT * FROM \"AgentSessions\" WHERE \"Id\" = {sessionId} FOR SHARE NOWAIT")
            .AsNoTracking().SingleOrDefaultAsync(ct);

    public async Task<bool> WasBoundAsync(Guid taskId, Guid? sessionId, CancellationToken ct) =>
        await db.AgentTaskDecisionQuestions.AsNoTracking().AnyAsync(q =>
            q.AgentTaskId == taskId && q.AgentSessionId == sessionId, ct)
        || await db.AgentTaskEvents.AsNoTracking().AnyAsync(e =>
            e.AgentTaskId == taskId && e.Type == AgentTaskEventType.Dispatched
            && e.AgentSessionId == sessionId, ct);

    public Task<bool> IsRunningAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().AnyAsync(s => s.Id == sessionId && s.Status == SessionStatus.Running, ct);

    public Task<int> CountActiveBindingsAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().CountAsync(t => t.AgentSessionId == sessionId
            && (t.Status == AgentTaskStatus.Dispatched || t.Status == AgentTaskStatus.Working
                || t.Status == AgentTaskStatus.Blocked), ct);

    public Task<AgentTaskDecisionQuestion?> FindQuestionAsync(Guid taskId, int attempt, Guid requestId, CancellationToken ct) =>
        db.AgentTaskDecisionQuestions.AsNoTracking().SingleOrDefaultAsync(q =>
            q.AgentTaskId == taskId && q.Attempt == attempt && q.RequestId == requestId, ct);

    public void AddQuestion(AgentTaskDecisionQuestion question, AgentTaskEvent evidence)
    {
        db.AgentTaskDecisionQuestions.Add(question);
        db.AgentTaskEvents.Add(evidence);
    }

    public bool IsLockContention(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
            if (current is PostgresException { SqlState: PostgresErrorCodes.LockNotAvailable })
                return true;
        return false;
    }
}
