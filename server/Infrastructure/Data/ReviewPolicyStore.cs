using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>GitHub #160: <see cref="IReviewPolicyStore"/> over the scoped <see cref="AppDbContext"/>.</summary>
public sealed class ReviewPolicyStore(AppDbContext db) : IReviewPolicyStore
{
    public async Task<IReadOnlyList<ReviewPolicyLayer>> ListAsync(CancellationToken ct) =>
        await db.ReviewPolicyLayers.AsNoTracking().Where(l => !l.Deleted).OrderBy(l => l.Scope).ThenBy(l => l.Key).ToListAsync(ct);

    public Task<ReviewPolicyLayer?> FindAsync(string scope, string key, CancellationToken ct) =>
        db.ReviewPolicyLayers.AsNoTracking().FirstOrDefaultAsync(l => l.Scope == scope && l.Key == key, ct);

    public async Task<ReviewPolicyLayer?> WriteAsync(string scope, string key, string? policyJson, string actor, string? reason, DateTime now,
        CancellationToken ct)
    {
        var layer = await db.ReviewPolicyLayers.FirstOrDefaultAsync(l => l.Scope == scope && l.Key == key, ct);
        if (policyJson is null && (layer is null || layer.Deleted))
            return null;
        if (layer is null)
        {
            layer = new ReviewPolicyLayer { Id = Guid.NewGuid(), Scope = scope, Key = key };
            db.ReviewPolicyLayers.Add(layer);
        }

        layer.Revision++;
        layer.PolicyJson = policyJson ?? "{}";
        layer.Deleted = policyJson is null;
        layer.UpdatedBy = actor;
        layer.UpdatedAt = now;
        layer.Reason = reason;
        db.ReviewPolicyLayerRevisions.Add(new ReviewPolicyLayerRevision
        {
            LayerId = layer.Id, Revision = layer.Revision, PolicyJson = layer.PolicyJson, UpdatedBy = actor, UpdatedAt = now, Reason = reason,
            Deleted = layer.Deleted,
        });
        // A concurrent write of the same layer collides on the (layer, revision) key and fails rather than losing a revision.
        await db.SaveChangesAsync(ct);
        return layer;
    }

    public async Task<IReadOnlyList<ReviewPolicyLayerRevision>> RevisionsAsync(string scope, string key, CancellationToken ct)
    {
        var layer = await FindAsync(scope, key, ct);
        if (layer is null)
            return [];
        return await db.ReviewPolicyLayerRevisions.AsNoTracking().Where(r => r.LayerId == layer.Id)
            .OrderByDescending(r => r.Revision).ToListAsync(ct);
    }
}
