using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

/// <summary>GitHub #162: the node execution's prompt-cache token columns exist after the migration and round-trip.</summary>
[Category("Integration")]
public sealed class ReviewNodePromptCacheSchemaTests
{
    [Test]
    public async Task Migrated_prompt_cache_columns_round_trip_through_app_db_context()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString));
        (await db.Database.GetAppliedMigrationsAsync()).ShouldContain("20261206230000_AddReviewNodePromptCacheTokens");
        var columns = await db.Database.SqlQueryRaw<string>("""
            SELECT column_name || ':' || data_type || ':' || is_nullable AS "Value" FROM information_schema.columns
            WHERE table_schema = current_schema() AND table_name = 'ReviewNodeExecutions'
              AND column_name IN ('PromptCacheReadTokens', 'PromptCacheWriteTokens', 'UncachedInputTokens')
            ORDER BY column_name
            """).ToListAsync();
        columns.ShouldBe(["PromptCacheReadTokens:bigint:YES", "PromptCacheWriteTokens:bigint:YES", "UncachedInputTokens:bigint:YES"]);

        var now = DateTime.UtcNow;
        var run = new ReviewRun
        {
            Id = Guid.NewGuid(), Subject = new ReviewSubject { Id = Guid.NewGuid(), CreatedAt = now },
            StartedAt = now, UpdatedAt = now,
        };
        var cached = new ReviewNodeExecution
        {
            Id = Guid.NewGuid(), RunId = run.Id, NodeId = "reviewer", Iteration = 1, Kind = ReviewNodeKind.Agent,
            Status = ReviewNodeStatus.Succeeded, ItemKey = "security", Provider = "claude-cli", Model = "claude-opus-5-5",
            InputTokens = 90_000, OutputTokens = 2_000, PromptCacheReadTokens = 84_000, PromptCacheWriteTokens = 5_000,
            UncachedInputTokens = 1_000, CostUsd = 0.3m, CostBasis = "actual",
        };
        var older = new ReviewNodeExecution
        {
            Id = Guid.NewGuid(), RunId = run.Id, NodeId = "select", Iteration = 1, Kind = ReviewNodeKind.Agent,
            Status = ReviewNodeStatus.Succeeded,
        };
        db.ReviewRuns.Add(run);
        db.Set<ReviewNodeExecution>().AddRange(cached, older);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var rows = await db.Set<ReviewNodeExecution>().Where(n => n.RunId == run.Id).ToDictionaryAsync(n => n.Id);
        rows[cached.Id].PromptCacheReadTokens.ShouldBe(84_000);
        rows[cached.Id].PromptCacheWriteTokens.ShouldBe(5_000);
        rows[cached.Id].UncachedInputTokens.ShouldBe(1_000);
        rows[older.Id].PromptCacheReadTokens.ShouldBeNull("rows written before GitHub #162 record no prompt cache use");
        rows[older.Id].PromptCacheWriteTokens.ShouldBeNull();
        rows[older.Id].UncachedInputTokens.ShouldBeNull();
    }
}
