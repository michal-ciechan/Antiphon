using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

[Category("Integration")]
public sealed class ReviewOutboxSchemaTests
{
    [Test]
    public async Task Pending_host_intents_survive_pruning_and_outcome_is_idempotent()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString));
        var outbox = new ReviewOutboxDispatcher(db);
        var runId = Guid.NewGuid();
        var intent = new CodeHostWriteIntent(Guid.NewGuid(), Guid.NewGuid(), "comment_posted", "sha", "github",
            ReviewHost.GitHub, "test/repo", 11, null, null, null);
        await outbox.RecordHostIntentAsync(runId, intent, default);
        await db.ReviewOutboxEvents.ExecuteUpdateAsync(update => update.SetProperty(row => row.PublishedAt, DateTime.UtcNow.AddDays(-40)));

        var cutoff = DateTime.UtcNow.AddDays(-30);
        (await outbox.PruneAsync(cutoff, default)).ShouldBe(0);
        (await outbox.ListPendingHostWritesAsync(DateTime.UtcNow, default)).ShouldHaveSingleItem().ShouldBe(new(runId, intent));
        await outbox.RecordHostOutcomeAsync(runId, intent, new { result = "ok" }, default);
        await outbox.RecordHostOutcomeAsync(runId, intent, new { result = "unknown" }, default);
        (await outbox.ListPendingHostWritesAsync(DateTime.UtcNow, default)).ShouldBeEmpty();
        var receipt = await db.ReviewOutboxEvents.AsNoTracking().SingleAsync(row => row.Id == intent.OutcomeId);
        receipt.RunId.ShouldBe(runId);
        receipt.Type.ShouldBe("review.codehost.comment_posted");
        receipt.Data.ShouldContain(intent.IdempotencyKey.ToString());
        receipt.Data.ShouldNotContain("unknown");
        (await outbox.PruneAsync(cutoff, default)).ShouldBe(1);
    }

    [Test]
    public async Task Persisted_host_thread_state_reopens_and_resolves_again_without_changing_finding_status()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString))
            .AddInterceptors(new ReviewOutboxCapture()).Options.ShareMigrationModels();
        await using var db = new AppDbContext(options);
        var run = new ReviewRun { Id = Guid.NewGuid(), Subject = new ReviewSubject { Id = Guid.NewGuid(), Repo = "test/threads" } };
        (await db.Database.GetAppliedMigrationsAsync()).ShouldContain("20261203214057_TrackReviewHostThreadResolution");
        var finding = new ReviewFinding
        {
            Id = Guid.NewGuid(), RunId = run.Id, Key = "F1", Status = ReviewFindingStatus.Accepted,
            ExternalCommentId = "comment", ExternalThreadId = "thread", ObservedResolvedThreadId = "thread",
        };
        db.ReviewRuns.Add(run);
        db.ReviewFindings.Add(finding);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        // Replay the backfill against a pre-existing accepted finding, then restore the schema for the current EF model.
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261203211612_AddReviewRunTemplateSnapshot");
        await migrator.MigrateAsync();

        var loaded = await db.ReviewFindings.SingleAsync(f => f.Id == finding.Id);
        loaded.ObservedResolvedThreadId.ShouldBe("thread");
        loaded.ObservedResolvedThreadId = null;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        loaded = await db.ReviewFindings.SingleAsync(f => f.Id == finding.Id);
        loaded.ObservedResolvedThreadId.ShouldBeNull();
        loaded.Status.ShouldBe(ReviewFindingStatus.Accepted);
        loaded.ObservedResolvedThreadId = "thread";
        await db.SaveChangesAsync();

        var types = await db.ReviewOutboxEvents.Where(row => row.RunId == run.Id && row.Type.StartsWith("review.finding.thread_"))
            .OrderBy(row => row.Sequence).Select(row => row.Type).ToListAsync();
        types.ShouldBe(["review.finding.thread_resolved", "review.finding.thread_reopened", "review.finding.thread_resolved"]);
    }

    /// <summary>
    /// GitHub #269: through the interceptor on Postgres, a status change saved from a context that loaded the finding alone still names
    /// the head of the run's latest round: the rounds are read from the store before the save.
    /// </summary>
    [Test]
    public async Task C269_a_status_change_saved_without_the_runs_rounds_names_the_latest_head()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString))
            .AddInterceptors(new ReviewOutboxCapture()).Options;
        var run = new ReviewRun { Id = Guid.NewGuid(), Round = 2, Subject = new ReviewSubject { Id = Guid.NewGuid(), Repo = "test/heads" } };
        var finding = new ReviewFinding
        {
            Id = Guid.NewGuid(), RunId = run.Id, Key = "F5", Severity = ReviewSeverity.Major, RoundRaised = 1, Title = "Lost update",
            FilePath = "src/Foo.cs", LineStart = 42, LineEnd = 44,
        };
        await using (var db = new AppDbContext(options))
        {
            db.ReviewRuns.Add(run);
            db.ReviewIterations.Add(new ReviewIteration { Id = Guid.NewGuid(), RunId = run.Id, Iteration = 1, Round = 1, HeadSha = "head-one" });
            db.ReviewIterations.Add(new ReviewIteration { Id = Guid.NewGuid(), RunId = run.Id, Iteration = 2, Round = 2, HeadSha = "head-two" });
            db.ReviewFindings.Add(finding);
            await db.SaveChangesAsync();
        }

        await using (var db = new AppDbContext(options))
        {
            var loaded = await db.ReviewFindings.SingleAsync(f => f.Id == finding.Id);
            loaded.Status = ReviewFindingStatus.Fixed;
            await db.SaveChangesAsync();
        }

        await using var read = new AppDbContext(options);
        var rows = await read.ReviewOutboxEvents.Where(row => row.RunId == run.Id && row.Type.StartsWith("review.finding."))
            .OrderBy(row => row.Sequence).Select(row => new { row.Type, row.Data }).ToListAsync();
        rows.Select(r => r.Type).ShouldBe(["review.finding.raised", "review.finding.status_changed"]);
        using var raised = System.Text.Json.JsonDocument.Parse(rows[0].Data);
        (raised.RootElement.GetProperty("headSha").GetString(), raised.RootElement.GetProperty("title").GetString(),
            raised.RootElement.GetProperty("filePath").GetString(), raised.RootElement.GetProperty("lineStart").GetInt32())
            .ShouldBe(("head-one", "Lost update", "src/Foo.cs", 42));
        using var changed = System.Text.Json.JsonDocument.Parse(rows[1].Data);
        changed.RootElement.GetProperty("headSha").GetString().ShouldBe("head-two");
    }

    [Test]
    public async Task Maintenance_round_trips_config_and_dead_letters_and_prunes_only_acknowledged_events()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString))
            .AddInterceptors(new ReviewOutboxCapture()).Options;
        var now = DateTime.UtcNow;
        var published = new ReviewOutboxEvent { OccurredAt = now.AddDays(-45), PublishedAt = now.AddDays(-40) };
        var pending = new ReviewOutboxEvent { OccurredAt = now.AddDays(-45), Type = "test.pending" };
        var revision = new ReviewWorkflowRevision
        {
            Id = Guid.NewGuid(), Name = "Template", Scope = ReviewWorkflowScope.Repository,
            RepositoryKey = "issuer|1", CreatedAt = now,
        };

        await using var db = new AppDbContext(options);
        db.ReviewOutboxEvents.AddRange(published, pending);
        db.ReviewWorkflowRevisions.Add(revision);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var dispatcher = new ReviewOutboxDispatcher(db);
        (await dispatcher.PruneAsync(now.AddDays(-30), default)).ShouldBe(1);
        var failures = 0;
        (await dispatcher.DispatchNextAsync((row, _) =>
        {
            row.Id.ShouldBe(pending.Id);
            throw new InvalidOperationException("private provider detail");
        }, 2, () => failures++, default)).ShouldBeTrue();
        var failed = await db.ReviewOutboxEvents.AsNoTracking().SingleAsync(row => row.Id == pending.Id);
        failed.Attempts.ShouldBe(1);
        (failed.NextAttemptAt > now).ShouldBeTrue();
        await db.ReviewOutboxEvents.Where(row => row.Id == pending.Id)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.NextAttemptAt, now.AddDays(1)));
        db.ChangeTracker.Clear();
        (await dispatcher.DispatchNextAsync((_, _) => throw new Exception("backoff bypassed"),
            2, () => failures++, default)).ShouldBeFalse();

        await db.ReviewOutboxEvents.Where(row => row.Id == pending.Id)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.NextAttemptAt, now.AddSeconds(-1)));
        db.ChangeTracker.Clear();
        (await dispatcher.DispatchNextAsync((_, _) => throw new InvalidOperationException(),
            2, () => failures++, default)).ShouldBeTrue();
        failures.ShouldBe(2);
        var dead = (await dispatcher.ListDeadLettersAsync(0, 10, default)).ShouldHaveSingleItem();
        dead.Id.ShouldBe(pending.Id);
        dead.Attempts.ShouldBe(2);
        dead.LastError.ShouldBe(nameof(InvalidOperationException));
        var stats = await dispatcher.GetStatsAsync(default);
        stats.Pending.ShouldBe(1);
        stats.DeadLetters.ShouldBe(1);
        stats.OldestUnpublished.ShouldNotBeNull();
        (await dispatcher.PruneAsync(now, default)).ShouldBe(0);

        (await dispatcher.RetryDeadLetterAsync(dead.Id, default)).ShouldBeTrue();
        (await dispatcher.RetryDeadLetterAsync(dead.Id, default)).ShouldBeFalse();
        db.ChangeTracker.Clear();
        var delivered = new List<Guid>();
        await dispatcher.DispatchNextAsync((row, _) => { delivered.Add(row.Id); return Task.CompletedTask; }, default);
        await dispatcher.DispatchNextAsync((row, _) =>
        {
            row.PartitionKey.ShouldBe("repo:issuer|1");
            row.Type.ShouldBe("review.workflow.revision_activated");
            row.Data.ShouldContain(revision.Id.ToString());
            delivered.Add(row.Id);
            return Task.CompletedTask;
        }, default);
        delivered.Count.ShouldBe(2);
        delivered[0].ShouldBe(pending.Id);
        const string catalogueEvent = "review.checks.catalogue_changed";
        const string repoKey = "repo:issuer|1";
        await dispatcher.ObserveConfigAsync(repoKey, catalogueEvent, "test/repo", "ABC", new { count = 1 }, default);
        await dispatcher.ObserveConfigAsync(repoKey, catalogueEvent, "test/repo", "ABC", new { count = 1 }, default);
        await dispatcher.ObserveConfigAsync(repoKey, catalogueEvent, "test/repo", "DEF", new { count = 2 }, default);
        var observations = await db.ReviewOutboxEvents.Where(row => row.Type == catalogueEvent)
            .OrderBy(row => row.Sequence).ToListAsync();
        observations.Count.ShouldBe(2);
        observations.ShouldAllBe(row => row.PartitionKey == repoKey && row.Repo == "test/repo");
        (await db.ReviewConfigObservations.SingleAsync()).Fingerprint.ShouldBe("DEF");
    }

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
            indexes.ShouldContain("IX_ReviewOutboxEvents_DeadLetters");
            indexes.ShouldContain("IX_ReviewOutboxEvents_PublishedAt");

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
