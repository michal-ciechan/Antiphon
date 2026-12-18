using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>GitHub #344: the review queue's per-person ignores, one row per pull request and person.</summary>
public sealed class ReviewIgnoreStore(AppDbContext db) : IReviewIgnoreStore
{
    public Task<List<ReviewPrIgnore>> ForPrsAsync(IReadOnlyCollection<string> prKeys, CancellationToken ct) =>
        prKeys.Count == 0
            ? Task.FromResult(new List<ReviewPrIgnore>())
            : db.ReviewPrIgnores.AsNoTracking().Where(i => prKeys.Contains(i.PrKey)).OrderBy(i => i.IgnoredAt).ToListAsync(ct);

    public Task<List<ReviewPrIgnore>> ForLoginAsync(string login, CancellationToken ct) =>
        db.ReviewPrIgnores.AsNoTracking().Where(i => i.Login == login).OrderBy(i => i.IgnoredAt).ToListAsync(ct);

    public async Task SetAsync(ReviewPrIgnore ignore, CancellationToken ct)
    {
        var row = await db.ReviewPrIgnores.FirstOrDefaultAsync(i => i.PrKey == ignore.PrKey && i.Login == ignore.Login, ct);
        if (row is null)
        {
            row = new ReviewPrIgnore { Id = ignore.Id == Guid.Empty ? Guid.NewGuid() : ignore.Id, PrKey = ignore.PrKey, Login = ignore.Login };
            db.ReviewPrIgnores.Add(row);
        }

        row.DisplayName = ignore.DisplayName;
        row.IgnoredAt = ignore.IgnoredAt;
        row.HeadSha = ignore.HeadSha;
        row.GateId = ignore.GateId;
        row.WasAssigned = ignore.WasAssigned;
        row.WasNamed = ignore.WasNamed;
        await db.SaveChangesAsync(ct);
    }

    public async Task<bool> RemoveAsync(string prKey, string login, CancellationToken ct) =>
        await db.ReviewPrIgnores.Where(i => i.PrKey == prKey && i.Login == login).ExecuteDeleteAsync(ct) > 0;
}
