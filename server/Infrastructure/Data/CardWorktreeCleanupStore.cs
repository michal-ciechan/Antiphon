using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class CardWorktreeCleanupStore(AppDbContext db) : ICardWorktreeCleanupStore
{
    public Task<CardWorktreeCleanupTarget> ReadTargetWithEndpointsAsync(Guid id, CancellationToken ct) =>
        db.CardWorktreeCleanupTargets.Include(t => t.Endpoints).SingleAsync(t => t.Id == id, ct);

    public Task<AgentTask> ReadTaskAsync(Guid id, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == id, ct);

    public Task<Card?> FindCardAsync(Guid id, CancellationToken ct) =>
        db.Cards.AsNoTracking().SingleOrDefaultAsync(c => c.Id == id, ct);

    public Task<CardRevision?> FindDoneRevisionAsync(Guid cardId, CancellationToken ct) =>
        db.CardRevisions.AsNoTracking()
            .Where(r => r.CardId == cardId && r.ToStatus == CardStatus.Done && r.FromStatus != CardStatus.Done)
            .OrderByDescending(r => r.RevisionNumber).FirstOrDefaultAsync(ct);

    public Task<CardWorktreeCleanup?> FindCleanupAsync(Guid cardId, Guid revisionId, CancellationToken ct) =>
        db.CardWorktreeCleanups.SingleOrDefaultAsync(r => r.CardId == cardId && r.DoneRevisionId == revisionId, ct);

    public Task<List<CardWorktreeCleanupTarget>> ReadTargetsAsync(Guid cleanupId, CancellationToken ct) =>
        db.CardWorktreeCleanupTargets.Where(t => t.CleanupId == cleanupId).ToListAsync(ct);

    public Task<List<AgentTask>> ReadCardTasksAsync(Guid cardId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking().Where(t => t.CardId == cardId).ToListAsync(ct);

    public Task<List<TaskWorktreeMirrorBinding>> ReadMirrorBindingsAsync(Guid[] taskIds, CancellationToken ct) =>
        db.TaskWorktreeMirrorBindings.AsNoTracking()
            .Where(b => taskIds.Contains(b.TaskId) && b.BindingId != Guid.Empty).ToListAsync(ct);

    public Task<List<CardWorktreeCleanupEndpoint>> ReadMirrorEndpointsAsync(Guid cleanupId, CancellationToken ct) =>
        db.CardWorktreeCleanupEndpoints.Where(e => e.Target.CleanupId == cleanupId && e.MirrorBindingId != null).ToListAsync(ct);

    public Task<List<Guid>> ReadCommittedTargetIdsAsync(Guid cardId, Guid revisionId, CancellationToken ct) =>
        db.CardWorktreeCleanupTargets.AsNoTracking()
            .Where(t => t.Cleanup.CardId == cardId && t.Cleanup.DoneRevisionId == revisionId)
            .Select(t => t.Id).ToListAsync(ct);

    public Task<List<CardWorktreeCleanupEndpoint>> ReadRevocableEndpointsAsync(Guid cardId, Guid? revisionId, CancellationToken ct) =>
        db.CardWorktreeCleanupEndpoints
            .Where(e => e.Target.Cleanup.CardId == cardId
                && (revisionId == null || e.Target.Cleanup.DoneRevisionId != revisionId)
                && e.OperationId == null && e.State != CardWorktreeCleanupEndpointState.Revoked)
            .ToListAsync(ct);

    public void Add(CardWorktreeCleanup cleanup) => db.CardWorktreeCleanups.Add(cleanup);
    public void Add(CardWorktreeCleanupTarget target) => db.CardWorktreeCleanupTargets.Add(target);
    public void Add(CardWorktreeCleanupEndpoint endpoint) => db.CardWorktreeCleanupEndpoints.Add(endpoint);
}
