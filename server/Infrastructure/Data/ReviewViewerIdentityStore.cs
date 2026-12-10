using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>GitHub #97: the <c>ReviewViewerIdentities</c> table.</summary>
public sealed class ReviewViewerIdentityStore(AppDbContext db) : IReviewViewerIdentityStore
{
    public ReviewViewerIdentity? Find(string identity, string host)
    {
        var (id, storedHost) = Normalize(identity, host);
        return db.ReviewViewerIdentities.AsNoTracking().FirstOrDefault(row => row.Identity == id && row.Host == storedHost);
    }

    public void Upsert(string identity, string host, string login, DateTimeOffset updatedAt)
    {
        var (id, storedHost) = Normalize(identity, host);
        var row = db.ReviewViewerIdentities.FirstOrDefault(existing => existing.Identity == id && existing.Host == storedHost);
        if (row is null)
        {
            row = new ReviewViewerIdentity { Identity = id, Host = storedHost };
            db.ReviewViewerIdentities.Add(row);
        }

        row.Login = login;
        row.UpdatedAt = updatedAt;
        db.SaveChanges();
    }

    public void Delete(string identity, string host)
    {
        var (id, storedHost) = Normalize(identity, host);
        var row = db.ReviewViewerIdentities.FirstOrDefault(existing => existing.Identity == id && existing.Host == storedHost);
        if (row is null)
            return;
        db.ReviewViewerIdentities.Remove(row);
        db.SaveChanges();
    }

    public IReadOnlyList<ReviewViewerIdentity> LoadAll() => db.ReviewViewerIdentities.AsNoTracking().ToList();

    private static (string Identity, string Host) Normalize(string identity, string host) =>
        (identity.Trim().ToLowerInvariant(), host.Trim().ToLowerInvariant());
}
