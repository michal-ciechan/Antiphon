using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

/// <summary>
/// GitHub #152 follow-up: the node execution's cost table column exists after the migration, round-trips, and the eval store
/// groups a run's priced executions by source and table (cache hits left out).
/// </summary>
[Category("Integration")]
public sealed class ReviewNodeCostTableSchemaTests
{
    [Test]
    public async Task Migrated_cost_table_column_round_trips_and_the_eval_store_groups_by_it()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString));
        (await db.Database.GetAppliedMigrationsAsync()).ShouldContain("20261207193147_AddReviewNodeCostTable");
        var column = await db.Database.SqlQueryRaw<string>("""
            SELECT data_type || ':' || character_maximum_length || ':' || is_nullable AS "Value" FROM information_schema.columns
            WHERE table_schema = current_schema() AND table_name = 'ReviewNodeExecutions' AND column_name = 'CostTable'
            """).SingleAsync();
        column.ShouldBe("character varying:64:YES");

        var now = DateTime.UtcNow;
        var run = new ReviewRun
        {
            Id = Guid.NewGuid(), Subject = new ReviewSubject { Id = Guid.NewGuid(), CreatedAt = now },
            StartedAt = now, UpdatedAt = now,
        };
        ReviewNodeExecution Node(string item, int sequence, string? source, string? table, decimal cost, string? cache = null) => new()
        {
            Id = Guid.NewGuid(), RunId = run.Id, NodeId = "reviewer", Iteration = 1, Sequence = sequence, Kind = ReviewNodeKind.Agent,
            Status = ReviewNodeStatus.Succeeded, ItemKey = item, Provider = "claude-cli", Model = "claude-opus-4-6",
            InputTokens = 1000, OutputTokens = 100, CostUsd = cost, CostBasis = "actual", CostSource = source, CostTable = table,
            CacheStatus = cache,
        };
        var gateway = Node("security", 1, "price-table", "gateway 2026-12", 3.4m);
        var second = Node("style", 2, "price-table", "gateway 2026-12", 0.6m);
        var cli = Node("docs", 3, "cli", "claude-code 2.1.261", 5.1m);
        var hit = Node("tests", 4, "cli", "claude-code 2.1.261", 0m, cache: "hit");
        var older = Node("select", 5, null, null, 0m);
        db.ReviewRuns.Add(run);
        db.Set<ReviewNodeExecution>().AddRange(gateway, second, cli, hit, older);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var rows = await db.Set<ReviewNodeExecution>().Where(n => n.RunId == run.Id).ToDictionaryAsync(n => n.Id);
        rows[gateway.Id].CostTable.ShouldBe("gateway 2026-12");
        rows[cli.Id].CostTable.ShouldBe("claude-code 2.1.261");
        rows[older.Id].CostTable.ShouldBeNull("rows written before the follow-up keep no cost table");

        var pricing = await new ReviewEvalScoreStore(db).PricingAsync([run.Id], default);
        pricing.OrderBy(r => r.Source).Select(r => (r.Source, r.Table, r.Calls, r.CostUsd)).ShouldBe(
        [
            ("cli", "claude-code 2.1.261", 1, 5.1m),
            ("price-table", "gateway 2026-12", 2, 4.0m),
        ]);
        pricing.ShouldAllBe(r => r.RunId == run.Id);
    }
}
