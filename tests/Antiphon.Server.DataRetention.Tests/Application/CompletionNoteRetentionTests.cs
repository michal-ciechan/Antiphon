using System.Data.Common;
using System.Diagnostics;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
public sealed class CompletionNoteRetentionTests
{
    private static readonly DateTime Now = new(2026, 12, 30, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    [Arguments("review")]
    [Arguments("chain")]
    [Arguments("circle")]
    [Arguments("reopened")]
    public async Task Only_trees_reachable_from_retained_tasks_survive(string shape)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);

        var subject = TaskRow(db, 181);
        var owner = TaskRow(db, shape == "review" ? 0 : 181);
        owner.Role = AgentTaskRole.Review;
        owner.ReviewSubjectTaskId = subject.Id;
        var kept = new List<Guid> { subject.Id, owner.Id };
        var removable = new List<Guid>();
        if (shape is "chain" or "circle")
        {
            var recent = TaskRow(db, 0);
            recent.WorktreeBaseTaskId = owner.Id;
            kept.Add(recent.Id);
            var oldOwner = TaskRow(db, 181);
            var oldSubject = TaskRow(db, 181);
            oldOwner.RepairSourceTaskId = oldSubject.Id;
            removable.AddRange([oldOwner.Id, oldSubject.Id]);
            if (shape == "circle")
            {
                subject.FollowUpOfTaskId = owner.Id;
                oldSubject.FollowUpOfTaskId = oldOwner.Id;
            }
        }
        await db.SaveChangesAsync();

        var reopen = new BeforeDeletes(async () =>
        {
            await using var other = new AppDbContext(options);
            (await other.AgentTasks.Where(t => t.Id == owner.Id)
                .ExecuteUpdateAsync(t => t.SetProperty(x => x.Status, AgentTaskStatus.Queued))).ShouldBe(1);
        });
        await using var prune = new AppDbContext(shape == "reopened"
            ? new DbContextOptionsBuilder<AppDbContext>(options).AddInterceptors(reopen).Options
            : options);
        var service = Service(prune, shape is "chain" or "circle"
            ? new RetentionSettings { TaskPruneBatchSize = 1 }
            : null);
        (await service.PreviewTasksAsync(default)).Rows.ShouldBe(shape == "reopened" ? 2 : removable.Count);
        var removed = await service.PruneTasksAsync(default);

        (await db.AgentTasks.AsNoTracking().Select(t => t.Id).ToArrayAsync()).ShouldBe(kept, ignoreOrder: true);
        removed.ShouldBe(removable.Count);
        if (shape == "reopened")
        {
            reopen.Ran.ShouldBeTrue();
            (await db.AgentTasks.AsNoTracking().Where(t => t.Id == owner.Id).Select(t => t.Status)
                .SingleAsync()).ShouldBe(AgentTaskStatus.Queued);
        }

    }

    [Test]
    public async Task A_retained_legacy_review_keeps_its_persisted_landing_subject()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var supersededSubject = TaskRow(db, 181);
        var subject = TaskRow(db, 181);
        var review = TaskRow(db, 0);
        review.Role = AgentTaskRole.Review;
        var previous = new StageOutcome
        {
            Id = Guid.NewGuid(), Stage = OrchestrationStage.Review, Outcome = StageOutcomeKind.Clean,
            Source = StageOutcomeSource.Delegate, StageTaskId = review.Id, SubjectTaskId = supersededSubject.Id,
            RecordedAt = Now.AddHours(-1),
        };
        db.StageOutcomes.AddRange(previous, new StageOutcome
        {
            Id = Guid.NewGuid(), Stage = previous.Stage, Outcome = previous.Outcome, Source = previous.Source,
            StageTaskId = review.Id, SubjectTaskId = subject.Id, RecordedAt = Now, SupersedesId = previous.Id,
        });
        await db.SaveChangesAsync();

        var service = Service(db);
        (await service.PreviewTasksAsync(default)).Rows.ShouldBe(1);
        (await service.PruneTasksAsync(default)).ShouldBe(1);
        (await db.AgentTasks.Select(t => t.Id).ToArrayAsync()).ShouldBe([subject.Id, review.Id], ignoreOrder: true);
        (await db.StageOutcomes.CountAsync()).ShouldBe(2);
    }

    [Test]
    public async Task A_recoverable_stored_review_report_keeps_only_its_authorized_subject()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));

        var project = new Project { Id = Guid.NewGuid(), Name = "retention", CreatedAt = Now, UpdatedAt = Now };
        var board = new Board { Id = Guid.NewGuid(), ProjectId = project.Id, Name = "retention",
            CreatedAt = Now, UpdatedAt = Now };
        var column = new BoardColumn { Id = Guid.NewGuid(), BoardId = board.Id, StateKey = "backlog",
            Name = "Backlog", CardStatus = CardStatus.Backlog, CreatedAt = Now, UpdatedAt = Now };
        var card = new Card { Id = Guid.NewGuid(), BoardId = board.Id, BoardColumnId = column.Id,
            Identifier = "CARD-2896", Title = "retention", CreatedAt = Now, UpdatedAt = Now };
        db.AddRange(project, board, column, card);
        var subject = TaskRow(db, 181);
        subject.CardId = card.Id;
        subject.Workspace = WorkspaceMode.Worktree;
        var unrelated = TaskRow(db, 181);
        unrelated.Workspace = WorkspaceMode.Worktree;
        var review = ReviewOf(subject);
        var otherReview = ReviewOf(unrelated);
        await db.SaveChangesAsync();

        var service = Service(db);
        (await service.PreviewTasksAsync(default)).Rows.ShouldBe(1);
        (await service.PruneTasksAsync(default)).ShouldBe(1);
        (await db.AgentTasks.Select(t => t.Id).ToArrayAsync())
            .ShouldBe([subject.Id, review.Id, otherReview.Id], ignoreOrder: true);

        AgentTask ReviewOf(AgentTask candidate)
        {
            var row = TaskRow(db, 0);
            row.CardId = card.Id;
            row.Role = AgentTaskRole.Review;
            row.Stage = OrchestrationStage.Review;
            row.Workspace = WorkspaceMode.Worktree;
            row.VerificationProfileVersion = 1;
            row.VerificationRound = VerificationRound.Final;
            row.Result = $"""
                --- review evidence ---
                subjectTaskId: {candidate.Id}
                reviewedSourceSha: {new string('a', 40)}
                reviewedSourceClean: true
                ordinaryScopeCompleted: Full
                [antiphon-finding:{DelegationReportFormatter.Short(row.Id)} clean]
                """;
            db.StageOutcomes.Add(new StageOutcome
            {
                Id = Guid.NewGuid(), Stage = OrchestrationStage.Review, Outcome = StageOutcomeKind.Clean,
                Source = StageOutcomeSource.Delegate, StageTaskId = row.Id, RecordedAt = Now,
            });
            return row;
        }
    }

    private static AgentTask TaskRow(AppDbContext db, int days)
    {
        var id = Guid.NewGuid();
        var at = Now.AddDays(-days);
        var task = new AgentTask
        {
            Id = id, RootTaskId = id, Title = "retention", Goal = "report", WorkingDirectory = ".",
            Status = AgentTaskStatus.Succeeded, CreatedAt = at, CompletedAt = at,
        };
        db.AgentTasks.Add(task);
        return task;
    }

    [Test]
    public async Task Only_finished_caller_notes_go_with_old_trees_and_their_events_and_queue_rows()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var session = Caller(db);
        var confirmed = Add(db, session, LandNotificationState.Confirmed);
        Add(db, session, LandNotificationState.LegacyUnverified, parent: confirmed);
        var retired = Add(db, session, LandNotificationState.NotRequired);
        db.SessionQueuedMessages.Local.Single(m => m.Id == retired.QueueMessageId).SourceLandNotificationId = null;
        Add(db, session, LandNotificationState.Canceled).QueueMessageId = null;
        Add(db, session, LandNotificationState.Confirmed, kind: LandNotificationKind.DeliveryFailure);

        var parent = Add(db, session, LandNotificationState.Confirmed);
        var receipt = Add(db, session, LandNotificationState.Confirmed);
        db.PipelineHandoffActions.Add(new PipelineHandoffAction
        {
            Id = Guid.NewGuid(), PredecessorTaskId = receipt.TaskId, SettlementEventId = receipt.SourceEventId,
            NotificationId = receipt.Id, QueueId = receipt.QueueMessageId, CreatedAt = Now, Actor = "caller",
        });
        // The queue gave this one up itself. Attention still shows it, because its caller never got the report.
        var lost = Add(db, session, LandNotificationState.Canceled);
        db.SessionQueuedMessages.Local.Single(m => m.Id == lost.QueueMessageId).DeliveryVerdict = DeliveryVerdict.SpillBodyMissing;
        var kept = new[]
        {
            parent, receipt, lost,
            Add(db, session, LandNotificationState.AwaitingReceipt, parent: parent),
            Add(db, session, LandNotificationState.Queued),
            Add(db, session, LandNotificationState.RetryPending),
            Add(db, session, LandNotificationState.DestinationUnavailable),
            Add(db, session, LandNotificationState.Confirmed, days: 179),
            Add(db, session, LandNotificationState.Confirmed, days: 180),
        };
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var service = Service(db);
        var preview = await service.PreviewTasksAsync(default);
        preview.Trees.ShouldBe(4);
        preview.Rows.ShouldBe(5);
        (await db.AgentTaskLandNotifications.CountAsync()).ShouldBe(14);
        (await service.PruneTasksAsync(default)).ShouldBe(5);
        (await service.PreviewTasksAsync(default)).Rows.ShouldBe(0);
        (await service.PruneTasksAsync(default)).ShouldBe(0);
        var ids = kept.Select(n => n.TaskId).ToArray();
        (await db.AgentTasks.Select(t => t.Id).ToArrayAsync()).ShouldBe(ids, ignoreOrder: true);
        (await db.AgentTaskEvents.Select(e => e.Id).ToArrayAsync()).ShouldBe(kept.Select(n => n.SourceEventId), ignoreOrder: true);
        (await db.AgentTaskLandNotifications.Select(n => n.Id).ToArrayAsync()).ShouldBe(kept.Select(n => n.Id), ignoreOrder: true);
        var rows = await db.SessionQueuedMessages.ToListAsync();
        rows.Select(m => m.Id).ShouldBe(kept.Select(n => n.QueueMessageId!.Value), ignoreOrder: true);
        rows.ShouldAllBe(m => m.RemoteSpillBody == "keep these bytes");
    }

    [Test]
    public async Task A_confirmation_between_discovery_and_execution_releases_the_tree()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var note = Add(db, Caller(db), LandNotificationState.AwaitingReceipt);
        await db.SaveChangesAsync();
        var service = Service(db);
        (await service.PreviewTasksAsync(default)).Rows.ShouldBe(0);

        await using (var other = new AppDbContext(options))
        {
            var waiting = await other.AgentTaskLandNotifications.SingleAsync();
            waiting.State = LandNotificationState.Confirmed;
            waiting.ConfirmedAt = Now;
            waiting.ConfirmingPromptSequence = 22;
            await other.SaveChangesAsync();
        }

        (await service.PruneTasksAsync(default)).ShouldBe(1);
        (await db.AgentTaskLandNotifications.AnyAsync(n => n.Id == note.Id)).ShouldBeFalse();
        (await db.SessionQueuedMessages.AnyAsync()).ShouldBeFalse();
    }

    [Test]
    [Arguments("note")]
    [Arguments("task")]
    public async Task A_tree_that_reopens_between_choice_and_deletion_stays_whole(string reopened)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var caller = Caller(db);
        var root = Add(db, caller, LandNotificationState.LegacyUnverified);
        Add(db, caller, LandNotificationState.Confirmed, parent: root);
        await db.SaveChangesAsync();

        var reopen = new BeforeDeletes(async () =>
        {
            await using var other = new AppDbContext(options);
            var changed = reopened == "note"
                ? await other.AgentTaskLandNotifications.Where(n => n.Id == root.Id)
                    .ExecuteUpdateAsync(n => n.SetProperty(x => x.State, LandNotificationState.AwaitingReceipt))
                : await other.AgentTasks.Where(t => t.Id == root.TaskId)
                    .ExecuteUpdateAsync(t => t.SetProperty(x => x.Status, AgentTaskStatus.Queued));
            changed.ShouldBe(1);
        });
        await using var prune = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>(options).AddInterceptors(reopen).Options);
        (await Service(prune).PruneTasksAsync(default)).ShouldBe(0);

        reopen.Ran.ShouldBeTrue();
        (await db.AgentTasks.CountAsync()).ShouldBe(2);
        (await db.AgentTaskEvents.CountAsync()).ShouldBe(2);
        (await db.AgentTaskLandNotifications.CountAsync()).ShouldBe(2);
        (await db.SessionQueuedMessages.CountAsync()).ShouldBe(2);
    }

    private sealed class BeforeDeletes(Func<Task> change) : DbTransactionInterceptor
    {
        public bool Ran { get; private set; }

        public override async ValueTask<DbTransaction> TransactionStartedAsync(DbConnection connection,
            TransactionEndEventData eventData, DbTransaction result, CancellationToken cancellationToken = default)
        {
            if (!Ran)
            {
                Ran = true;
                await change();
            }
            return result;
        }
    }

    [Test]
    public async Task A_shared_spill_stays_readable_for_a_surviving_note()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var caller = Caller(db);
        var old = Add(db, caller, LandNotificationState.Confirmed);
        var waiting = Add(db, caller, LandNotificationState.AwaitingReceipt);
        var file = Path.GetTempFileName();
        try
        {
            const string body = "two reports";
            await File.WriteAllTextAsync(file, body);
            var digest = TaskCompletionNotification.Sha256(body);
            foreach (var note in new[] { old, waiting })
                note.CompletionDeliveryJson = TaskCompletionNotification.SerializeDelivery(
                    new(TaskCompletionNotification.SnapshotVersion, "spill", body, file, TaskCompletionNotification.Sha256(file),
                        [note.QueueMessageId!.Value], file, digest, Now.AddDays(-181)));
            await db.SaveChangesAsync();
            (await Service(db).PruneTasksAsync(default)).ShouldBe(1);
            (await db.AgentTaskLandNotifications.AsNoTracking().SingleAsync()).Id.ShouldBe(waiting.Id);
            (await File.ReadAllTextAsync(file)).ShouldBe(body);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Test]
    public async Task Failed_commit_rolls_back_message_note_event_and_task_together()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var note = Add(db, Caller(db), LandNotificationState.Canceled);
        await db.SaveChangesAsync();
        await using var prune = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString, new FailCommit()));
        var store = new DataRetentionStore(prune, new EfUnitOfWork(prune));
        var failure = await Should.ThrowAsync<InvalidOperationException>(() =>
            store.DeleteTaskTreesAsync([note.TaskId], Now.AddDays(-180), [], default));
        failure.Message.ShouldBe("planned rollback");
        (await db.AgentTasks.CountAsync()).ShouldBe(1);
        (await db.AgentTaskEvents.CountAsync()).ShouldBe(1);
        (await db.AgentTaskLandNotifications.CountAsync()).ShouldBe(1);
        (await db.SessionQueuedMessages.CountAsync()).ShouldBe(1);
    }

    private sealed class FailCommit : DbTransactionInterceptor
    {
        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("planned rollback");
    }

    [Test]
    public async Task The_delete_limit_counts_tree_members_and_incoming_owners()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var seed = new AppDbContext(options);
        var roots = Enumerable.Range(0, 51).Select(_ => TaskRow(seed, 181)).OrderBy(t => t.Id).ToArray();
        // A full page of 50 roots needs one child and an owner beyond the cursor.
        var child = TaskRow(seed, 181);
        child.RootTaskId = roots[0].Id;
        child.ParentTaskId = roots[0].Id;
        child.Depth = 1;
        roots[^1].ReviewSubjectTaskId = child.Id;
        await seed.SaveChangesAsync();

        var watch = new BatchWatch();
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>(options)
            .AddInterceptors(watch).Options);
        var service = Service(db, new RetentionSettings { TaskPruneBatchSize = 50, TaskPruneMaxBatchesPerSweep = 1 });
        (await service.PreviewTasksAsync(default)).Rows.ShouldBe(52);
        (await service.PruneTasksAsync(default)).ShouldBe(52);
        (await db.AgentTasks.AnyAsync()).ShouldBeFalse();
        watch.Rows.Sum().ShouldBe(52);
        watch.Rows.Max().ShouldBeLessThanOrEqualTo(50);
    }

    [Test]
    public async Task An_indivisible_tree_over_the_limit_stays_whole_without_blocking_its_neighbor()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var parent = TaskRow(db, 181);
        for (var i = 0; i < 50; i++)
        {
            var child = TaskRow(db, 181);
            child.RootTaskId = parent.Id;
            child.ParentTaskId = parent.Id;
            child.Depth = 1;
        }
        TaskRow(db, 181);
        await db.SaveChangesAsync();

        var service = Service(db);
        (await service.PreviewTasksAsync(default)).Rows.ShouldBe(1);
        (await service.PruneTasksAsync(default)).ShouldBe(1);
        (await db.AgentTasks.CountAsync(t => t.RootTaskId == parent.Id)).ShouldBe(51);
    }

    [Test]
    public Task Twenty_thousand_finished_notes_are_pruned_in_bounded_transactions() => MeasureAsync(withNotes: true);

    [Test]
    public Task Compare_the_same_backlog_without_notes() => MeasureAsync(withNotes: false);

    private static async Task MeasureAsync(bool withNotes)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using (var seed = new AppDbContext(options))
        {
            var note = Add(seed, Caller(seed), LandNotificationState.Confirmed);
            await seed.SaveChangesAsync();
            // Ordinary queue retention has already removed these 181-day-old messages.
            await seed.SessionQueuedMessages.ExecuteDeleteAsync();
            // Clone one real row per table without tracking the backlog or copying a list of model columns.
            await seed.Database.ExecuteSqlInterpolatedAsync($"""
                CREATE TEMP TABLE copies ON COMMIT DROP AS
                    SELECT gen_random_uuid() task, gen_random_uuid() event FROM generate_series(1, 19999);
                INSERT INTO "AgentTasks"
                    SELECT r.* FROM "AgentTasks" t CROSS JOIN copies c
                    CROSS JOIN LATERAL jsonb_populate_record(t, jsonb_build_object('Id',c.task,'RootTaskId',c.task)) r
                    WHERE t."Id" = {note.TaskId};
                INSERT INTO "AgentTaskEvents"
                    SELECT r.* FROM "AgentTaskEvents" e CROSS JOIN copies c
                    CROSS JOIN LATERAL jsonb_populate_record(e, jsonb_build_object('Id',c.event,'AgentTaskId',c.task)) r
                    WHERE e."Id" = {note.SourceEventId};
                INSERT INTO "AgentTaskLandNotifications"
                    SELECT r.* FROM "AgentTaskLandNotifications" n CROSS JOIN copies c
                    CROSS JOIN LATERAL jsonb_populate_record(n, jsonb_build_object('Id',gen_random_uuid(),'TaskId',c.task,
                        'SourceEventId',c.event,'QueueMessageId',gen_random_uuid())) r
                    WHERE n."Id" = {note.Id};
                """);
            (await seed.AgentTaskLandNotifications.CountAsync()).ShouldBe(20_000);
            // A 181-day backlog has planner statistics. Collect them after the bulk
            // insert without waiting for auto-analyze on a brand-new database.
            await seed.Database.ExecuteSqlRawAsync("""
                ANALYZE "AgentTasks", "AgentTaskEvents", "AgentTaskLandNotifications";
                """);
            if (withNotes)
            {
                // Each scan page contains five source/owner pairs with distinct roots.
                (await seed.Database.ExecuteSqlRawAsync("""
                    WITH ordered AS (
                        SELECT "Id", lag("Id") OVER (ORDER BY "Id") AS previous,
                            row_number() OVER (ORDER BY "Id") AS position
                        FROM "AgentTasks"
                    )
                    UPDATE "AgentTasks" task SET "RepairSourceTaskId" = ordered.previous
                    FROM ordered WHERE task."Id" = ordered."Id" AND ordered.position % 20 = 0
                    """)).ShouldBe(1_000);
            }
            else
            {
                (await seed.AgentTaskLandNotifications.ExecuteDeleteAsync()).ShouldBe(20_000);
            }
        }

        await using var writer = new NpgsqlConnection(schema.ConnectionString);
        await writer.OpenAsync();
        var watch = new BatchWatch(writer);
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>(options)
            .AddInterceptors(watch)
            .LogTo((id, _) => id == RelationalEventId.CommandExecuted, data => watch.Record((CommandExecutedEventData)data))
            .Options);
        var service = Service(db);
        if (withNotes)
        {
            var preview = await service.PreviewTasksAsync(default);
            preview.Rows.ShouldBe(5_000);
            preview.Batches.ShouldBe(50);
            preview.ScanComplete.ShouldBeFalse();
            watch.Milliseconds.ShouldBeEmpty();
        }

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = deadline.Token;
        watch.Measuring = true;
        var elapsed = Stopwatch.StartNew();
        for (var sweep = 1; sweep <= 4; sweep++)
        {
            (await service.PruneTasksAsync(ct)).ShouldBe(5_000);
            (await db.AgentTaskLandNotifications.CountAsync(ct)).ShouldBe(withNotes ? 20_000 - sweep * 5_000 : 0);
            Console.WriteLine($"CARD-2896 notes={withNotes} sweep={sweep} elapsed={elapsed.ElapsedMilliseconds} ms, " +
                $"transactions={watch.Rows.Count}, max tasks={watch.Rows.Max()}, SQL={watch.Statements.Max()}, " +
                $"FK={watch.Checks.Max()}, plans={watch.Plans}, scans={string.Join(", ", watch.Scans)}");
            watch.Rows.Max().ShouldBeLessThanOrEqualTo(50);
            watch.Statements.Max().ShouldBeLessThanOrEqualTo(10);
            watch.Checks.Max().ShouldBeLessThanOrEqualTo(1_000);
            watch.Milliseconds.Count.ShouldBe(sweep * 100);
        }
        Console.WriteLine($"CARD-2896 withNotesAndReferences={withNotes}, 20000 rows in {elapsed.ElapsedMilliseconds} ms, " +
            $"{watch.Rows.Count} transactions, p95 {watch.Milliseconds.Order().ElementAt(379):F2} ms, max {watch.Milliseconds.Max():F2} ms");
        watch.WriterBlockingLocks.ShouldBe(0);
        watch.WriterPassedAfter.ShouldBe(1);
        (await db.AgentTasks.AnyAsync(ct)).ShouldBeFalse();
        (await db.AgentTaskEvents.AnyAsync(ct)).ShouldBeFalse();
        (await db.AgentTaskLandNotifications.AnyAsync(ct)).ShouldBeFalse();
        watch.Rows.Sum().ShouldBe(20_000);
        watch.Checks.Sum().ShouldBe(400_000);
        watch.Statements.Min().ShouldBeGreaterThan(0);
        watch.Plans.ShouldBeGreaterThanOrEqualTo(watch.Statements.First());
        watch.Scans.ShouldBeEmpty();
    }

    private sealed class BatchWatch(NpgsqlConnection? writer = null) : DbTransactionInterceptor
    {
        private long _start;
        private int _statements;
        private (int Rows, int Checks) _before;
        private readonly List<NpgsqlCommand> _sample = [];
        private Task<int>? _write;
        public bool Measuring { get; set; }
        public int? WriterBlockingLocks { get; private set; }
        public int? WriterPassedAfter { get; private set; }
        public List<double> Milliseconds { get; } = [];
        public List<int> Rows { get; } = [];
        public List<int> Statements { get; } = [];
        public List<int> Checks { get; } = [];
        public int Plans { get; private set; }
        public List<string> Scans { get; } = [];

        public void Record(CommandExecutedEventData data)
        {
            if (!Measuring) return;
            if (data.Command.Transaction is not null)
                _statements += data.Command.CommandText.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length;
            if (Rows.Count == 0)
                _sample.Add(((NpgsqlCommand)data.Command).Clone());
        }

        public override async ValueTask<DbTransaction> TransactionStartedAsync(DbConnection connection,
            TransactionEndEventData eventData, DbTransaction result, CancellationToken cancellationToken = default)
        {
            _start = Stopwatch.GetTimestamp();
            _statements = 0;
            // A pooled backend can still have unflushed counts from earlier transactions.
            _before = await CountsAsync(result, cancellationToken);
            return result;
        }

        private static async Task<(int Rows, int Checks)> CountsAsync(DbTransaction transaction, CancellationToken ct)
        {
            // Count actual deletes including cascades. Each enabled row-level FK DELETE
            // trigger fires once per deleted row of its table, including the event rows.
            await using var command = transaction.Connection!.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                SELECT pg_stat_get_xact_tuples_deleted('"AgentTasks"'::regclass)::int,
                       sum(pg_stat_get_xact_tuples_deleted(t.tgrelid))::int
                FROM pg_trigger t JOIN pg_constraint c ON c.oid = t.tgconstraint
                WHERE c.contype = 'f' AND t.tgenabled IN ('O','A') AND (t.tgtype & 9) = 9
                """;
            await using var counts = await command.ExecuteReaderAsync(ct);
            await counts.ReadAsync(ct);
            return (counts.GetInt32(0), counts.GetInt32(1));
        }

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            var after = await CountsAsync(transaction, cancellationToken);
            Rows.Add(after.Rows - _before.Rows);
            Checks.Add(after.Checks - _before.Checks);
            Statements.Add(_statements);
            if (writer is null || Rows.Count != 1) return result;

            await using var command = transaction.Connection!.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                SELECT count(*)::int FROM pg_locks WHERE pid = pg_backend_pid() AND locktype = 'relation'
                AND mode IN ('ShareLock', 'ShareRowExclusiveLock', 'ExclusiveLock', 'AccessExclusiveLock')
                """;
            WriterBlockingLocks = (int)(await command.ExecuteScalarAsync(cancellationToken))!;
            // Explain the real discovery and transaction commands, with their original
            // parameters, while the backlog is full. EXPLAIN alone never repeats a write.
            foreach (var sample in _sample)
            {
                await using var plan = sample;
                plan.Connection = (NpgsqlConnection)transaction.Connection;
                plan.Transaction = (NpgsqlTransaction)transaction;
                plan.CommandText = "EXPLAIN " + plan.CommandText;
                await using var reader = await plan.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    var line = reader.GetString(0);
                    if (line.Contains("Seq Scan on \"AgentTasks\"", StringComparison.Ordinal)
                        || line.Contains("Seq Scan on \"AgentTaskEvents\"", StringComparison.Ordinal)
                        || line.Contains("Seq Scan on \"AgentTaskLandNotifications\"", StringComparison.Ordinal))
                        Scans.Add(line.Trim());
                }
                Plans++;
            }
            _sample.Clear();

            // Queue another writer behind this transaction's RowExclusiveLock. Wait
            // for PostgreSQL to confirm the blocker before allowing the commit.
            _write = WriteAsync(writer, cancellationToken);
            command.CommandText = $"SELECT pg_backend_pid() = ANY(pg_blocking_pids({writer.ProcessID}))";
            while (!Equals(await command.ExecuteScalarAsync(cancellationToken), true))
            {
                if (_write.IsCompleted)
                    throw new InvalidOperationException($"Writer finished without waiting ({await _write} rows).");
                await Task.Yield();
            }
            return result;
        }

        private static async Task<int> WriteAsync(NpgsqlConnection connection, CancellationToken ct)
        {
            await using var tx = await connection.BeginTransactionAsync(ct);
            await using var command = connection.CreateCommand();
            command.Transaction = tx;
            command.CommandText = """
                LOCK TABLE "AgentTasks" IN SHARE ROW EXCLUSIVE MODE;
                UPDATE "AgentTasks" SET "Title" = 'writer passed'
                WHERE "Id" = (SELECT "Id" FROM "AgentTasks" ORDER BY "Id" DESC LIMIT 1)
                """;
            var updated = await command.ExecuteNonQueryAsync(ct);
            await tx.CommitAsync(ct);
            return updated;
        }

        public override async Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            Milliseconds.Add(Stopwatch.GetElapsedTime(_start).TotalMilliseconds);
            if (_write is not null)
            {
                (await _write).ShouldBe(1);
                WriterPassedAfter = Milliseconds.Count;
                _write = null;
            }
        }
    }

    private static Guid Caller(AppDbContext db)
    {
        var id = Guid.NewGuid();
        db.AgentSessions.Add(new AgentSession
        {
            Id = id, DefinitionName = "caller", Cwd = ".", Status = SessionStatus.Running,
            CreatedAt = Now.AddDays(-200), StartedAt = Now.AddDays(-200), LastSeenAt = Now,
        });
        return id;
    }

    private static AgentTaskLandNotification Add(AppDbContext db, Guid session, LandNotificationState state,
        int days = 181, AgentTaskLandNotification? parent = null, LandNotificationKind kind = LandNotificationKind.TaskCompletion)
    {
        var at = Now.AddDays(-days);
        var id = Guid.NewGuid();
        var root = parent?.TaskId ?? id;
        var failed = kind == LandNotificationKind.DeliveryFailure;
        db.AgentTasks.Add(new AgentTask
        {
            Id = id, RootTaskId = root, ParentTaskId = parent?.TaskId, Depth = parent is null ? 0 : 1,
            Title = "retention", Goal = "report", WorkingDirectory = ".", ParentSessionId = session,
            Status = failed ? AgentTaskStatus.Failed : AgentTaskStatus.Succeeded, ReplyTo = AgentTaskReplyTo.Session,
            CreatedAt = at, CompletedAt = at,
        });
        var note = new AgentTaskLandNotification
        {
            Id = Guid.NewGuid(), TaskId = id, SourceEventId = Guid.NewGuid(), Kind = kind, State = state,
            Body = "report", ContentDigest = DelegationNoteDigest.Compute("report"),
            ReplyTo = AgentTaskReplyTo.Session, ParentSessionId = session, CreatedAt = at, NextAttemptAt = at,
            ConfirmedAt = state == LandNotificationState.Confirmed ? at : null,
            ConfirmingPromptSequence = state == LandNotificationState.Confirmed ? 21 : null,
            LastErrorCode = state switch
            {
                LandNotificationState.LegacyUnverified => AgentTaskLandNotificationService.ReceiptExpiredCode,
                LandNotificationState.NotRequired => "task_end_superseded",
                _ => null,
            },
            QueueMessageId = Guid.NewGuid(),
        };
        db.AgentTaskEvents.Add(new AgentTaskEvent
        {
            Id = note.SourceEventId, AgentTaskId = id, At = at,
            Type = failed ? AgentTaskEventType.Failed : AgentTaskEventType.Completed, Detail = "report",
        });
        db.AgentTaskLandNotifications.Add(note);
        db.SessionQueuedMessages.Add(new SessionQueuedMessage
        {
            Id = note.QueueMessageId.Value, SourceTaskId = id, SourceLandNotificationId = note.Id,
            AgentSessionId = session, Sequence = db.SessionQueuedMessages.Local.Count + 1, Body = note.Body,
            ConversationKey = $"task:{root:N}", Origin = QueuedMessageOrigin.Delegation, ContentDigest = note.ContentDigest,
            CreatedAt = at, RemoteSpillBody = "keep these bytes", ChannelReplyDiscoveryClosedAt = at,
            Status = state switch
            {
                LandNotificationState.Confirmed or LandNotificationState.AwaitingReceipt => QueuedMessageStatus.Sent,
                LandNotificationState.Queued or LandNotificationState.RetryPending or LandNotificationState.DestinationUnavailable
                    => QueuedMessageStatus.Pending,
                _ => QueuedMessageStatus.Canceled,
            },
        });
        return note;
    }

    private static DataRetentionService Service(AppDbContext db, RetentionSettings? settings = null)
    {
        var work = new EfUnitOfWork(db);
        var audit = Options.Create(new AuditSettings());
        return new DataRetentionService(new DataRetentionStore(db, work), work, Options.Create(settings ?? new RetentionSettings()),
            audit, new FakeTimeProvider(Now), NullLogger<DataRetentionService>.Instance,
            new AuditService(new AuditStore(db), work, new EfSetBasedWriter(db), audit));
    }
}
