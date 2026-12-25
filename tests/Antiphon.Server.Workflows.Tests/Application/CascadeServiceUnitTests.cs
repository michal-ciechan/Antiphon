using System.Data;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="CascadeService"/> over an in-memory <see cref="ICascadeStore"/> (CARD-1729 Phase 9; no test covered it
/// before): the affected stages are the Completed stages after the target, in order; a missing workflow is NotFound;
/// KeepAsIs records one audit decision with one save; Regenerate bumps the version, runs the stage with the upstream tags
/// read for that stage, and saves the reset, the run, the execution, the completion and the audit.
/// Phase9CascadeStoreTests covers the queries on PostgreSQL.
/// </summary>
[Category("Unit")]
public sealed class CascadeServiceUnitTests
{
    [Test]
    public async Task Affected_stages_are_the_completed_stages_after_the_target()
    {
        var (store, workflow) = Store();
        var service = new CascadeService(store, new CountingWork(), new MockEventBus(), new MockGitService(), new Executor());

        var affected = await service.DetectAffectedStagesAsync(workflow.Id, workflow.Stages.ElementAt(0).Id, default);

        affected.Select(a => a.StageName).ShouldBe(["plan", "build"]);
        affected.ShouldAllBe(a => a.DefaultAction == CascadeAction.UpdateFromDiff);
        await Should.ThrowAsync<NotFoundException>(() => service.DetectAffectedStagesAsync(Guid.NewGuid(), Guid.NewGuid(), default));
    }

    [Test]
    public async Task Keep_records_one_audit_and_regenerate_reruns_the_stage()
    {
        var (store, workflow) = Store();
        var work = new CountingWork();
        var executor = new Executor();
        var service = new CascadeService(store, work, new MockEventBus(), new MockGitService(), executor);
        var plan = workflow.Stages.Single(s => s.Name == "plan");
        var build = workflow.Stages.Single(s => s.Name == "build");

        await service.ExecuteCascadeAsync(workflow.Id, [new(build.Id, CascadeAction.Regenerate), new(plan.Id, CascadeAction.KeepAsIs)], default);

        store.Decisions.Select(d => d.StageId).ShouldBe([plan.Id, build.Id]);
        plan.CurrentVersion.ShouldBe(1);
        build.CurrentVersion.ShouldBe(2);
        build.Status.ShouldBe(StageStatus.Completed);
        var execution = store.Executions.ShouldHaveSingleItem();
        execution.Version.ShouldBe(2);
        execution.OutputContent.ShouldBe("out");
        executor.Contexts.Single().UpstreamArtifacts.ShouldBe(["tag-1"]);
        store.UpstreamReads.ShouldBe([(workflow.Id, build.Id)]);
        work.Saves.ShouldBe(6);
    }

    private static (FakeStore Store, Workflow Workflow) Store()
    {
        var workflow = new Workflow { Id = Guid.NewGuid(), ProjectId = Guid.NewGuid() };
        Stage Stage(string name, int order, StageStatus status) => new()
        {
            Id = Guid.NewGuid(), WorkflowId = workflow.Id, Name = name, StageOrder = order, Status = status,
        };
        workflow.Stages = [Stage("spec", 0, StageStatus.Pending), Stage("plan", 1, StageStatus.Completed),
            Stage("review", 2, StageStatus.Pending), Stage("build", 3, StageStatus.Completed)];
        var store = new FakeStore { Workflow = workflow, Project = new Project { Id = workflow.ProjectId } };
        return (store, workflow);
    }

    private sealed class FakeStore : ICascadeStore
    {
        public Workflow? Workflow { get; init; }
        public Project? Project { get; init; }
        public List<StageExecution> Executions { get; } = [];
        public List<GateDecision> Decisions { get; } = [];
        public List<(Guid WorkflowId, Guid StageId)> UpstreamReads { get; } = [];

        public Task<Workflow?> FindWorkflowWithStagesAsync(Guid workflowId, CancellationToken ct) =>
            Task.FromResult(Workflow?.Id == workflowId ? Workflow : null);

        public Task<Project?> FindProjectAsync(Guid projectId, CancellationToken ct) =>
            Task.FromResult(Project?.Id == projectId ? Project : null);

        public Task<List<string>> ListUpstreamArtifactTagsAsync(Guid workflowId, Guid stageId, CancellationToken ct)
        {
            UpstreamReads.Add((workflowId, stageId));
            return Task.FromResult(new List<string> { "tag-1" });
        }

        public void AddStageExecution(StageExecution execution) => Executions.Add(execution);

        public void AddGateDecision(GateDecision decision) => Decisions.Add(decision);
    }

    private sealed class Executor : IStageExecutor
    {
        public List<StageExecutionContext> Contexts { get; } = [];

        public Task<StageExecutionResult> ExecuteAsync(StageExecutionContext context, CancellationToken ct)
        {
            Contexts.Add(context);
            return Task.FromResult(new StageExecutionResult("out", []));
        }
    }

    private sealed class CountingWork : IUnitOfWork
    {
        public int Saves { get; private set; }
        public bool InTransaction => false;
        public Task<ITransactionScope> BeginAsync(CancellationToken ct, IsolationLevel? isolation = null, bool joinExisting = true) =>
            throw new InvalidOperationException("no transaction expected");
        public Task SaveAsync(CancellationToken ct) { Saves++; return Task.CompletedTask; }
        public Task<SaveOutcome> TrySaveAsync(CancellationToken ct, bool captureConcurrencyConflict = true) =>
            throw new InvalidOperationException("no TrySave expected");
        public void Discard() { }
    }
}
