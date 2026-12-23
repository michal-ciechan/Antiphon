using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class WorktreeResidueSweepStore(AppDbContext db) : IWorktreeResidueSweepStore
{
    public async Task<IReadOnlyDictionary<Guid, ResidueCard>> LoadCardsAsync(Guid[] cardIds, CancellationToken ct) =>
        await db.Cards.AsNoTracking().Where(c => cardIds.Contains(c.Id))
            .Select(c => new ResidueCard(c.Id, c.BoardId, c.Board.ProjectId, c.Status,
                db.CardRevisions.Where(r => r.CardId == c.Id && r.ToStatus != null && r.FromStatus != r.ToStatus)
                    .OrderByDescending(r => r.RevisionNumber)
                    .Select(r => r.ToStatus == CardStatus.Done ? (Guid?)r.Id : null).FirstOrDefault()))
            .ToDictionaryAsync(c => c.Id, ct);

    public Task<CardWorktreeCleanupEndpoint> ReadEndpointAsync(Guid id, CancellationToken ct) =>
        db.CardWorktreeCleanupEndpoints.Include(e => e.Target).SingleAsync(e => e.Id == id, ct);

    public Task<List<CardWorktreeCleanupEndpoint>> LoadEndpointsAsync(Guid[] taskIds, CancellationToken ct) =>
        db.CardWorktreeCleanupEndpoints.AsNoTracking().Include(e => e.Target).ThenInclude(t => t.Cleanup)
            .Where(e => taskIds.Contains(e.Target.TaskId) && e.State != CardWorktreeCleanupEndpointState.Revoked)
            .ToListAsync(ct);

    public Task<List<WorktreeResidueRunCandidate>> LoadInterruptedVisitsAsync(Guid[] taskIds, CancellationToken ct) =>
        (from run in db.WorktreeResidueRuns
         join visit in db.WorktreeResidueRunCandidates on run.Id equals visit.RunId
         where run.FinishedAt == null && visit.TaskId.HasValue && taskIds.Contains(visit.TaskId.Value)
             && visit.EndpointId != null && visit.AcceptedAt != null && visit.ReasonCode == "admitted" && visit.OperationId == null
         select visit).ToListAsync(ct);

    public async Task<WorktreeResidueRun> LockRunAsync(Guid id, CancellationToken ct)
    {
        var run = await db.WorktreeResidueRuns
            .FromSqlInterpolated($"""SELECT * FROM "WorktreeResidueRuns" WHERE "Id" = {id} FOR UPDATE""")
            .AsNoTracking().SingleAsync(ct);
        // Keep in-progress counters on the tracked header. Only the debit is shared by claimants.
        var current = db.WorktreeResidueRuns.Local.FindEntry(id)?.Entity;
        if (current is null) return db.Attach(run).Entity;
        current.ActionsAccepted = run.ActionsAccepted;
        current.FinishedAt = run.FinishedAt;
        return current;
    }

    public Task<bool> HasAdmissionAsync(Guid runId, string key, CancellationToken ct) =>
        db.WorktreeResidueRunCandidates.AnyAsync(c => c.RunId == runId && c.ActionKey == key, ct);

    // Two overlapping sweeps can both see the first evaluation. Seed missing keys in
    // a consistent order so neither cursor insertion conflicts with the other's work.
    public Task EnsureCursorsAsync(string[] keys, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "WorktreeResidueCandidateCursors" ("Id", "CandidateKey", "LastEvaluatedAt")
            SELECT gen_random_uuid(), k, '-infinity' FROM unnest({keys}) AS k ORDER BY k
            ON CONFLICT ("CandidateKey") DO NOTHING
            """, ct);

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

    public Task<Dictionary<Guid, int>> CountScheduledRetriesAsync(IReadOnlyList<Guid> landingIds, CancellationToken ct) =>
        db.AgentTaskLandRequests.AsNoTracking()
            .Where(r => r.CleanupOnly && r.Origin == LandRequestOrigin.ScheduledCleanup && r.SweepRunId != null
                && r.RequiredLandingOperationId != null && landingIds.Contains(r.RequiredLandingOperationId.Value))
            .GroupBy(r => r.RequiredLandingOperationId!.Value)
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
