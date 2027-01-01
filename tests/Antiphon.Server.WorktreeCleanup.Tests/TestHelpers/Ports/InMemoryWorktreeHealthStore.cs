using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Tests.TestHelpers.Ports;

/// <summary>
/// CARD-1729 Phase 9, round (d): in-memory <see cref="IWorktreeHealthStore"/>. Findings it returns as tracked keep
/// one instance per row (as the database context's identity map does); <see cref="InMemoryUnitOfWork.SaveAsync"/>
/// writes their edits and inserts the staged additions. Queries read committed rows only.
/// </summary>
internal sealed class InMemoryWorktreeHealthStore : IWorktreeHealthStore
{
    private readonly Dictionary<Guid, WorktreeHealthFinding> _tracked = [];
    private readonly List<WorktreeHealthFinding> _added = [];

    public InMemoryWorktreeHealthStore()
    {
        var database = new InMemoryDatabase();
        Tasks = database.Table(new InMemoryRows<AgentTask>(t => t.Id), t => t.Id);
        Findings = database.Table(new InMemoryRows<WorktreeHealthFinding>(f => f.Id), f => f.Id);
        UnitOfWork = database.OpenUnitOfWork();
        UnitOfWork.Participate(Flush, Discard);
    }

    public InMemoryRows<AgentTask> Tasks { get; }
    public InMemoryRows<WorktreeHealthFinding> Findings { get; }
    public InMemoryUnitOfWork UnitOfWork { get; }

    public Task<List<WorktreeHealthSource>> LoadSourcesAsync(CancellationToken ct) =>
        Task.FromResult(Tasks.Snapshot()
            .Where(t => t.RepoPath != null && (!string.IsNullOrWhiteSpace(t.WorktreePath)
                || !string.IsNullOrWhiteSpace(t.WorktreeBranch)))
            .GroupBy(t => t.RepoPath!)
            .Select(g => new WorktreeHealthSource(g.Key,
                g.Where(t => t.DesktopWorkspaceKind == DesktopWorkspaceKind.RefOnly).Select(t => t.Id).ToArray()))
            .ToList());

    public Task<List<WorktreeHealthTaskFacts>> LoadTasksAsync(IReadOnlySet<string> shortIds, CancellationToken ct) =>
        Task.FromResult(Tasks.Snapshot()
            .Where(t => shortIds.Contains(DelegationReportFormatter.Short(t.Id)))
            .Select(t => new WorktreeHealthTaskFacts(
                t.Id, t.Status, t.RepoPath, t.WorktreePath, t.WorktreeBranch,
                t.DesktopWorkspaceKind, t.TaskRefWorkspaceBindingId))
            .ToList());

    public Task<WorktreeHealthFinding?> FindOpenAsync(
        string repoPath, string branch, WorktreeHealthShape shape, CancellationToken ct)
    {
        var row = Findings.FirstOrDefault(f => f.RepoPath == repoPath && f.Branch == branch
            && f.Shape == shape && f.ClearedAt == null);
        return Task.FromResult(row is null ? null : Track(row));
    }

    public void Add(WorktreeHealthFinding finding) => _added.Add(finding);

    public Task<List<WorktreeHealthFinding>> LoadUnclearedAsync(CancellationToken ct) =>
        Task.FromResult(Findings.Snapshot().Where(f => f.ClearedAt == null).Select(Track).ToList());

    public Task<List<WorktreeHealthFinding>> LoadLiveAsync(CancellationToken ct) =>
        Task.FromResult(Findings.Snapshot().Where(f => f.ClearedAt == null).OrderBy(f => f.FirstSeenAt).ToList());

    private WorktreeHealthFinding Track(WorktreeHealthFinding row)
    {
        if (_tracked.TryGetValue(row.Id, out var tracked))
            return tracked;
        _tracked[row.Id] = row;
        return row;
    }

    private void Flush()
    {
        foreach (var finding in _added)
        {
            Findings.Insert(finding);
            _tracked[finding.Id] = finding;
        }
        _added.Clear();
        foreach (var finding in _tracked.Values)
            Findings.Update(finding);
    }

    private void Discard()
    {
        _tracked.Clear();
        _added.Clear();
    }
}
