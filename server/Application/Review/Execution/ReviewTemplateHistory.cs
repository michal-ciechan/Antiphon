using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Application.Review.Execution;

internal static class ReviewTemplateHistory
{
    internal static async Task<string?> PreviousAsync(ReviewWalk walk, CancellationToken ct)
    {
        var subject = walk.Run.Subject;
        var earlier = await walk.Db.ReviewRuns.AsNoTracking()
            .Where(run => !run.DryRun && run.Id != walk.Run.Id && run.StartedAt < walk.Run.StartedAt
                && (run.SubjectId == subject.Id || subject.ProviderRepositoryKey != null
                    && run.GitHubRepositoryKey == subject.ProviderRepositoryKey && run.GitHubPrNumber == subject.PrNumber))
            .OrderByDescending(run => run.StartedAt).ThenBy(run => run.Id)
            .Select(run => new { run.Id, run.Status, run.Categories, run.NeedsHumanApproval }).FirstOrDefaultAsync(ct);
        if (earlier is null)
            return null;

        var verdicts = await walk.Db.ReviewNodeExecutions.AsNoTracking()
            .Where(node => node.RunId == earlier.Id && node.Outcome != null)
            .OrderByDescending(node => node.CompletedAt).ThenBy(node => node.Id)
            .Select(node => new { node.Outcome, node.Status }).Take(32).ToListAsync(ct);
        return ReviewWalk.ToJson(new { Earlier = earlier, Verdicts = verdicts });
    }

    internal static async Task<string> FindingsAsync(ReviewWalk walk, string path, CancellationToken ct)
    {
        var subject = walk.Run.Subject;
        var earlier = walk.Db.ReviewRuns.AsNoTracking()
            .Where(run => !run.DryRun && run.Id != walk.Run.Id && run.StartedAt < walk.Run.StartedAt
                && (run.SubjectId == subject.Id || subject.ProviderRepositoryKey != null
                    && run.GitHubRepositoryKey == subject.ProviderRepositoryKey));
        var rows = await (from finding in walk.Db.ReviewFindings.AsNoTracking()
                          join run in earlier on finding.RunId equals run.Id
                          where finding.FilePath == path
                          orderby finding.UpdatedAt descending, finding.Id
                          select new
                          {
                              run.GitHubPrNumber,
                              finding.CheckId,
                              finding.Title,
                              finding.Status,
                              finding.LineStart,
                              LastAction = finding.Events.OrderByDescending(entry => entry.CreatedAt)
                                  .ThenBy(entry => entry.Id).Select(entry => new { entry.Action, entry.ReasonCategory }).FirstOrDefault(),
                          }).Take(50).ToListAsync(ct);
        return ReviewWalk.ToJson(rows);
    }
}
