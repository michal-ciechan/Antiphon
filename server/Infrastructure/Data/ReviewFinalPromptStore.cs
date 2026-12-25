using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>
/// CARD-1729 Phase 9, round (d): <see cref="IReviewFinalPromptStore"/> over the context. Each query is the one
/// <c>ReviewFinalPromptService</c> ran, over a value of the name it captured (<c>runId</c>, <c>id</c>, <c>repo</c>), so its SQL is unchanged.
/// </summary>
public sealed class ReviewFinalPromptStore(AppDbContext db) : IReviewFinalPromptStore
{
    public Task<List<ReviewContextPack>> ContextPacksAsync(Guid runId, CancellationToken ct) =>
        db.ReviewContextPacks.AsNoTracking().Where(p => p.RunId == runId).ToListAsync(ct);

    public Task<List<ReviewPromptChangeRequest>> ChangeRequestsAsync(Guid? runId, string? repo, CancellationToken ct)
    {
        var query = db.ReviewPromptChangeRequests.AsNoTracking();
        query = runId is { } id ? query.Where(r => r.RunId == id) : query.Where(r => r.Repo == repo);
        return query.OrderByDescending(r => r.CreatedAt).Take(50).ToListAsync(ct);
    }
}
