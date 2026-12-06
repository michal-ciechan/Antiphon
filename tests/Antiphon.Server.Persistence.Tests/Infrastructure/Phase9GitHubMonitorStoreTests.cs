using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9GitHubMonitorStoreTests
{
    [Test]
    public async Task Active_github_workflows_and_the_five_newest_completed_executions_are_read_tracked()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var now = DateTime.UtcNow;
        var template = new WorkflowTemplate
        {
            Id = Guid.NewGuid(), Name = "phase9-github-template", Description = "fixture",
            YamlDefinition = "stages: []\n", CreatedAt = now, UpdatedAt = now,
        };
        Project NewProject(string name, bool github) => new()
        {
            Id = Guid.NewGuid(), Name = name, GitRepositoryUrl = "https://github.com/acme/" + name + ".git",
            GitHubIntegrationEnabled = github, CreatedAt = now, UpdatedAt = now,
        };
        var enabled = NewProject("phase9-github-on", github: true);
        var disabled = NewProject("phase9-github-off", github: false);
        db.AddRange(template, enabled, disabled);
        Workflow Flow(Project project, WorkflowStatus status)
        {
            var workflow = new Workflow
            {
                Id = Guid.NewGuid(), Name = "phase9-github", TemplateId = template.Id, ProjectId = project.Id,
                Status = status, GitBranchName = "antiphon/phase9-github", CreatedAt = now, UpdatedAt = now,
            };
            db.Workflows.Add(workflow);
            return workflow;
        }
        var running = Flow(enabled, WorkflowStatus.Running);
        var gated = Flow(enabled, WorkflowStatus.GateWaiting);
        Flow(enabled, WorkflowStatus.Completed);
        Flow(disabled, WorkflowStatus.Running);
        var stage = new Stage
        {
            Id = Guid.NewGuid(), WorkflowId = running.Id, Name = "Code", StageOrder = 0, Status = StageStatus.Completed,
            ExecutorType = "mock", CreatedAt = now,
        };
        db.Stages.Add(stage);
        StageExecution Execution(Guid workflowId, int version, StageStatus status, DateTime? completed) => new()
        {
            Id = Guid.NewGuid(), WorkflowId = workflowId, StageId = stage.Id, Version = version, Status = status,
            StartedAt = now.AddHours(-2), CompletedAt = completed, GitTagName = "tag-" + version,
        };
        // Seven completed (inserted oldest last), a newer running one and another workflow's newest completed one.
        var completed = Enumerable.Range(1, 7).Select(i => Execution(running.Id, i, StageStatus.Completed, now.AddMinutes(-i))).ToList();
        db.StageExecutions.AddRange(completed);
        db.StageExecutions.Add(Execution(running.Id, 8, StageStatus.Running, now));
        db.StageExecutions.Add(Execution(gated.Id, 9, StageStatus.Completed, now.AddMinutes(1)));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new GitHubMonitorStore(db);

        var active = await store.ListActiveWorkflowsAsync(default);
        active.Select(w => w.Id).Order().ShouldBe(new[] { running.Id, gated.Id }.Order());
        active.ShouldAllBe(w => w.Project != null && w.Project.Id == enabled.Id);
        active.ShouldAllBe(w => db.Entry(w).State == EntityState.Unchanged);

        var recent = await store.ListRecentCompletedExecutionsAsync(running.Id, default);
        recent.Select(e => e.Id).ShouldBe(completed.Take(5).Select(e => e.Id));
        recent.ShouldAllBe(e => db.Entry(e).State == EntityState.Unchanged);
        (await store.ListRecentCompletedExecutionsAsync(Guid.NewGuid(), default)).ShouldBeEmpty();
    }
}
