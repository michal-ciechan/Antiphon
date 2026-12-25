using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9FeatureStatusStoreTests
{
    [Test]
    public async Task Completed_stage_names_are_distinct_and_scoped_to_the_project_and_feature()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var now = DateTime.UtcNow;
        var template = new WorkflowTemplate
        {
            Id = Guid.NewGuid(), Name = "phase9-feature-template", Description = "fixture",
            YamlDefinition = "stages: []\n", CreatedAt = now, UpdatedAt = now,
        };
        Project NewProject(string name) => new()
        {
            Id = Guid.NewGuid(), Name = name, GitRepositoryUrl = "https://example.com/repo.git", CreatedAt = now, UpdatedAt = now,
        };
        var project = NewProject("phase9-feature-project");
        var other = NewProject("phase9-feature-other");
        db.AddRange(template, project, other);
        Workflow Flow(Guid projectId, string? feature, params (string Name, StageStatus Status)[] stages)
        {
            var workflow = new Workflow
            {
                Id = Guid.NewGuid(), Name = "phase9-feature", TemplateId = template.Id, ProjectId = projectId,
                FeatureName = feature, Status = WorkflowStatus.Running, GitBranchName = "antiphon/phase9-feature",
                CreatedAt = now, UpdatedAt = now,
            };
            db.Workflows.Add(workflow);
            var order = 0;
            foreach (var (name, status) in stages)
                db.Stages.Add(new Stage
                {
                    Id = Guid.NewGuid(), WorkflowId = workflow.Id, Name = name, StageOrder = order++, Status = status,
                    ExecutorType = "mock", CreatedAt = now,
                });
            return workflow;
        }
        // Two workflows of the feature repeat "Plan"; a pending stage, another feature, a null feature and another
        // project's same feature do not count.
        Flow(project.Id, "auth", ("Plan", StageStatus.Completed), ("Code", StageStatus.Completed), ("Review", StageStatus.Pending));
        Flow(project.Id, "auth", ("Plan", StageStatus.Completed), ("Test", StageStatus.Completed));
        Flow(project.Id, "billing", ("Deploy", StageStatus.Completed));
        Flow(project.Id, null, ("Orphan", StageStatus.Completed));
        Flow(other.Id, "auth", ("Elsewhere", StageStatus.Completed));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new FeatureStatusStore(db);

        (await store.ListCompletedStageNamesAsync(project.Id, "auth", default)).Order(StringComparer.Ordinal)
            .ShouldBe(["Code", "Plan", "Test"]);
        (await store.ListCompletedStageNamesAsync(project.Id, "missing", default)).ShouldBeEmpty();
        (await store.ListCompletedStageNamesAsync(Guid.NewGuid(), "auth", default)).ShouldBeEmpty();
    }
}
