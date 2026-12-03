using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

[Category("Integration")]
public sealed class ReviewOutboxSchemaTests
{
    [Test]
    public async Task Migrated_outbox_round_trips_committed_changes_and_rolls_back_with_the_run()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString))
            .AddInterceptors(new ReviewOutboxCapture()).Options;
        var runId = Guid.NewGuid();
        await using (var db = new AppDbContext(options))
        {
            var indexes = await db.Database.SqlQuery<string>($"""
                SELECT indexname AS "Value" FROM pg_indexes
                WHERE schemaname = current_schema() AND tablename = 'ReviewOutboxEvents'
                """).ToListAsync();
            indexes.ShouldContain("IX_ReviewOutboxEvents_Id");
            indexes.ShouldContain("IX_ReviewOutboxEvents_Pending");

            var run = new ReviewRun
            {
                Id = runId, Subject = new ReviewSubject { Id = Guid.NewGuid(), Repo = "test/review" },
                StartedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            };
            db.ReviewRuns.Add(run);
            await db.SaveChangesAsync();
            run.Status = ReviewRunStatus.Running;
            db.ReviewNodeExecutions.Add(new ReviewNodeExecution
            {
                Id = Guid.NewGuid(), RunId = runId, NodeId = "inspect", Status = ReviewNodeStatus.Running,
            });
            await db.SaveChangesAsync();

            await using var transaction = await db.Database.BeginTransactionAsync();
            run.Status = ReviewRunStatus.Failed;
            await db.SaveChangesAsync();
            await transaction.RollbackAsync();
        }

        await using var reader = new AppDbContext(options);
        (await reader.ReviewRuns.FindAsync(runId))!.Status.ShouldBe(ReviewRunStatus.Running);
        var events = await reader.ReviewOutboxEvents.Where(row => row.RunId == runId)
            .OrderBy(row => row.Sequence).ToListAsync();
        events.Select(row => row.Type).ShouldBe(["review.run.created", "review.run.status_changed", "review.node.started"]);
        events[1].Data.ShouldContain("Running");
        events[2].Data.ShouldContain("inspect");
        events.Select(row => row.Id).Distinct().Count().ShouldBe(3);
        events.ShouldAllBe(row => row.PublishedAt == null);
    }
}
