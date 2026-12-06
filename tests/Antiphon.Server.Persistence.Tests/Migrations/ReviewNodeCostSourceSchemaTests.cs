using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

/// <summary>GitHub #152: the node execution's cost source column exists after the migration and round-trips.</summary>
[Category("Integration")]
public sealed class ReviewNodeCostSourceSchemaTests
{
    [Test]
    public async Task Migrated_cost_source_column_round_trips_through_app_db_context()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString));
        (await db.Database.GetAppliedMigrationsAsync()).ShouldContain("20261206140000_AddReviewNodeCostSource");
        var column = await db.Database.SqlQueryRaw<string>("""
            SELECT data_type || ':' || character_maximum_length || ':' || is_nullable AS "Value" FROM information_schema.columns
            WHERE table_schema = current_schema() AND table_name = 'ReviewNodeExecutions' AND column_name = 'CostSource'
            """).SingleAsync();
        column.ShouldBe("character varying:16:YES");

        var now = DateTime.UtcNow;
        var run = new ReviewRun
        {
            Id = Guid.NewGuid(), Subject = new ReviewSubject { Id = Guid.NewGuid(), CreatedAt = now },
            StartedAt = now, UpdatedAt = now,
        };
        var priced = new ReviewNodeExecution
        {
            Id = Guid.NewGuid(), RunId = run.Id, NodeId = "reviewer", Iteration = 1, Kind = ReviewNodeKind.Agent,
            Status = ReviewNodeStatus.Succeeded, ItemKey = "security", Provider = "claude-cli", Model = "gateway-strong",
            InputTokens = 1_200_000, OutputTokens = 40_000, CostUsd = 4.2m, CostBasis = "actual", CostSource = "price-table",
        };
        var older = new ReviewNodeExecution
        {
            Id = Guid.NewGuid(), RunId = run.Id, NodeId = "select", Iteration = 1, Kind = ReviewNodeKind.Agent,
            Status = ReviewNodeStatus.Succeeded,
        };
        db.ReviewRuns.Add(run);
        db.Set<ReviewNodeExecution>().AddRange(priced, older);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var rows = await db.Set<ReviewNodeExecution>().Where(n => n.RunId == run.Id).ToDictionaryAsync(n => n.Id);
        rows[priced.Id].CostSource.ShouldBe("price-table");
        rows[priced.Id].CostUsd.ShouldBe(4.2m);
        rows[older.Id].CostSource.ShouldBeNull("rows written before GitHub #152 keep no cost source");
    }
}
