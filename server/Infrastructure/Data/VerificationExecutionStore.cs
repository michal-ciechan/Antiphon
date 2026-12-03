using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

internal sealed class VerificationExecutionStore(AppDbContext db) : IVerificationExecutionStore
{
    public Task<bool> HasUnresolvedExecutionAsync(Guid taskId, CancellationToken ct) =>
        db.VerificationExecutions.AnyAsync(e => e.TaskId == taskId && e.ReceiptBytes == null, ct);

    public void AddExecution(VerificationExecution execution) => db.VerificationExecutions.Add(execution);

    public Task<List<VerificationExecution>> ReadAttemptsAsync(Guid sessionId, CancellationToken ct) =>
        db.VerificationExecutions.AsNoTracking().Where(e => e.SessionId == sessionId).ToListAsync(ct);

    public Task<Guid?> FindSourcedTaskAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().Where(t => t.AgentSessionId == sessionId && t.SourceLandingOperationId != null)
            .Select(t => (Guid?)t.Id).FirstOrDefaultAsync(ct);

    public Task<List<VerificationSnapshotPath>> ReadSnapshotPathsAsync(CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().Where(t => t.SourceLandingOperationId != null && t.WorktreePath != null)
            .Select(t => new VerificationSnapshotPath(t.Id, t.WorktreePath)).ToListAsync(ct);

    // Keep acquisition and materialization in one statement, including the missing-task outcome.
    public Task<AgentTask> ReadLockedTaskAsync(Guid taskId, CancellationToken ct) =>
        db.AgentTasks.FromSqlInterpolated($"SELECT * FROM \"AgentTasks\" WHERE \"Id\" = {taskId} FOR UPDATE")
            .AsNoTracking().SingleAsync(ct);

    public Task<AgentSession> ReadSessionAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == sessionId, ct);
}
