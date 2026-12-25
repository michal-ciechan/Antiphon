namespace Antiphon.Server.Application.Review.Execution;

internal static class ReviewTemplateHistory
{
    internal static async Task<string?> PreviousAsync(ReviewWalk walk, CancellationToken ct)
    {
        var earlier = await walk.Store.EarlierRunAsync(walk.Key, walk.Run.Subject, ct);
        if (earlier is null)
            return null;

        var verdicts = await walk.Store.EarlierVerdictsAsync(earlier, ct);
        return ReviewWalk.ToJson(new { Earlier = earlier, Verdicts = verdicts });
    }

    internal static async Task<string> FindingsAsync(ReviewWalk walk, string path, CancellationToken ct)
    {
        var rows = await walk.Store.EarlierFindingsAsync(walk.Key, walk.Run.Subject, path, ct);
        return ReviewWalk.ToJson(rows);
    }
}
