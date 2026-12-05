using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Tests.TestHelpers.Ports;

/// <summary>
/// CARD-1729 Phase 9, round (d): in-memory <see cref="IWorktreeResidueSweepStore"/>. The run and the cursors stay
/// tracked after a save, as with the database context: <see cref="InMemoryUnitOfWork.SaveAsync"/> writes the run, every
/// tracked cursor (insert or update) and the staged candidate rows. Queries read committed rows only.
/// </summary>
internal sealed class InMemoryWorktreeResidueSweepStore : IWorktreeResidueSweepStore
{
    private readonly List<WorktreeResidueRun> _runs = [];
    private readonly Dictionary<Guid, WorktreeResidueCandidateCursor> _cursors = [];
    private readonly List<WorktreeResidueRunCandidate> _candidates = [];

    public InMemoryWorktreeResidueSweepStore()
    {
        var database = new InMemoryDatabase();
        Tasks = database.Table(new InMemoryRows<AgentTask>(t => t.Id), t => t.Id);
        Events = database.Table(new InMemoryRows<AgentTaskEvent>(e => e.Id), e => e.Id);
        Landings = database.Table(new InMemoryRows<AgentTaskLanding>(o => o.Id), o => o.Id);
        Retirements = database.Table(new InMemoryRows<TaskWorktreeRetirement>(r => r.Id), r => r.Id);
        Runs = database.Table(new InMemoryRows<WorktreeResidueRun>(r => r.Id), r => r.Id);
        Candidates = database.Table(new InMemoryRows<WorktreeResidueRunCandidate>(c => c.Id), c => c.Id);
        Cursors = database.Table(new InMemoryRows<WorktreeResidueCandidateCursor>(c => c.Id), c => c.Id);
        UnitOfWork = database.OpenUnitOfWork();
        UnitOfWork.Participate(Flush, Discard);
    }

    public InMemoryRows<AgentTask> Tasks { get; }
    public InMemoryRows<AgentTaskEvent> Events { get; }
    public InMemoryRows<AgentTaskLanding> Landings { get; }
    public InMemoryRows<TaskWorktreeRetirement> Retirements { get; }
    public InMemoryRows<WorktreeResidueRun> Runs { get; }
    public InMemoryRows<WorktreeResidueRunCandidate> Candidates { get; }
    public InMemoryRows<WorktreeResidueCandidateCursor> Cursors { get; }
    public InMemoryUnitOfWork UnitOfWork { get; }

    public void AddRun(WorktreeResidueRun run) => _runs.Add(run);

    public Task<List<AgentTask>> LoadWorktreeTasksAsync(CancellationToken ct) =>
        Task.FromResult(Tasks.Snapshot().Where(t => t.WorktreePath != null || t.WorktreeBranch != null).ToList());

    public Task<List<WorktreeResidueTaskSnapshot>> LoadTaskSnapshotsAsync(CancellationToken ct)
    {
        var events = Events.Snapshot();
        return Task.FromResult(Tasks.Snapshot()
            .Where(t => t.WorktreePath != null || t.WorktreeBranch != null)
            .Select(t => new WorktreeResidueTaskSnapshot(
                t.Id, t.Status, t.CompletedAt, t.WorktreePath, t.WorktreeBranch, t.MergeTargetRef, t.RepoPath,
                events.Where(e => e.AgentTaskId == t.Id).Select(e => e.Type).ToList())
            { DesktopWorkspaceKind = t.DesktopWorkspaceKind, TaskRefWorkspaceBindingId = t.TaskRefWorkspaceBindingId })
            .ToList());
    }

    public Task<List<AgentTaskLanding>> LoadCleanupLandingsAsync(CancellationToken ct) =>
        Task.FromResult(Landings.Snapshot()
            .Where(o => o.Active && o.Cleanup != LandCleanupStatus.Complete && o.Cleanup != LandCleanupStatus.Abandoned
                && (o.Publication == LandPublicationOutcome.Landed || o.Publication == LandPublicationOutcome.AlreadyPresent))
            .ToList());

    public Task<Dictionary<Guid, int>> CountQueuedRetriesAsync(
        IReadOnlyList<Guid> landingIds, string queuedOutcome, CancellationToken ct) =>
        Task.FromResult(Candidates.Snapshot()
            .Where(c => c.LandingOperationId != null && landingIds.Contains(c.LandingOperationId.Value) && c.Outcome == queuedOutcome)
            .GroupBy(c => c.LandingOperationId!.Value)
            .ToDictionary(g => g.Key, g => g.Count()));

    public Task<List<TaskWorktreeRetirement>> LoadActiveRetirementsAsync(CancellationToken ct) =>
        Task.FromResult(Retirements.Snapshot().Where(r => r.Active).ToList());

    public Task<List<WorktreeResidueCandidateCursor>> LoadCursorsAsync(IReadOnlyList<string> keys, CancellationToken ct) =>
        Task.FromResult(Cursors.Snapshot()
            .Where(c => keys.Contains(c.CandidateKey))
            .Select(c => _cursors.TryGetValue(c.Id, out var tracked) ? tracked : _cursors[c.Id] = c)
            .ToList());

    public void AddCursor(WorktreeResidueCandidateCursor cursor) => _cursors[cursor.Id] = cursor;

    public void AddCandidate(WorktreeResidueRunCandidate candidate) => _candidates.Add(candidate);

    public Task<List<WorktreeResidueRunCandidate>> LoadRunPageAsync(Guid runId, int take, CancellationToken ct) =>
        Task.FromResult(Candidates.Snapshot()
            .Where(c => c.RunId == runId)
            .OrderBy(c => c.EvaluatedAt).ThenBy(c => c.Id)
            .Take(take)
            .ToList());

    private void Flush()
    {
        foreach (var run in _runs)
            Upsert(Runs, run);
        foreach (var cursor in _cursors.Values)
            Upsert(Cursors, cursor);
        foreach (var candidate in _candidates)
            Candidates.Insert(candidate);
        _candidates.Clear();
    }

    private static void Upsert<T>(InMemoryRows<T> rows, T row) where T : class
    {
        if (!rows.Update(row))
            rows.Insert(row);
    }

    private void Discard()
    {
        _runs.Clear();
        _cursors.Clear();
        _candidates.Clear();
    }
}
