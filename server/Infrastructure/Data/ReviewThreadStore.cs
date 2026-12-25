using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class ReviewThreadStore(AppDbContext db) : IReviewThreadStore
{
    public Task<List<ReviewThread>> ListThreadsAsync(Guid agentId, string? path, CancellationToken ct)
    {
        var query = db.ReviewThreads.AsNoTracking()
            .Include(t => t.Comments)
            .Where(t => t.AgentId == agentId);
        if (!string.IsNullOrEmpty(path))
            query = query.Where(t => t.Path == path);
        return query.OrderByDescending(t => t.UpdatedAt).ToListAsync(ct);
    }

    public Task<ReviewThread?> ReadThreadAsync(Guid threadId, CancellationToken ct) =>
        db.ReviewThreads.AsNoTracking()
            .Include(t => t.Comments)
            .FirstOrDefaultAsync(t => t.Id == threadId, ct);

    public Task<ReviewThread?> FindThreadAsync(Guid threadId, CancellationToken ct) =>
        db.ReviewThreads.FirstOrDefaultAsync(t => t.Id == threadId, ct);

    public Task<ReviewThread?> FindThreadWithCommentsAsync(Guid threadId, CancellationToken ct) =>
        db.ReviewThreads.Include(t => t.Comments)
            .FirstOrDefaultAsync(t => t.Id == threadId, ct);

    public void AddThread(ReviewThread thread) => db.ReviewThreads.Add(thread);

    public Task ReloadAsync(ReviewThread thread, CancellationToken ct) => db.Entry(thread).ReloadAsync(ct);

    public Task<Agent?> ReadAgentAsync(Guid agentId, CancellationToken ct) =>
        db.Agents.AsNoTracking().FirstOrDefaultAsync(a => a.Id == agentId, ct);

    public Task<bool> IsSessionRunningAsync(Guid sessionId, CancellationToken ct) =>
        db.AgentSessions
            .AnyAsync(s => s.Id == sessionId && s.Status == SessionStatus.Running, ct);
}
