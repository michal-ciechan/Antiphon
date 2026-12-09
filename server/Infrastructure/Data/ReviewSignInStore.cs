using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class ReviewSignInStore(AppDbContext db) : IReviewSignInStore
{
    public Task<List<string>> ListReviewedGitHubReposAsync(CancellationToken ct) =>
        db.ReviewSubjects.AsNoTracking().Where(s => s.Host == ReviewHost.GitHub).Select(s => s.Repo).Distinct().ToListAsync(ct);
}
