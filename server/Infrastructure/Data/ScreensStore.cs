using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>GitHub #238: <see cref="IScreensStore"/> on the app database.</summary>
public sealed class ScreensStore(AppDbContext db) : IScreensStore
{
    private IQueryable<ScreensRun> Runs => db.Set<ScreensRun>().AsNoTracking();

    public Task<ScreensRun?> GetRunAsync(Guid id, CancellationToken ct) => Runs.FirstOrDefaultAsync(r => r.Id == id, ct);

    public async Task<List<ScreensCandidate>> CandidatesAsync(int take, CancellationToken ct)
    {
        var flows = await db.Set<ChangeFlow>().AsNoTracking()
            .Where(f => f.Active && f.PrNumber != null && f.Repo != "")
            .OrderByDescending(f => f.UpdatedAt).Take(Math.Max(take * 4, 50))
            .Select(f => new { f.Id, f.Host, f.Repo, Pr = f.PrNumber!.Value })
            .ToListAsync(ct);
        var result = new List<ScreensCandidate>();
        foreach (var flow in flows)
        {
            var head = await db.Set<ReviewRun>().AsNoTracking()
                .Where(r => !r.DryRun && r.Subject.Repo == flow.Repo && r.Subject.PrNumber == flow.Pr)
                .OrderByDescending(r => r.StartedAt)
                .Select(r => new { r.Status, r.Subject.HeadSha, r.Subject.BaseSha, r.Subject.HeadRef })
                .FirstOrDefaultAsync(ct);
            if (head is null || head.HeadSha.Length == 0 || head.Status is ReviewRunStatus.Merged or ReviewRunStatus.Closed)
                continue;
            if (await Runs.AnyAsync(r => r.Repo == flow.Repo && r.PrNumber == flow.Pr && r.HeadSha == head.HeadSha, ct))
                continue;
            result.Add(new ScreensCandidate(flow.Id, flow.Host, flow.Repo, flow.Pr, head.HeadSha, head.BaseSha, head.HeadRef));
            if (result.Count >= take)
                break;
        }

        return result;
    }

    public Task<ScreensRun?> RunForHeadAsync(string repo, int prNumber, string headSha, CancellationToken ct) =>
        Runs.FirstOrDefaultAsync(r => r.Repo == repo && r.PrNumber == prNumber && r.HeadSha == headSha, ct);

    public async Task<ScreensRun?> LatestAsync(string repo, int prNumber, CancellationToken ct) =>
        await Runs.Where(r => r.Repo == repo && r.PrNumber == prNumber && r.Status != ScreensRun.Skipped)
            .OrderByDescending(r => r.CreatedAt).FirstOrDefaultAsync(ct)
        ?? await Runs.Where(r => r.Repo == repo && r.PrNumber == prNumber).OrderByDescending(r => r.CreatedAt).FirstOrDefaultAsync(ct);

    public async Task<bool> AddRunAsync(ScreensRun run, CancellationToken ct)
    {
        db.Set<ScreensRun>().Add(run);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException)
        {
            return false;
        }
        finally
        {
            db.Entry(run).State = EntityState.Detached;
        }
    }

    public async Task<ScreensRun?> ClaimNextAsync(DateTime now, CancellationToken ct)
    {
        var next = await Runs.Where(r => r.Status == ScreensRun.Queued).OrderBy(r => r.CreatedAt).Select(r => r.Id).FirstOrDefaultAsync(ct);
        if (next == Guid.Empty)
            return null;
        var claimed = await db.Set<ScreensRun>().Where(r => r.Id == next && r.Status == ScreensRun.Queued)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, ScreensRun.Running).SetProperty(r => r.StartedAt, now), ct);
        return claimed == 1 ? await GetRunAsync(next, ct) : null;
    }

    public async Task SaveRunAsync(ScreensRun run, CancellationToken ct)
    {
        foreach (var stale in db.ChangeTracker.Entries<ScreensRun>().Where(e => e.Entity.Id == run.Id && !ReferenceEquals(e.Entity, run)).ToList())
            stale.State = EntityState.Detached;
        db.Set<ScreensRun>().Update(run);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        finally
        {
            db.Entry(run).State = EntityState.Detached;
        }
    }

    public Task<int> FailInterruptedAsync(DateTime before, DateTime now, CancellationToken ct) =>
        db.Set<ScreensRun>().Where(r => r.Status == ScreensRun.Running && r.StartedAt < before)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, ScreensRun.Failed)
                .SetProperty(r => r.Reason, "Interrupted (the server restarted or the run hung).")
                .SetProperty(r => r.FinishedAt, now), ct);

    public async Task ReplaceShotsAsync(Guid runId, IReadOnlyList<ScreenShot> shots, CancellationToken ct)
    {
        await db.Set<ScreenShot>().Where(s => s.RunId == runId).ExecuteDeleteAsync(ct);
        if (shots.Count == 0)
            return;
        db.Set<ScreenShot>().AddRange(shots);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        finally
        {
            foreach (var shot in shots)
                db.Entry(shot).State = EntityState.Detached;
        }
    }

    public Task<List<ScreenShot>> ShotsAsync(Guid runId, CancellationToken ct) =>
        db.Set<ScreenShot>().AsNoTracking().Where(s => s.RunId == runId).OrderBy(s => s.Title).ThenBy(s => s.Name).ThenBy(s => s.Viewport).ToListAsync(ct);

    public Task<List<ScreenComment>> CommentsAsync(string repo, int prNumber, CancellationToken ct) =>
        db.Set<ScreenComment>().AsNoTracking().Where(c => c.Repo == repo && c.PrNumber == prNumber).OrderBy(c => c.CreatedAt).ToListAsync(ct);

    public async Task AddCommentAsync(ScreenComment comment, CancellationToken ct)
    {
        db.Set<ScreenComment>().Add(comment);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        finally
        {
            db.Entry(comment).State = EntityState.Detached;
        }
    }

    public Task MarkCommentsSentAsync(IReadOnlyCollection<Guid> ids, string sentTo, Guid? fixId, DateTime now, CancellationToken ct) =>
        db.Set<ScreenComment>().Where(c => ids.Contains(c.Id))
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.State, ScreenComment.Sent).SetProperty(c => c.SentTo, sentTo)
                .SetProperty(c => c.FixId, fixId).SetProperty(c => c.UpdatedAt, now), ct);

    public Task<List<ScreensRun>> ExpiredAsync(DateTime before, int take, CancellationToken ct) =>
        Runs.Where(r => r.CreatedAt < before && r.Status != ScreensRun.Running && r.Status != ScreensRun.Queued
                && Runs.Any(newer => newer.Repo == r.Repo && newer.PrNumber == r.PrNumber && newer.CreatedAt > r.CreatedAt
                    // GitHub #240: a scenario book (PR 0) is kept until a newer book is done; a newer skipped head does not replace it.
                    && (r.PrNumber != 0 || newer.Status == ScreensRun.Done)))
            .OrderBy(r => r.CreatedAt).Take(take).ToListAsync(ct);

    public async Task DeleteRunAsync(Guid id, CancellationToken ct)
    {
        await db.Set<ScreenShot>().Where(s => s.RunId == id).ExecuteDeleteAsync(ct);
        await db.Set<ScreensRun>().Where(r => r.Id == id).ExecuteDeleteAsync(ct);
    }

    public async Task<List<ScreensRun>> RecentDoneAsync(DateTime since, int take, CancellationToken ct)
    {
        var runs = await Runs.Where(r => r.Status == ScreensRun.Done && r.Changed > 0 && r.CreatedAt >= since && r.PrNumber > 0)
            .OrderByDescending(r => r.CreatedAt).Take(take * 3).ToListAsync(ct);
        return runs.GroupBy(r => (r.Repo, r.PrNumber)).Select(g => g.First()).Take(take).ToList();
    }

    public async Task<List<(ReviewHost Host, string Repo)>> ScreensReposAsync(DateTime since, CancellationToken ct)
    {
        var rows = await Runs.Where(r => r.PrNumber > 0 && r.CreatedAt >= since && r.Status != ScreensRun.Skipped)
            .Select(r => new { r.Host, r.Repo }).Distinct().ToListAsync(ct);
        return rows.Select(r => (r.Host, r.Repo)).DistinctBy(r => (r.Host, r.Repo.ToLowerInvariant())).OrderBy(r => r.Repo).ToList();
    }

    public Task<ScreensRun?> LatestDoneAsync(string repo, int prNumber, CancellationToken ct) =>
        Runs.Where(r => r.Repo == repo && r.PrNumber == prNumber && r.Status == ScreensRun.Done).OrderByDescending(r => r.CreatedAt).FirstOrDefaultAsync(ct);

    public Task<List<ScenarioScoreOverride>> OverridesAsync(ReviewHost host, string repo, CancellationToken ct) =>
        db.Set<ScenarioScoreOverride>().AsNoTracking().Where(o => o.Host == host && o.Repo == repo).ToListAsync(ct);

    public async Task SaveOverrideAsync(ScenarioScoreOverride entry, CancellationToken ct)
    {
        var existing = await db.Set<ScenarioScoreOverride>().FirstOrDefaultAsync(o => o.Host == entry.Host && o.Repo == entry.Repo
            && o.StoryId == entry.StoryId && o.Viewport == entry.Viewport, ct);
        if (existing is null)
        {
            db.Set<ScenarioScoreOverride>().Add(entry);
        }
        else
        {
            existing.Simple = entry.Simple;
            existing.Obvious = entry.Obvious;
            existing.Note = entry.Note;
            existing.By = entry.By;
            existing.UpdatedAt = entry.UpdatedAt;
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        finally
        {
            db.Entry(existing ?? entry).State = EntityState.Detached;
        }
    }
}
