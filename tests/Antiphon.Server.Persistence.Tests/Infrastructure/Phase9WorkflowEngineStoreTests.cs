using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9WorkflowEngineStoreTests
{
    [Test]
    public async Task Tracked_workflow_stages_save_through_the_unit_of_work_and_upstream_tags_are_completed_others_oldest_first()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var writer = new AppDbContext(options);
        await using var observer = new AppDbContext(options);
        var store = new WorkflowEngineStore(writer);
        var unitOfWork = new EfUnitOfWork(writer);
        var (workflow, stages) = await SeedAsync(writer, store, unitOfWork, stageCount: 3);
        var start = DateTime.UtcNow.AddMinutes(-10);
        // Stage 0: completed (newer) with a tag; stage 1: completed (older) with a tag, plus a completed run with no
        // tag and a running one; stage 2 (the current stage): completed with a tag. Only stage 1 then stage 0 count.
        store.AddExecution(Execution(workflow.Id, stages[0].Id, StageStatus.Completed, start.AddMinutes(2), "tag-newer"));
        store.AddExecution(Execution(workflow.Id, stages[1].Id, StageStatus.Completed, start.AddMinutes(1), "tag-older"));
        store.AddExecution(Execution(workflow.Id, stages[1].Id, StageStatus.Completed, start.AddMinutes(3), null, version: 2));
        store.AddExecution(Execution(workflow.Id, stages[1].Id, StageStatus.Running, start.AddMinutes(4), "tag-running", version: 3));
        store.AddExecution(Execution(workflow.Id, stages[2].Id, StageStatus.Completed, start.AddMinutes(5), "tag-current"));
        await unitOfWork.SaveAsync(default);

        (await store.ListUpstreamArtifactTagsAsync(workflow.Id, stages[2].Id, default))
            .ToArray().ShouldBe(new[] { "tag-older", "tag-newer" });

        writer.ChangeTracker.Clear();
        var loaded = (await store.FindWorkflowWithStagesAsync(workflow.Id, default)).ShouldNotBeNull();
        loaded.Stages.Select(s => s.StageOrder).ToArray().ShouldBe(new[] { 0, 1, 2 });
        (await store.FindWorkflowAsync(workflow.Id, default)).ShouldBeSameAs(loaded);
        loaded.Stages.First().Status = StageStatus.Completed;
        loaded.Status = WorkflowStatus.Running;
        await unitOfWork.SaveAsync(default);

        var stored = await observer.Workflows.AsNoTracking().Include(w => w.Stages).SingleAsync(w => w.Id == workflow.Id);
        stored.Status.ShouldBe(WorkflowStatus.Running);
        stored.Stages.Single(s => s.StageOrder == 0).Status.ShouldBe(StageStatus.Completed);
    }

    [Test]
    public async Task Delete_graph_removes_executions_stages_and_workflow_after_the_current_stage_is_cleared()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var seeder = new AppDbContext(options);
        var seedStore = new WorkflowEngineStore(seeder);
        var seedWork = new EfUnitOfWork(seeder);
        var (workflow, stages) = await SeedAsync(seeder, seedStore, seedWork, stageCount: 2);
        seedStore.AddExecution(Execution(workflow.Id, stages[0].Id, StageStatus.Completed, DateTime.UtcNow, "t0"));
        seedStore.AddExecution(Execution(workflow.Id, stages[1].Id, StageStatus.Completed, DateTime.UtcNow, "t1"));
        workflow.CurrentStageId = stages[1].Id;
        await seedWork.SaveAsync(default);

        await using var writer = new AppDbContext(options);
        var store = new WorkflowEngineStore(writer);
        var unitOfWork = new EfUnitOfWork(writer);
        var loaded = (await store.FindWorkflowForDeleteAsync(workflow.Id, default)).ShouldNotBeNull();
        loaded.Project.ShouldNotBeNull().Id.ShouldBe(workflow.ProjectId);
        loaded.Stages.Count.ShouldBe(2);
        loaded.Stages.SelectMany(s => s.StageExecutions).Count().ShouldBe(2);

        loaded.CurrentStageId = null;
        await unitOfWork.SaveAsync(default);
        store.RemoveWorkflowGraph(loaded);
        await unitOfWork.SaveAsync(default);

        await using var observer = new AppDbContext(options);
        (await observer.Workflows.AnyAsync(w => w.Id == workflow.Id)).ShouldBeFalse();
        (await observer.Stages.AnyAsync(s => s.WorkflowId == workflow.Id)).ShouldBeFalse();
        (await observer.StageExecutions.AnyAsync(e => e.WorkflowId == workflow.Id)).ShouldBeFalse();
    }

    // Template, project and workflow first (CurrentStageId null), then the stages: the two-save order the engine uses
    // to break the Workflow.CurrentStageId / Stage.WorkflowId cycle.
    private static async Task<(Workflow Workflow, List<Stage> Stages)> SeedAsync(
        AppDbContext db, WorkflowEngineStore store, EfUnitOfWork unitOfWork, int stageCount)
    {
        var now = DateTime.UtcNow;
        var template = new WorkflowTemplate
        {
            Id = Guid.NewGuid(), Name = "phase9-engine-template", Description = "fixture",
            YamlDefinition = "stages: []\n", CreatedAt = now, UpdatedAt = now,
        };
        var project = new Project
        {
            Id = Guid.NewGuid(), Name = "phase9-engine-project", GitRepositoryUrl = "https://example.com/repo.git",
            CreatedAt = now, UpdatedAt = now,
        };
        db.WorkflowTemplates.Add(template);
        db.Projects.Add(project);
        var workflow = new Workflow
        {
            Id = Guid.NewGuid(), Name = "phase9-engine", TemplateId = template.Id, ProjectId = project.Id,
            Status = WorkflowStatus.Created, GitBranchName = "antiphon/phase9-engine", CreatedAt = now, UpdatedAt = now,
        };
        store.AddWorkflow(workflow);
        await unitOfWork.SaveAsync(default);

        // Inserted in reverse order, so the include's stage ordering is what puts them back in order.
        var stages = new List<Stage>();
        for (var i = stageCount - 1; i >= 0; i--)
        {
            var stage = new Stage
            {
                Id = Guid.NewGuid(), WorkflowId = workflow.Id, Name = $"Stage {i}", StageOrder = i,
                Status = StageStatus.Pending, ExecutorType = "mock", CreatedAt = now,
            };
            store.AddStage(stage);
            stages.Insert(0, stage);
        }
        await unitOfWork.SaveAsync(default);
        return (workflow, stages);
    }

    private static StageExecution Execution(Guid workflowId, Guid stageId, StageStatus status, DateTime startedAt, string? tag, int version = 1) => new()
    {
        Id = Guid.NewGuid(),
        WorkflowId = workflowId,
        StageId = stageId,
        Version = version,
        Status = status,
        StartedAt = startedAt,
        CompletedAt = status == StageStatus.Completed ? startedAt : null,
        GitTagName = tag,
    };
}
