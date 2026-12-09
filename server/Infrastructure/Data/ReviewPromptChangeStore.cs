using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>
/// CARD-1729 Phase 9, round (d): <see cref="IReviewPromptChangeStore"/> over the context. Each read is the one
/// <c>ReviewPromptChangeService</c> ran, over the <c>id</c> it captured, so its SQL is unchanged.
/// </summary>
public sealed class ReviewPromptChangeStore(AppDbContext db) : IReviewPromptChangeStore
{
    public Task<ReviewPromptChangeRequest?> FindAsync(Guid id, CancellationToken ct) =>
        db.ReviewPromptChangeRequests.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct);

    public Task<ReviewPromptChangeRequest?> FindTrackedAsync(Guid id, CancellationToken ct) =>
        db.ReviewPromptChangeRequests.FirstOrDefaultAsync(r => r.Id == id, ct);

    public void Add(ReviewPromptChangeRequest request) => db.ReviewPromptChangeRequests.Add(request);
}
