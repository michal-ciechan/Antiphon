using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>
/// CARD-1729 Phase 9, round (d): <see cref="IReviewEffectiveConfigStore"/> over the context. Each query is the one
/// <c>ReviewEffectiveConfigService</c> ran, over values of the names it captured, with the anonymous projections now records of
/// the same member names, so its SQL is unchanged.
/// </summary>
public sealed class ReviewEffectiveConfigStore(AppDbContext db) : IReviewEffectiveConfigStore
{
    public Task<ReviewEffectiveRunRevisionRow?> RunRevisionAsync(Guid revisionId, CancellationToken ct) =>
        db.ReviewWorkflowRevisions.AsNoTracking().Where(r => r.Id == revisionId)
            .Select(r => new ReviewEffectiveRunRevisionRow { Id = r.Id, Name = r.Name, Scope = r.Scope, GraphJson = r.GraphJson }).FirstOrDefaultAsync(ct);

    public Task<string?> LatestRepositoryKeyAsync(ReviewEffectiveSubjectRequest request, string repo, CancellationToken ct) =>
        db.ReviewSubjects.AsNoTracking()
            .Where(s => s.Host == request.Host && s.Repo == repo && s.ProviderRepositoryKey != null)
            .OrderByDescending(s => s.CreatedAt).Select(s => s.ProviderRepositoryKey).FirstOrDefaultAsync(ct);

    public Task<ReviewEffectiveNamedRevisionRow?> NamedRevisionAsync(Guid id, CancellationToken ct) =>
        db.ReviewWorkflowRevisions.AsNoTracking().Where(r => r.Id == id)
            .Select(r => new ReviewEffectiveNamedRevisionRow
            {
                Id = r.Id, Name = r.Name, Hash = r.Hash, Scope = r.Scope, RepositoryKey = r.RepositoryKey, GraphJson = r.GraphJson,
            }).FirstOrDefaultAsync(ct);

    public Task<ReviewEffectiveSavedRevisionRow?> SavedRevisionAsync(string? repositoryKey, CancellationToken ct) =>
        db.ReviewWorkflowRevisions.AsNoTracking()
            .Where(w => w.Scope == ReviewWorkflowScope.Instance
                || (w.Scope == ReviewWorkflowScope.Repository && repositoryKey != null && w.RepositoryKey == repositoryKey))
            .OrderBy(w => w.Scope == ReviewWorkflowScope.Repository ? 0 : 1)
            .ThenByDescending(w => w.CreatedAt).ThenByDescending(w => w.Id)
            .Select(w => new ReviewEffectiveSavedRevisionRow { Id = w.Id, Name = w.Name, Hash = w.Hash, Scope = w.Scope, GraphJson = w.GraphJson })
            .FirstOrDefaultAsync(ct);

    public Task<ReviewEffectiveGraphRow?> LastGoodOverlayAsync(string prefix, CancellationToken ct) =>
        db.ReviewWorkflowRevisions.AsNoTracking().Where(w => w.Scope == null && w.Name.StartsWith(prefix))
            .OrderByDescending(w => w.CreatedAt).Select(w => new ReviewEffectiveGraphRow { Hash = w.Hash, GraphJson = w.GraphJson }).FirstOrDefaultAsync(ct);

    public Task<Guid?> UnscopedRevisionIdAsync(string hash, CancellationToken ct) =>
        db.ReviewWorkflowRevisions.AsNoTracking().Where(w => w.Scope == null && w.Hash == hash)
            .OrderByDescending(w => w.CreatedAt).Select(w => (Guid?)w.Id).FirstOrDefaultAsync(ct);
}
