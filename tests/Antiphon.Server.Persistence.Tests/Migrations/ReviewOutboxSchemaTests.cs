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
    public async Task Bulk_node_transitions_capture_only_selected_rows_and_share_the_callers_transaction()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString));
        var run = new ReviewRun { Id = Guid.NewGuid(), Subject = new ReviewSubject { Id = Guid.NewGuid(), Repo = "test/bulk" } };
        var running = new ReviewNodeExecution
        {
            Id = Guid.NewGuid(), RunId = run.Id, NodeId = "running", Status = ReviewNodeStatus.Running, Sequence = 1,
        };
        var completed = new ReviewNodeExecution
        {
            Id = Guid.NewGuid(), RunId = run.Id, NodeId = "complete", Status = ReviewNodeStatus.Succeeded, Sequence = 2,
        };
        db.ReviewRuns.Add(run);
        db.ReviewNodeExecutions.AddRange(running, completed);
        await db.SaveChangesAsync();

        async Task FailNodesAsync(bool commit)
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM \"ReviewRuns\" WHERE \"Id\" = {run.Id} FOR NO KEY UPDATE");
            var candidates = db.ReviewNodeExecutions.Where(node => node.RunId == run.Id && node.Status == ReviewNodeStatus.Running);
            var count = await ReviewOutboxCapture.UpdateNodesAsync(db, candidates, true,
                nodes => nodes.ExecuteUpdateAsync(update => update.SetProperty(node => node.Status, ReviewNodeStatus.Failed)), default);
            count.ShouldBe(1);
            await db.SaveChangesAsync();
            if (commit)
                await transaction.CommitAsync();
            else
                await transaction.RollbackAsync();
            db.ChangeTracker.Clear();
        }

        await FailNodesAsync(commit: false);
        (await db.ReviewNodeExecutions.FindAsync(running.Id))!.Status.ShouldBe(ReviewNodeStatus.Running);
        (await db.ReviewOutboxEvents.AnyAsync()).ShouldBeFalse();
        await FailNodesAsync(commit: true);
        (await db.ReviewNodeExecutions.FindAsync(running.Id))!.Status.ShouldBe(ReviewNodeStatus.Failed);
        (await db.ReviewNodeExecutions.FindAsync(completed.Id))!.Status.ShouldBe(ReviewNodeStatus.Succeeded);
        var row = await db.ReviewOutboxEvents.SingleAsync();
        row.Type.ShouldBe("review.node.failed");
        row.Data.ShouldContain(running.Id.ToString());
    }

    [Test]
    public async Task Replay_requeues_only_acknowledged_events_for_the_selected_run_with_original_ids()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString))
            .AddInterceptors(new ReviewOutboxCapture(includeBodies: true)).Options;
        var run = new ReviewRun { Id = Guid.NewGuid(), Subject = new ReviewSubject { Id = Guid.NewGuid(), Repo = "test/replay" } };
        var other = new ReviewRun { Id = Guid.NewGuid(), Subject = new ReviewSubject { Id = Guid.NewGuid(), Repo = "test/other" } };
        var prefix = new string('a', 4095);
        var dispatcherIds = new List<Guid>();
        await using (var seed = new AppDbContext(options))
        {
            seed.ReviewRuns.AddRange(run, other);
            var finding = new ReviewFinding { Id = Guid.NewGuid(), RunId = run.Id, Key = "F1", Body = prefix + "😀 trailing" };
            seed.ReviewFindings.Add(finding);
            await seed.SaveChangesAsync();
        }

        async Task<bool> DispatchAsync()
        {
            await using var db = new AppDbContext(options);
            return await new ReviewOutboxDispatcher(db).DispatchNextAsync((row, _) =>
            {
                dispatcherIds.Add(row.Id);
                if (row.Type == "review.finding.raised")
                {
                    using var data = System.Text.Json.JsonDocument.Parse(row.Data);
                    data.RootElement.GetProperty("body").GetString().ShouldBe(prefix);
                }
                return Task.CompletedTask;
            }, default);
        }

        (await DispatchAsync()).ShouldBeTrue();
        (await DispatchAsync()).ShouldBeTrue();
        await using (var replay = new AppDbContext(options))
        {
            var dispatcher = new ReviewOutboxDispatcher(replay);
            (await dispatcher.ReplayAsync(Guid.NewGuid(), default)).ShouldBeNull();
            (await dispatcher.ReplayAsync(run.Id, default)).ShouldBe(1);
            (await dispatcher.ReplayAsync(run.Id, default)).ShouldBe(0);
        }

        (await DispatchAsync()).ShouldBeTrue();
        (await DispatchAsync()).ShouldBeTrue();
        (await DispatchAsync()).ShouldBeFalse();
        dispatcherIds[2].ShouldBe(dispatcherIds[0]);
        dispatcherIds.Distinct().Count().ShouldBe(3);
    }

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
