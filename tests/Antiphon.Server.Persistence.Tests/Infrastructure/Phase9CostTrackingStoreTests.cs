using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9CostTrackingStoreTests
{
    private static readonly DateTime At = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Summaries_and_the_filtered_page_read_the_ledger_as_the_service_did()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var template = new WorkflowTemplate
        {
            Id = Guid.NewGuid(), Name = "phase9-cost-template", Description = "fixture", YamlDefinition = "stages: []\n",
            CreatedAt = At, UpdatedAt = At,
        };
        var project = new Project
        {
            Id = Guid.NewGuid(), Name = "phase9-cost", GitRepositoryUrl = "https://example.com/repo.git", CreatedAt = At, UpdatedAt = At,
        };
        db.AddRange(template, project);
        Workflow Flow() => new()
        {
            Id = Guid.NewGuid(), Name = "phase9-cost", TemplateId = template.Id, ProjectId = project.Id,
            Status = WorkflowStatus.Running, GitBranchName = "antiphon/phase9-cost", CreatedAt = At, UpdatedAt = At,
        };
        var flow = Flow();
        var other = Flow();
        db.Workflows.AddRange(flow, other);
        Stage StageOf(Workflow workflow, int order) => new()
        {
            Id = Guid.NewGuid(), WorkflowId = workflow.Id, Name = "s" + order, StageOrder = order, Status = StageStatus.Completed,
            ExecutorType = "mock", CreatedAt = At,
        };
        var plan = StageOf(flow, 0);
        var code = StageOf(flow, 1);
        var elsewhere = StageOf(other, 0);
        db.Stages.AddRange(plan, code, elsewhere);
        await db.SaveChangesAsync();
        var store = new CostTrackingStore(db);
        CostLedgerEntry Entry(Stage stage, string model, decimal cost, long tokensIn, long tokensOut, int minutes) => new()
        {
            Id = Guid.NewGuid(), WorkflowId = stage.WorkflowId, StageId = stage.Id, ModelName = model, TokensIn = tokensIn,
            TokensOut = tokensOut, CostUsd = cost, DurationMs = 10, CreatedAt = At.AddMinutes(minutes),
        };
        var first = Entry(plan, "m1", 1.5m, 100, 10, 0);
        var second = Entry(plan, "m2", 0.25m, 50, 5, 1);
        var third = Entry(code, "m1", 2m, 10, 1, 2);
        var foreign = Entry(elsewhere, "m1", 9m, 9, 9, 3);
        foreach (var entry in new[] { first, second, third, foreign })
            store.AddEntry(entry);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var workflow = await store.GetWorkflowSummaryAsync(flow.Id, default);
        (workflow.TotalCostUsd, workflow.TotalTokensIn, workflow.TotalTokensOut, workflow.TotalLlmCalls)
            .ShouldBe((3.75m, 160L, 16L, 3));
        workflow.ByModel.OrderBy(m => m.ModelName).ShouldBe(
            [new CostByModelDto("m1", 3.5m, 110, 11, 2), new CostByModelDto("m2", 0.25m, 50, 5, 1)]);
        var stage = await store.GetStageSummaryAsync(plan.Id, default);
        (stage.TotalCostUsd, stage.TotalLlmCalls).ShouldBe((1.75m, 2));
        var empty = await store.GetWorkflowSummaryAsync(Guid.NewGuid(), default);
        (empty.TotalCostUsd, empty.TotalLlmCalls, empty.ByModel.Count).ShouldBe((0m, 0, 0));

        (await store.QueryAsync(null, null, null, null, 0, 10, default)).Select(e => e.Id)
            .ShouldBe([foreign.Id, third.Id, second.Id, first.Id]);
        (await store.QueryAsync(flow.Id, null, At.AddMinutes(1), At.AddMinutes(2), 0, 10, default)).Select(e => e.Id)
            .ShouldBe([third.Id, second.Id]);
        (await store.QueryAsync(null, plan.Id, null, null, 1, 1, default)).ShouldHaveSingleItem().Id.ShouldBe(first.Id);
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }
}
