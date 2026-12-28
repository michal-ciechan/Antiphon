using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class PublishedBranchDeletionDependentsStore(AppDbContext db) : IPublishedBranchDeletionDependentsStore
{
    private static readonly AgentTaskStatus[] Open =
        [AgentTaskStatus.Queued, AgentTaskStatus.Dispatched, AgentTaskStatus.Working, AgentTaskStatus.Blocked];

    private IQueryable<Domain.Entities.AgentTask> OpenTasks => db.AgentTasks.AsNoTracking().Where(t => Open.Contains(t.Status));

    public Task<Guid?> FindOpenOwnerAsync(Guid owner, CancellationToken ct) =>
        OpenTasks.Where(t => t.Id == owner).Select(t => (Guid?)t.Id).FirstOrDefaultAsync(ct);

    public Task<Guid?> FindOpenOnBaseBranchAsync(Guid owner, string[] names, CancellationToken ct) =>
        OpenTasks.Where(t => t.Id != owner && t.WorktreeBaseBranch != null && names.Contains(t.WorktreeBaseBranch))
            .Select(t => (Guid?)t.Id).FirstOrDefaultAsync(ct);

    public Task<Guid?> FindOpenOnBaseTaskAsync(Guid owner, CancellationToken ct) =>
        OpenTasks.Where(t => t.Id != owner && t.WorktreeBaseTaskId == owner).Select(t => (Guid?)t.Id).FirstOrDefaultAsync(ct);

    public Task<Guid?> FindOpenRequestingBaseTaskAsync(Guid owner, CancellationToken ct) =>
        OpenTasks.Where(t => t.Id != owner && t.RequestedWorktreeBaseTaskId == owner).Select(t => (Guid?)t.Id).FirstOrDefaultAsync(ct);

    public Task<Guid?> FindOpenRepairAsync(Guid owner, CancellationToken ct) =>
        OpenTasks.Where(t => t.Id != owner && t.RepairSourceTaskId == owner).Select(t => (Guid?)t.Id).FirstOrDefaultAsync(ct);

    public Task<Guid?> FindOpenOnSameBranchAsync(Guid owner, string[] names, CancellationToken ct) =>
        OpenTasks.Where(t => t.Id != owner && t.WorktreeBranch != null && names.Contains(t.WorktreeBranch))
            .Select(t => (Guid?)t.Id).FirstOrDefaultAsync(ct);

    public Task<List<OpenTaskBranchLinks>> ListOpenLinksAsync(Guid owner, CancellationToken ct) =>
        OpenTasks.Where(t => t.Id != owner).Select(t => new OpenTaskBranchLinks(t.Id, t.ParentTaskId, t.FollowUpOfTaskId,
            t.ReviewSubjectTaskId, t.VerificationSubjectTaskId, t.MergeTargetRef, t.WorktreeBaseRequestedRef, t.WorktreeBaseRef,
            t.WorktreeBaseBranch)).ToListAsync(ct);

    public Task<Guid?> FindPendingLandRequestAsync(Guid owner, string[] names, CancellationToken ct) =>
        db.AgentTaskLandRequests.AsNoTracking()
            .Where(r => r.IsPending)
            .Join(db.AgentTasks.AsNoTracking(), r => r.TaskId, t => t.Id, (r, t) => t)
            .Where(t => t.Id == owner || t.WorktreeBranch != null && names.Contains(t.WorktreeBranch))
            .Select(t => (Guid?)t.Id).FirstOrDefaultAsync(ct);

    public Task<Guid?> FindCardNotDoneAsync(Guid owner, string[] names, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => (t.Id == owner || t.WorktreeBranch != null && names.Contains(t.WorktreeBranch)) && t.CardId != null)
            .Join(db.Cards.AsNoTracking(), t => t.CardId, c => (Guid?)c.Id, (t, c) => new { t.Id, c.Status })
            .Where(x => x.Status != CardStatus.Done)
            .Select(x => (Guid?)x.Id).FirstOrDefaultAsync(ct);
}
