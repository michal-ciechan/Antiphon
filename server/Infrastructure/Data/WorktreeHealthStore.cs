using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class WorktreeHealthStore(AppDbContext db) : IWorktreeHealthStore
{
    public Task<List<WorktreeHealthTaskFacts>> LoadTasksAsync(CancellationToken ct) =>
        db.AgentTasks
            .AsNoTracking()
            .Select(t => new WorktreeHealthTaskFacts(
                t.Id, t.Status, t.RepoPath, t.WorktreePath, t.WorktreeBranch,
                t.DesktopWorkspaceKind, t.TaskRefWorkspaceBindingId))
            .ToListAsync(ct);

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
