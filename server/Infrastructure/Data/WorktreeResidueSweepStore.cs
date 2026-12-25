using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class WorktreeResidueSweepStore(AppDbContext db) : IWorktreeResidueSweepStore
{
    public void AddRun(WorktreeResidueRun run) => db.WorktreeResidueRuns.Add(run);

    public Task<List<AgentTask>> LoadWorktreeTasksAsync(CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(t => t.WorktreePath != null || t.WorktreeBranch != null)
            .ToListAsync(ct);

    public async Task<List<WorktreeResidueTaskSnapshot>> LoadTaskSnapshotsAsync(CancellationToken ct)
    {
        var rows = await db.AgentTasks
            .AsNoTracking()
            .Where(t => t.WorktreePath != null || t.WorktreeBranch != null)
            .Select(t => new
            {
                t.Id,
                t.Status,
                t.CompletedAt,
                t.WorktreePath,
                t.WorktreeBranch,
                t.MergeTargetRef,
                t.RepoPath,
                t.DesktopWorkspaceKind,
                t.TaskRefWorkspaceBindingId,
                EventTypes = t.Events.Select(e => e.Type)
            })
            .ToListAsync(ct);

        return rows
            .Select(t => new WorktreeResidueTaskSnapshot(
                t.Id,
                t.Status,
                t.CompletedAt,
                t.WorktreePath,
                t.WorktreeBranch,
                t.MergeTargetRef,
                t.RepoPath,
                t.EventTypes.ToList()) { DesktopWorkspaceKind = t.DesktopWorkspaceKind, TaskRefWorkspaceBindingId = t.TaskRefWorkspaceBindingId })
            .ToList();
    }

    public Task<List<AgentTaskLanding>> LoadCleanupLandingsAsync(CancellationToken ct) =>
        db.AgentTaskLandings.AsNoTracking()
            .Where(o => o.Active && o.Cleanup != LandCleanupStatus.Complete && o.Cleanup != LandCleanupStatus.Abandoned
                && (o.Publication == LandPublicationOutcome.Landed || o.Publication == LandPublicationOutcome.AlreadyPresent))
            .ToListAsync(ct);

    public Task<Dictionary<Guid, int>> CountQueuedRetriesAsync(
        IReadOnlyList<Guid> landingIds, string queuedOutcome, CancellationToken ct) =>
        db.WorktreeResidueRunCandidates.AsNoTracking()
            .Where(c => c.LandingOperationId != null && landingIds.Contains(c.LandingOperationId.Value) && c.Outcome == queuedOutcome)
            .GroupBy(c => c.LandingOperationId!.Value)
            .Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.Key, g => g.Count, ct);

    public Task<List<TaskWorktreeRetirement>> LoadActiveRetirementsAsync(CancellationToken ct) =>
        db.TaskWorktreeRetirements.AsNoTracking().Where(r => r.Active).ToListAsync(ct);

    public Task<List<WorktreeResidueCandidateCursor>> LoadCursorsAsync(IReadOnlyList<string> keys, CancellationToken ct) =>
        db.WorktreeResidueCandidateCursors.Where(c => keys.Contains(c.CandidateKey)).ToListAsync(ct);

    public void AddCursor(WorktreeResidueCandidateCursor cursor) => db.WorktreeResidueCandidateCursors.Add(cursor);

    public void AddCandidate(WorktreeResidueRunCandidate candidate) => db.WorktreeResidueRunCandidates.Add(candidate);

    public Task<List<WorktreeResidueRunCandidate>> LoadRunPageAsync(Guid runId, int take, CancellationToken ct) =>
        db.WorktreeResidueRunCandidates.AsNoTracking()
            .Where(c => c.RunId == runId)
            .OrderBy(c => c.EvaluatedAt).ThenBy(c => c.Id)
            .Take(take)
            .ToListAsync(ct);
}
