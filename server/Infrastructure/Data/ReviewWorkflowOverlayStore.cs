using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>CARD-1729 Phase 9: <see cref="IReviewWorkflowOverlayStore"/> over the request's context.</summary>
public sealed class ReviewWorkflowOverlayStore(AppDbContext db) : IReviewWorkflowOverlayStore
{
    public Task<List<ReviewWorkflowRevisionGraphRow>> UnscopedRevisionsNamedAsync(string name, CancellationToken ct) =>
        db.ReviewWorkflowRevisions.AsNoTracking()
            .Where(row => row.Scope == null && row.Name == name)
            .Select(row => new ReviewWorkflowRevisionGraphRow { Name = row.Name, Hash = row.Hash, GraphJson = row.GraphJson })
            .ToListAsync(ct);

    public Task<ReviewSourcePinEvent?> FindPinAsync(string configSha, string fromSha, string toSha, CancellationToken ct) =>
        db.ReviewSourcePinEvents
            .Where(row => row.SourceName == IReviewWorkflowOverlayStore.SourceName && row.ConfigSha == configSha && row.FromSha == fromSha && row.ToSha == toSha)
            .OrderByDescending(row => row.At).ThenByDescending(row => row.Id)
            .FirstOrDefaultAsync(ct);

    public Task<string?> UnscopedGraphJsonAsync(string hash, CancellationToken ct) =>
        db.ReviewWorkflowRevisions.AsNoTracking()
            .Where(row => row.Scope == null && row.Hash == hash)
            .Select(row => row.GraphJson)
            .FirstOrDefaultAsync(ct);

    public Task<Guid?> UnscopedRevisionIdAsync(string hash, CancellationToken ct) =>
        db.ReviewWorkflowRevisions.Where(row => row.Scope == null && row.Hash == hash)
            .Select(row => (Guid?)row.Id).SingleOrDefaultAsync(ct);

    public async Task AddRevisionOrForgetAsync(ReviewWorkflowRevision revision, CancellationToken ct)
    {
        db.ReviewWorkflowRevisions.Add(revision);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            db.Entry(revision).State = EntityState.Detached;
        }
    }

    public void AddPin(ReviewSourcePinEvent pin) => db.ReviewSourcePinEvents.Add(pin);

    public void RemovePin(ReviewSourcePinEvent pin) => db.ReviewSourcePinEvents.Remove(pin);

    // The save interceptor that owns this arm is registered only when review Kafka events are on.
    // Enqueue is that arm, and it dedupes when the interceptor also runs on the same save.
    public void EnqueuePinMoved(ReviewSourcePinEvent pin) =>
        ReviewOutboxCapture.Enqueue(db, Guid.Empty, "review.source.pin_moved",
            new { pin.Id, pin.SourceName, pin.FromSha, pin.ToSha, pin.ConfigSha, pin.Actor },
            "review:source:" + pin.SourceName);

    public Task<ReviewSourcePinEvent?> NewestPendingAsync(CancellationToken ct) =>
        db.ReviewSourcePinEvents
            .Where(row => row.SourceName == IReviewWorkflowOverlayStore.SourceName && row.Action == IReviewWorkflowOverlayStore.Pending)
            .OrderByDescending(row => row.At).ThenByDescending(row => row.Id)
            .FirstOrDefaultAsync(ct);

    public Task<ReviewSourcePinEvent?> PendingForToShaAsync(string toSha, CancellationToken ct) =>
        db.ReviewSourcePinEvents
            .Where(row => row.SourceName == IReviewWorkflowOverlayStore.SourceName && row.Action == IReviewWorkflowOverlayStore.Pending && row.ToSha == toSha)
            .OrderByDescending(row => row.At).ThenByDescending(row => row.Id)
            .FirstOrDefaultAsync(ct);
}
