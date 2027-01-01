using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class WorktreeHealthStore(AppDbContext db) : IWorktreeHealthStore
{
    public Task<List<WorktreeHealthSource>> LoadSourcesAsync(CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => t.RepoPath != null && (!string.IsNullOrWhiteSpace(t.WorktreePath)
                || !string.IsNullOrWhiteSpace(t.WorktreeBranch)))
            .GroupBy(t => t.RepoPath!)
            .Select(g => new WorktreeHealthSource(g.Key, EF.Functions.ArrayAgg(
                g.Where(t => t.DesktopWorkspaceKind == DesktopWorkspaceKind.RefOnly).Select(t => t.Id)) ?? Array.Empty<Guid>()))
            .ToListAsync(ct);

    public Task<List<WorktreeHealthTaskFacts>> LoadTasksAsync(IReadOnlySet<string> shortIds, CancellationToken ct)
    {
        if (shortIds.Count == 0) return Task.FromResult(new List<WorktreeHealthTaskFacts>());

        // One batch of closed primary-key ranges, including both endpoints of every prefix.
        var ranges = shortIds.Select(TaskShortId.Range).ToArray();
        var starts = ranges.Select(r => r.First).ToArray();
        var ends = ranges.Select(r => r.Last).ToArray();
        return db.Database.SqlQuery<WorktreeHealthTaskFacts>($"""
            SELECT t."Id", t."Status", t."RepoPath", t."WorktreePath", t."WorktreeBranch",
                   t."DesktopWorkspaceKind", t."TaskRefWorkspaceBindingId"
            FROM "AgentTasks" AS t
            JOIN unnest({starts}, {ends}) AS r(lo, hi) ON t."Id" BETWEEN r.lo AND r.hi
            """).ToListAsync(ct);
    }

    public Task<WorktreeHealthFinding?> FindOpenAsync(
        string repoPath, string branch, WorktreeHealthShape shape, CancellationToken ct) =>
        db.WorktreeHealthFindings.FirstOrDefaultAsync(
            f => f.RepoPath == repoPath
                 && f.Branch == branch
                 && f.Shape == shape
                 && f.ClearedAt == null,
            ct);

    public void Add(WorktreeHealthFinding finding) => db.WorktreeHealthFindings.Add(finding);

    public Task<List<WorktreeHealthFinding>> LoadUnclearedAsync(CancellationToken ct) =>
        db.WorktreeHealthFindings
            .Where(f => f.ClearedAt == null)
            .ToListAsync(ct);

    public Task<List<WorktreeHealthFinding>> LoadLiveAsync(CancellationToken ct) =>
        db.WorktreeHealthFindings
            .AsNoTracking()
            .Where(f => f.ClearedAt == null)
            .OrderBy(f => f.FirstSeenAt)
            .ToListAsync(ct);
}
