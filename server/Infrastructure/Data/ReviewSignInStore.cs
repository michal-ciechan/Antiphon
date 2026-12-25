using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class ReviewSignInStore(AppDbContext db) : IReviewSignInStore
{
    public Task<List<string>> ListReviewedGitHubReposAsync(CancellationToken ct) =>
        db.ReviewSubjects.AsNoTracking().Where(s => s.Host == ReviewHost.GitHub).Select(s => s.Repo).Distinct().ToListAsync(ct);

    public async Task<Dictionary<string, string>> GitHubRepoNamesAsync(IReadOnlyCollection<string> keys, CancellationToken ct)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        if (keys.Count == 0)
            return names;
        var wanted = keys.Distinct(StringComparer.Ordinal).ToArray();
        var rows = await db.ReviewSubjects.AsNoTracking()
            .Where(s => s.Host == ReviewHost.GitHub && s.ProviderRepositoryKey != null && wanted.Contains(s.ProviderRepositoryKey))
            .GroupBy(s => s.ProviderRepositoryKey!)
            .Select(g => g.OrderByDescending(s => s.CreatedAt).Select(s => new { Key = g.Key, s.Repo }).First())
            .ToListAsync(ct);
        foreach (var row in rows)
            names.TryAdd(row.Key, row.Repo);
        return names;
    }
}
