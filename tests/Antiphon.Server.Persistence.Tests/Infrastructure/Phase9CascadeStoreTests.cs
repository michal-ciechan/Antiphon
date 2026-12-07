using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9CascadeStoreTests
{
    [Test]
    public async Task Tracked_workflow_and_project_upstream_tags_and_adds_read_and_save_as_the_cascade_did()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var now = DateTime.UtcNow;
        var template = new WorkflowTemplate
        {
            Id = Guid.NewGuid(), Name = "phase9-cascade-template", Description = "fixture",
            YamlDefinition = "stages: []\n", CreatedAt = now, UpdatedAt = now,
        };
        var project = new Project
        {
            Id = Guid.NewGuid(), Name = "phase9-cascade-project", GitRepositoryUrl = "https://example.com/repo.git",
            CreatedAt = now, UpdatedAt = now,
        };
        var workflow = new Workflow
        {
            Id = Guid.NewGuid(), Name = "phase9-cascade", TemplateId = template.Id, ProjectId = project.Id,
            Status = WorkflowStatus.Created, GitBranchName = "antiphon/phase9-cascade", CreatedAt = now, UpdatedAt = now,
        };
        db.AddRange(template, project, workflow);
        await db.SaveChangesAsync();
        // Inserted in reverse order, so the include's stage ordering is what puts them back in order.
        var stages = Enumerable.Range(0, 3).Reverse().Select(i => new Stage
        {
            Id = Guid.NewGuid(), WorkflowId = workflow.Id, Name = $"Stage {i}", StageOrder = i,
            Status = StageStatus.Completed, ExecutorType = "mock", CreatedAt = now,
        }).ToList();
        db.Stages.AddRange(stages);
        await db.SaveChangesAsync();
        var byOrder = stages.OrderBy(s => s.StageOrder).ToList();
        StageExecution Execution(Stage stage, StageStatus status, int minutes, string? tag, int version = 1) => new()
        {
            Id = Guid.NewGuid(), WorkflowId = workflow.Id, StageId = stage.Id, Version = version, Status = status,
            StartedAt = now.AddMinutes(minutes), GitTagName = tag,
        };
        var store = new CascadeStore(db);
        var work = new EfUnitOfWork(db);
        store.AddStageExecution(Execution(byOrder[0], StageStatus.Completed, 2, "tag-newer"));
        store.AddStageExecution(Execution(byOrder[1], StageStatus.Completed, 1, "tag-older"));
        store.AddStageExecution(Execution(byOrder[1], StageStatus.Completed, 3, null, version: 2));
        store.AddStageExecution(Execution(byOrder[1], StageStatus.Running, 4, "tag-running", version: 3));
        store.AddStageExecution(Execution(byOrder[2], StageStatus.Completed, 5, "tag-current"));
        store.AddGateDecision(new GateDecision
        {
            Id = Guid.NewGuid(), StageId = byOrder[2].Id, WorkflowId = workflow.Id, Action = GateAction.GoBack,
            Feedback = "Cascade action: KeepAsIs", DecidedBy = new Guid("a0000000-0000-0000-0000-000000000001"), CreatedAt = now,
        });
        await work.SaveAsync(default);
        db.ChangeTracker.Clear();

        (await store.ListUpstreamArtifactTagsAsync(workflow.Id, byOrder[2].Id, default)).ShouldBe(["tag-older", "tag-newer"]);
        var loaded = (await store.FindWorkflowWithStagesAsync(workflow.Id, default)).ShouldNotBeNull();
        loaded.Stages.Select(s => s.StageOrder).ShouldBe([0, 1, 2]);
        db.Entry(loaded).State.ShouldBe(EntityState.Unchanged);
        (await store.FindWorkflowWithStagesAsync(Guid.NewGuid(), default)).ShouldBeNull();
        var trackedProject = (await store.FindProjectAsync(project.Id, default)).ShouldNotBeNull();
        db.Entry(trackedProject).State.ShouldBe(EntityState.Unchanged);
        (await store.FindProjectAsync(Guid.NewGuid(), default)).ShouldBeNull();
        (await db.GateDecisions.CountAsync(g => g.WorkflowId == workflow.Id)).ShouldBe(1);
    }
}
