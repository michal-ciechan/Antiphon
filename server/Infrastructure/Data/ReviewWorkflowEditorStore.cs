using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class ReviewWorkflowEditorStore(AppDbContext db) : IReviewWorkflowEditorStore
{
    public Task LockScopeAsync(ReviewWorkflowScope scope, string? repositoryKey, CancellationToken ct)
    {
        var key = "review-workflow-save|" + scope + "|" + repositoryKey;
        return db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", ct);
    }

    public Task<Guid?> FindNewestIdAsync(ReviewWorkflowScope scope, string? repositoryKey, CancellationToken ct) =>
        AtScope(scope, repositoryKey).Select(revision => (Guid?)revision.Id).FirstOrDefaultAsync(ct);

    public async Task<(IReadOnlyList<ReviewWorkflowRevision> Items, int Total)> ListAsync(
        ReviewWorkflowScope scope, string? repositoryKey, int skip, int size, CancellationToken ct)
    {
        var revisions = AtScope(scope, repositoryKey);
        var total = await revisions.CountAsync(ct);
        return (await revisions.Skip(skip).Take(size).ToListAsync(ct), total);
    }

    public void Add(ReviewWorkflowRevision revision) => db.ReviewWorkflowRevisions.Add(revision);

    // Match the order intake uses to resolve the active revision.
    private IQueryable<ReviewWorkflowRevision> AtScope(ReviewWorkflowScope scope, string? repositoryKey) =>
        db.ReviewWorkflowRevisions.AsNoTracking()
            .Where(revision => revision.Scope == scope && revision.RepositoryKey == repositoryKey)
            .OrderByDescending(revision => revision.CreatedAt).ThenByDescending(revision => revision.Id);
}
