using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Tests.TestHelpers.Ports;

/// <summary>
/// CARD-1729 Phase 9: the tables behind <see cref="InMemoryWorkflowEngineStore"/> and
/// <see cref="InMemoryWorkflowAuditStore"/>, registered on one <see cref="InMemoryDatabase"/>. Open one unit of work
/// (and its stores) per scope, as a test opens a context per scope.
/// </summary>
internal sealed class InMemoryWorkflowEngineTables
{
    public InMemoryWorkflowEngineTables()
    {
        Database.Table(Templates, t => t.Id);
        Database.Table(Projects, p => p.Id);
        Database.Table(Routings, r => r.Id);
        Database.Table(Workflows, w => w.Id);
        Database.Table(Stages, s => s.Id);
        Database.Table(Executions, e => e.Id);
        Database.Table(Audits, a => a.Id);
    }

    public InMemoryDatabase Database { get; } = new();
    public InMemoryRows<WorkflowTemplate> Templates { get; } = new(t => t.Id);
    public InMemoryRows<Project> Projects { get; } = new(p => p.Id);
    public InMemoryRows<ModelRouting> Routings { get; } = new(r => r.Id);
    public InMemoryRows<Workflow> Workflows { get; } = new(w => w.Id);
    public InMemoryRows<Stage> Stages { get; } = new(s => s.Id);
    public InMemoryRows<StageExecution> Executions { get; } = new(e => e.Id);
    public InMemoryRows<AuditRecord> Audits { get; } = new(a => a.Id);
}

/// <summary>
/// CARD-1729 Phase 9: in-memory <see cref="IWorkflowEngineStore"/>, one unit of work over
/// <see cref="InMemoryWorkflowEngineTables"/>. Like the EF store's context it resolves identity (a row read twice is
/// the same instance, not refreshed), fixes up the stages (and, for a delete, their executions and the project) onto
/// the loaded workflow, and writes nothing until <see cref="IUnitOfWork.SaveAsync"/>: then it inserts the added rows,
/// writes the changed columns of every tracked row, and deletes the removed ones.
/// </summary>
internal sealed class InMemoryWorkflowEngineStore : IWorkflowEngineStore
{
    private readonly InMemoryWorkflowEngineTables _tables;
    private readonly Tracker<WorkflowTemplate> _templates;
    private readonly Tracker<Project> _projects;
    private readonly Tracker<ModelRouting> _routings;
    private readonly Tracker<Workflow> _workflows;
    private readonly Tracker<Stage> _stages;
    private readonly Tracker<StageExecution> _executions;

    public InMemoryWorkflowEngineStore(InMemoryWorkflowEngineTables tables, InMemoryUnitOfWork unitOfWork)
    {
        _tables = tables;
        _templates = new(tables.Templates, t => t.Id, _ => { });
        _projects = new(tables.Projects, p => p.Id, _ => { });
        _routings = new(tables.Routings, r => r.Id, _ => { });
        _workflows = new(tables.Workflows, w => w.Id, w =>
        {
            w.Template = null!;
            w.Project = null!;
            w.CurrentStage = null;
            w.Stages = new List<Stage>();
            w.GateDecisions = new List<GateDecision>();
            w.StageExecutions = new List<StageExecution>();
        });
        _stages = new(tables.Stages, s => s.Id, s =>
        {
            s.Workflow = null!;
            s.GateDecisions = new List<GateDecision>();
            s.StageExecutions = new List<StageExecution>();
        });
        _executions = new(tables.Executions, e => e.Id, e =>
        {
            e.Stage = null!;
            e.Workflow = null!;
        });
        unitOfWork.Participate(Flush, Discard);
    }

    public Task<WorkflowTemplate?> FindTemplateAsync(Guid templateId, CancellationToken ct) =>
        Task.FromResult(_templates.Find(t => t.Id == templateId));

    public Task<Project?> FindProjectAsync(Guid projectId, CancellationToken ct) =>
        Task.FromResult(_projects.Find(p => p.Id == projectId));

    public Task<List<ModelRouting>> ListTemplateRoutingsAsync(Guid templateId, CancellationToken ct) =>
        Task.FromResult(_routings.Where(r => r.WorkflowTemplateId == templateId));

    public Task<Workflow?> FindWorkflowAsync(Guid workflowId, CancellationToken ct) =>
        Task.FromResult(_workflows.Find(w => w.Id == workflowId));

    public Task<Workflow?> FindWorkflowWithStagesAsync(Guid workflowId, CancellationToken ct)
    {
        var workflow = _workflows.Find(w => w.Id == workflowId);
        if (workflow is not null)
            IncludeStages(workflow);
        return Task.FromResult(workflow);
    }

    public Task<Workflow?> FindWorkflowForDeleteAsync(Guid workflowId, CancellationToken ct)
    {
        var workflow = _workflows.Find(w => w.Id == workflowId);
        if (workflow is null)
            return Task.FromResult<Workflow?>(null);
        foreach (var stage in IncludeStages(workflow))
        {
            foreach (var execution in _executions.Where(e => e.StageId == stage.Id))
            {
                execution.Stage = stage;
                if (!stage.StageExecutions.Contains(execution))
                    stage.StageExecutions.Add(execution);
            }
        }
        workflow.Project = _projects.Find(p => p.Id == workflow.ProjectId)!;
        return Task.FromResult<Workflow?>(workflow);
    }

    public Task<List<string>> ListUpstreamArtifactTagsAsync(Guid workflowId, Guid excludedStageId, CancellationToken ct) =>
        Task.FromResult(_tables.Executions.Snapshot()
            .Where(se => se.WorkflowId == workflowId
                && se.Status == StageStatus.Completed
                && se.StageId != excludedStageId)
            .OrderBy(se => se.StartedAt)
            .Select(se => se.GitTagName ?? string.Empty)
            .Where(tag => !string.IsNullOrEmpty(tag))
            .ToList());

    public void AddWorkflow(Workflow workflow) => _workflows.Add(workflow);

    public void AddStage(Stage stage) => _stages.Add(stage);

    public void AddExecution(StageExecution execution) => _executions.Add(execution);

    public void RemoveWorkflowGraph(Workflow workflow)
    {
        foreach (var stage in workflow.Stages)
            foreach (var execution in stage.StageExecutions)
                _executions.Remove(execution);
        foreach (var stage in workflow.Stages)
            _stages.Remove(stage);
        _workflows.Remove(workflow);
    }

    private List<Stage> IncludeStages(Workflow workflow)
    {
        var stages = _stages.Where(s => s.WorkflowId == workflow.Id).OrderBy(s => s.StageOrder).ToList();
        foreach (var stage in stages)
        {
            stage.Workflow = workflow;
            if (!workflow.Stages.Contains(stage))
                workflow.Stages.Add(stage);
        }
        return stages;
    }

    private void Flush()
    {
        // Parents before children on insert, children before parents on delete, as the context orders its commands.
        _templates.FlushInserts();
        _projects.FlushInserts();
        _routings.FlushInserts();
        _workflows.FlushInserts();
        _stages.FlushInserts();
        _executions.FlushInserts();
        _templates.FlushUpdates();
        _projects.FlushUpdates();
        _routings.FlushUpdates();
        _workflows.FlushUpdates();
        _stages.FlushUpdates();
        _executions.FlushUpdates();
        _executions.FlushDeletes();
        _stages.FlushDeletes();
        _workflows.FlushDeletes();
    }

    private void Discard()
    {
        _templates.Discard();
        _projects.Discard();
        _routings.Discard();
        _workflows.Discard();
        _stages.Discard();
        _executions.Discard();
    }

    /// <summary>One entity type's identity map and staged changes.</summary>
    private sealed class Tracker<T>(InMemoryRows<T> rows, Func<T, Guid> key, Action<T> detach) where T : class
    {
        private readonly Dictionary<Guid, (T Original, T Current)> _tracked = [];
        private readonly List<T> _added = [];
        private readonly List<T> _removed = [];

        /// <summary>The tracked instance of the first stored row matching <paramref name="match"/>, or null.</summary>
        public T? Find(Func<T, bool> match) =>
            rows.FirstOrDefault(match) is { } row ? Track(row) : null;

        /// <summary>The tracked instances of every stored row matching <paramref name="match"/>, in insertion order.</summary>
        public List<T> Where(Func<T, bool> match) =>
            rows.Snapshot().Where(match).Select(Track).ToList();

        public void Add(T entity) => _added.Add(entity);

        public void Remove(T entity)
        {
            if (!_removed.Contains(entity))
                _removed.Add(entity);
        }

        public void FlushInserts()
        {
            foreach (var entity in _added)
            {
                rows.Insert(entity);
                _tracked[key(entity)] = (InMemoryRows<T>.Copy(entity), entity);
            }
            _added.Clear();
        }

        public void FlushUpdates()
        {
            foreach (var id in _tracked.Keys.ToList())
            {
                var (original, current) = _tracked[id];
                if (_removed.Contains(current))
                    continue;
                rows.UpdateChanged(original, current);
                _tracked[id] = (InMemoryRows<T>.Copy(current), current);
            }
        }

        public void FlushDeletes()
        {
            foreach (var entity in _removed)
            {
                rows.Delete(key(entity));
                _tracked.Remove(key(entity));
            }
            _removed.Clear();
        }

        public void Discard()
        {
            _tracked.Clear();
            _added.Clear();
            _removed.Clear();
        }

        private T Track(T row)
        {
            var id = key(row);
            if (_tracked.TryGetValue(id, out var tracked))
                return tracked.Current;
            var current = InMemoryRows<T>.Copy(row);
            detach(current);
            _tracked[id] = (InMemoryRows<T>.Copy(current), current);
            return current;
        }
    }
}

/// <summary>
/// CARD-1729 Phase 9: the audit writes the workflow engine makes through <c>AuditService</c>: rows added to it are
/// inserted into <see cref="InMemoryWorkflowEngineTables.Audits"/> by the unit of work's save. The audit queries are
/// not modelled.
/// </summary>
internal sealed class InMemoryWorkflowAuditStore : IAuditStore
{
    private readonly InMemoryWorkflowEngineTables _tables;
    private readonly List<AuditRecord> _added = [];

    public InMemoryWorkflowAuditStore(InMemoryWorkflowEngineTables tables, InMemoryUnitOfWork unitOfWork)
    {
        _tables = tables;
        unitOfWork.Participate(Flush, () => _added.Clear());
    }

    public void Add(AuditRecord record) => _added.Add(record);

    public Task<List<AuditRecord>> ReadConversationAsync(Guid workflowId, CancellationToken cancellationToken) =>
        throw new NotSupportedException("The workflow engine fake records audits only.");

    public Task<AuditQueryResult> QueryAsync(
        Guid? workflowId, Guid? stageId, DateTime? from, DateTime? to, decimal? minCost, decimal? maxCost,
        int skip, int take, CancellationToken cancellationToken) =>
        throw new NotSupportedException("The workflow engine fake records audits only.");

    public Task<int> ArchiveFullContentBatchAsync(DateTime cutoff, int batchSize, CancellationToken cancellationToken) =>
        throw new NotSupportedException("The workflow engine fake records audits only.");

    private void Flush()
    {
        foreach (var record in _added)
            _tables.Audits.Insert(record);
        _added.Clear();
    }
}
