using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>GitHub #276: the cost report's reads: runs in a window (or one run) with their iterations, node costs, findings and responses.</summary>
public sealed class ReviewCostReportStore(AppDbContext db) : IReviewCostReportStore
{
    public async Task<ReviewCostData> LoadAsync(ReviewRunScope scope, ReviewCostQuery query, CancellationToken ct)
    {
        var runs = db.ReviewRuns.AsNoTracking().Where(run => !run.DryRun && run.EvalId == null);
        if (scope.RepositoryKeys is { } grants)
        {
            var keys = grants.ToArray();
            runs = runs.Where(run => run.Subject.Host == ReviewHost.GitHub && run.Subject.ProviderRepositoryKey != null
                && keys.Contains(run.Subject.ProviderRepositoryKey));
        }

        if (query.RunId is { } runId)
            runs = runs.Where(run => run.Id == runId);
        else
            runs = runs.Where(run => run.StartedAt >= query.Since && run.StartedAt < query.Until);
        if (query.Repo is { Length: > 0 } repo)
        {
            var lower = repo.ToLowerInvariant();
            runs = runs.Where(run => run.Subject.Repo.ToLower() == lower);
        }

        var rows = await runs.OrderByDescending(run => run.StartedAt).ThenBy(run => run.Id).Take(query.MaxRuns + 1)
            .Select(run => new ReviewCostRunRow(run.Id, run.Subject.Repo, run.Subject.PrNumber, run.Subject.Title, run.Subject.AuthorLogin,
                run.Subject.OwnerTeams, run.CostUsd, run.StartedAt, run.Subject.Url))
            .ToListAsync(ct);
        var truncated = rows.Count > query.MaxRuns;
        if (truncated)
            rows.RemoveAt(rows.Count - 1);
        if (rows.Count == 0)
            return new([], [], [], [], [], truncated);

        var ids = rows.Select(r => r.RunId).ToArray();
        var iterations = await db.ReviewIterations.AsNoTracking().Where(i => ids.Contains(i.RunId))
            .Select(i => new ReviewCostIterationRow(i.RunId, i.Iteration, i.Round, i.Trigger, i.StartedAt))
            .ToListAsync(ct);
        var limit = query.LimitOutcome;
        var nodes = await db.ReviewNodeExecutions.AsNoTracking().Where(n => ids.Contains(n.RunId))
            .GroupBy(n => new { n.RunId, n.Iteration })
            .Select(g => new
            {
                g.Key.RunId, g.Key.Iteration, Cost = g.Sum(n => n.CostUsd), Limit = g.Sum(n => n.Outcome == limit ? 1 : 0),
                // GitHub #279: ReviewNodeExecution.IsSuperseded.
                Superseded = g.Sum(n => n.Status == ReviewNodeStatus.Superseded
                    || n.Status == ReviewNodeStatus.Skipped && n.Outcome == ReviewNodeExecution.SupersededOutcome ? n.CostUsd : 0m),
            })
            .ToListAsync(ct);
        var findings = await db.ReviewFindings.AsNoTracking().Where(f => ids.Contains(f.RunId))
            .Select(f => new
            {
                f.RunId, f.CreatedAt, f.Status, f.Flags, f.UpdatedAt,
                LastFixed = f.Events.Where(e => e.Action == ReviewFindingAction.Fixed).Max(e => (DateTime?)e.CreatedAt),
            })
            .ToListAsync(ct);
        var human = await (from e in db.ReviewFindingEvents.AsNoTracking()
                           join f in db.ReviewFindings.AsNoTracking() on e.FindingId equals f.Id
                           where ids.Contains(f.RunId) && !e.ActorLogin.EndsWith("[bot]")
                           select new ReviewCostHumanEventRow(f.RunId, e.CreatedAt))
            .ToListAsync(ct);
        // GitHub #357: runs from before #214 stored a cost without the reviewer fan-out calls, and the column was never backfilled. Their
        // node executions hold the whole spend, as the run page's actual cost sums them; a later run's stored cost also holds calls
        // outside every node (the fix check), so a run costs the larger of the two, and its rounds never add up to more than the run.
        var nodeTotals = nodes.GroupBy(n => n.RunId).ToDictionary(g => g.Key, g => g.Sum(n => n.Cost));
        rows = rows.Select(r => nodeTotals.TryGetValue(r.RunId, out var spent) && spent > r.CostUsd ? r with { CostUsd = spent } : r).ToList();
        return new(
            rows,
            iterations,
            nodes.Select(n => new ReviewCostNodeRow(n.RunId, n.Iteration, n.Cost, n.Limit > 0, n.Superseded)).ToList(),
            findings.Select(f => new ReviewCostFindingRow(f.RunId, f.CreatedAt, f.Status, f.Flags,
                f.Status == ReviewFindingStatus.Fixed ? f.LastFixed ?? f.UpdatedAt : null)).ToList(),
            human,
            truncated);
    }

    public async Task<IReadOnlyList<ReviewCostTeamMember>> TeamMembersAsync(CancellationToken ct)
    {
        var rows = await db.Set<TeamMembership>().AsNoTracking()
            .Where(m => m.Override == TeamMembership.OverrideInclude || (m.Override == null && m.Synced))
            .OrderBy(m => m.TeamKey).ThenBy(m => m.Login)
            .Select(m => new ReviewCostTeamMember(m.TeamKey, m.Login))
            .ToListAsync(ct);
        return rows;
    }
}
