using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

internal sealed class BootStallWarningStore(
    AppDbContext db,
    Func<Guid, DateTime, CancellationToken, Task<(long? Sequence, DateTime? At)?>> readAcceptedPrompt)
    : IBootStallWarningStore
{
    public IUnitOfWork UnitOfWork { get; } = new EfUnitOfWork(db);

    // Read the detached snapshot in the same statement that acquires the lock.
    public Task<AgentTask?> LockTaskAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks
            .FromSqlInterpolated($"SELECT * FROM \"AgentTasks\" WHERE \"Id\" = {taskId} FOR UPDATE")
            .AsNoTracking()
            .SingleOrDefaultAsync(ct);

    public Task<BootStallSessionClock?> TryShareLockSessionAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions
            .FromSqlInterpolated($"SELECT * FROM \"AgentSessions\" WHERE \"Id\" = {sessionId} FOR SHARE SKIP LOCKED")
            .AsNoTracking()
            .Select(s => new BootStallSessionClock(s.StartedAt, s.LaunchResumedAt))
            .SingleOrDefaultAsync(ct);

    public Task<(long? Sequence, DateTime? At)?> ReadAcceptedPromptAsync(
        Guid sessionId, DateTime clock, CancellationToken ct) => readAcceptedPrompt(sessionId, clock, ct);

    public Task<List<string>> ReadDetailsAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTaskEvents.AsNoTracking()
            .Where(e => e.AgentTaskId == taskId
                && e.Type == AgentTaskEventType.Warning
                && e.Detail.StartsWith("BootStall"))
            .Select(e => e.Detail)
            .ToListAsync(ct);

    public void AddWarning(AgentTaskEvent warning) => db.AgentTaskEvents.Add(warning);
    public ValueTask DisposeAsync() => db.DisposeAsync();
}
