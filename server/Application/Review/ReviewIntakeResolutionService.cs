using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// <c>POST /api/review-runs/resolve</c>: reads what was typed into "New review" and reports what it is
/// and how it was read. It gives <see cref="ReviewIntakeResolver"/> what the database knows (the latest
/// runs, the GitHub repos already reviewed, and whether a run exists for a change) and creates nothing.
/// </summary>
public sealed class ReviewIntakeResolutionService(AppDbContext db, ReviewIntakeResolver resolver, IOptions<ReviewIntakeSettings> settings)
{
    /// <summary>The model is never shown more runs than this, whatever <c>Review:Intake:RecentRuns</c> says.</summary>
    public const int MaxRecentRuns = 100;

    /// <summary>Longer text than this is a 422: nobody types a change to review at that length.</summary>
    public const int MaxTextChars = 4_000;

    /// <summary>GitHub repos of past runs offered as known repos.</summary>
    public const int MaxKnownRepos = 200;

    public async Task<ReviewIntakeResolutionDto> ResolveAsync(string? text, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new ValidationException("text", "Type or paste what to review: a pull request link, owner/repo#number, or a local folder.");
        if (text.Length > MaxTextChars)
            throw new ValidationException("text", $"That is too long to read as a change to review ({MaxTextChars} characters at most).");

        var limit = Math.Clamp(settings.Value.RecentRuns, 0, MaxRecentRuns);
        var recent = limit == 0
            ? []
            : await db.ReviewRuns.AsNoTracking()
                .OrderByDescending(r => r.UpdatedAt)
                .Take(limit)
                .Select(r => new ReviewIntakeKnownRun(r.Subject.Host, r.Subject.Repo, r.Subject.PrNumber, r.Subject.Title, r.Subject.HeadRef, r.Subject.AuthorLogin))
                .ToListAsync(ct);
        var repos = await db.ReviewSubjects.AsNoTracking()
            .Where(s => s.Host == ReviewHost.GitHub)
            .Select(s => s.Repo)
            .Distinct()
            .OrderBy(r => r)
            .Take(MaxKnownRepos)
            .ToListAsync(ct);
        return await resolver.ResolveAsync(text, new ReviewIntakeKnowledge(recent, repos, FindRunAsync), ct);
    }

    /// <summary>
    /// The latest run for the same change: a GitHub PR by repo and number, a local change by repo and
    /// head commit. A repo name matches whatever its case.
    /// </summary>
    private async Task<Guid?> FindRunAsync(ReviewIntakeChange change, CancellationToken ct)
    {
        var repo = change.Repo.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
        var runs = db.ReviewRuns.AsNoTracking()
            .Where(r => r.Subject.Host == change.Host && EF.Functions.ILike(r.Subject.Repo, repo, "\\"));
        if (change.Host == ReviewHost.GitHub)
            runs = runs.Where(r => r.Subject.PrNumber == change.PrNumber);
        else if (change.HeadSha is { Length: > 0 } head)
            runs = runs.Where(r => r.Subject.HeadSha == head);
        else
            return null;
        return await runs.OrderByDescending(r => r.UpdatedAt).Select(r => (Guid?)r.Id).FirstOrDefaultAsync(ct);
    }
}
