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
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
public sealed class CompletionNoteRetentionTests
{
    private static readonly DateTime Now = new(2026, 12, 30, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    [Arguments(TaskRetentionPasses.Old)]
    [Arguments(TaskRetentionPasses.New)]
    public async Task Only_finished_caller_notes_go_with_old_trees_and_their_events_and_queue_rows(string pass)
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

        (await PreviewAsync(db, pass)).ShouldBe((4, 5));
        (await db.AgentTaskLandNotifications.CountAsync()).ShouldBe(14);
        (await PruneAsync(db, pass)).ShouldBe(5);
        (await PreviewAsync(db, pass)).Tasks.ShouldBe(0);
        (await PruneAsync(db, pass)).ShouldBe(0);
        var ids = kept.Select(n => n.TaskId).ToArray();
        (await db.AgentTasks.Select(t => t.Id).ToArrayAsync()).ShouldBe(ids, ignoreOrder: true);
        (await db.AgentTaskEvents.Select(e => e.Id).ToArrayAsync()).ShouldBe(kept.Select(n => n.SourceEventId), ignoreOrder: true);
        (await db.AgentTaskLandNotifications.Select(n => n.Id).ToArrayAsync()).ShouldBe(kept.Select(n => n.Id), ignoreOrder: true);
        var rows = await db.SessionQueuedMessages.ToListAsync();
        rows.Select(m => m.Id).ShouldBe(kept.Select(n => n.QueueMessageId!.Value), ignoreOrder: true);
        rows.ShouldAllBe(m => m.RemoteSpillBody == "keep these bytes");
    }

    [Test]
    [Arguments(TaskRetentionPasses.Old)]
    [Arguments(TaskRetentionPasses.New)]
    public async Task A_confirmation_between_discovery_and_execution_releases_the_tree(string pass)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var note = Add(db, Caller(db), LandNotificationState.AwaitingReceipt);
        await db.SaveChangesAsync();
        (await PreviewAsync(db, pass)).Tasks.ShouldBe(0);

        await using (var other = new AppDbContext(options))
        {
            var waiting = await other.AgentTaskLandNotifications.SingleAsync();
            waiting.State = LandNotificationState.Confirmed;
            waiting.ConfirmedAt = Now;
            waiting.ConfirmingPromptSequence = 22;
            await other.SaveChangesAsync();
        }

        (await PruneAsync(db, pass)).ShouldBe(1);
        (await db.AgentTaskLandNotifications.AnyAsync(n => n.Id == note.Id)).ShouldBeFalse();
        (await db.SessionQueuedMessages.AnyAsync()).ShouldBeFalse();
    }

    [Test]
    [Arguments("note", TaskRetentionPasses.Old)]
    [Arguments("task", TaskRetentionPasses.Old)]
    [Arguments("note", TaskRetentionPasses.New)]
    [Arguments("task", TaskRetentionPasses.New)]
    public async Task A_tree_that_reopens_between_choice_and_deletion_stays_whole(string reopened, string pass)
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
        // New: the mark is written first; the change lands as the delete transaction begins, after the choice.
        if (pass == TaskRetentionPasses.New)
            (await Service(db, TaskRetentionMode.Mark).RunTaskMarkPassAsync(default)).NewMarks.ShouldBe(1);
        await using var prune = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>(options).AddInterceptors(reopen).Options);
        var deleted = pass == TaskRetentionPasses.Old
            ? await Service(prune).PruneTasksAsync(default)
            : (await Service(prune, TaskRetentionMode.Delete).RunTaskDeletePassAsync(default)).DeletedTasks;
        deleted.ShouldBe(0);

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
    [Arguments(TaskRetentionPasses.Old)]
    [Arguments(TaskRetentionPasses.New)]
    public async Task A_shared_spill_stays_readable_for_a_surviving_note(string pass)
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
            (await PruneAsync(db, pass)).ShouldBe(1);
            (await db.AgentTaskLandNotifications.AsNoTracking().SingleAsync()).Id.ShouldBe(waiting.Id);
            (await File.ReadAllTextAsync(file)).ShouldBe(body);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Test]
    [Arguments(TaskRetentionPasses.Old)]
    [Arguments(TaskRetentionPasses.New)]
    public async Task Failed_commit_rolls_back_message_note_event_and_task_together(string pass)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var note = Add(db, Caller(db), LandNotificationState.Canceled);
        await db.SaveChangesAsync();
        await using var prune = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString, new FailCommit()));
        var store = new DataRetentionStore(prune, new EfUnitOfWork(prune));
        if (pass == TaskRetentionPasses.New)
            (await Service(db, TaskRetentionMode.Mark).RunTaskMarkPassAsync(default)).NewMarks.ShouldBe(1);
        var failure = await Should.ThrowAsync<InvalidOperationException>(() => pass == TaskRetentionPasses.Old
            ? store.DeleteTaskTreesAsync([note.TaskId], Now.AddDays(-180), [], default)
            : Service(prune, TaskRetentionMode.Delete).RunTaskDeletePassAsync(default));
        failure.Message.ShouldBe("planned rollback");
        (await db.TaskRetentionArchives.CountAsync()).ShouldBe(0);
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
            if (!withNotes) (await seed.AgentTaskLandNotifications.ExecuteDeleteAsync()).ShouldBe(20_000);
        }

        var watch = new BatchWatch();
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>(options).AddInterceptors(watch).Options);
        var service = Service(db);
        if (withNotes)
        {
            var preview = await service.PreviewTasksAsync(default);
            preview.Rows.ShouldBe(5_000);
            preview.Batches.ShouldBe(50);
            preview.ScanComplete.ShouldBeFalse();
            watch.Milliseconds.ShouldBeEmpty();
        }
        var elapsed = Stopwatch.StartNew();
        for (var sweep = 1; sweep <= 4; sweep++)
        {
            (await service.PruneTasksAsync(default)).ShouldBe(5_000);
            watch.Milliseconds.Count.ShouldBe(sweep * 50);
            (await db.AgentTaskLandNotifications.CountAsync()).ShouldBe(withNotes ? 20_000 - sweep * 5_000 : 0);
        }
        Console.WriteLine($"CARD-2892 withNotes={withNotes}, 20000 rows in {elapsed.ElapsedMilliseconds} ms, 200 transactions, " +
            $"p95 {watch.Milliseconds.Order().ElementAt(189):F2} ms, max {watch.Milliseconds.Max():F2} ms");
        watch.WriterBlockingLocks.ShouldBe(0);
        (await db.AgentTasks.AnyAsync()).ShouldBeFalse();
        (await db.AgentTaskEvents.AnyAsync()).ShouldBeFalse();
    }

    private sealed class BatchWatch : DbTransactionInterceptor
    {
        private long _start;
        public int? WriterBlockingLocks { get; private set; }
        public List<double> Milliseconds { get; } = [];

        public override ValueTask<DbTransaction> TransactionStartedAsync(DbConnection connection,
            TransactionEndEventData eventData, DbTransaction result, CancellationToken cancellationToken = default)
        {
            _start = Stopwatch.GetTimestamp();
            return ValueTask.FromResult(result);
        }

        // Inspect the first delete at commit, when all of its table locks are still held.
        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (WriterBlockingLocks is null)
            {
                await using var command = transaction.Connection!.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = """
                    SELECT count(*)::int FROM pg_locks WHERE pid = pg_backend_pid() AND locktype = 'relation'
                    AND mode IN ('ShareLock', 'ShareRowExclusiveLock', 'ExclusiveLock', 'AccessExclusiveLock')
                    """;
                WriterBlockingLocks = (int)(await command.ExecuteScalarAsync(cancellationToken))!;
            }
            return result;
        }

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            Milliseconds.Add(Stopwatch.GetElapsedTime(_start).TotalMilliseconds);
            return Task.CompletedTask;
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

    private static readonly RetentionSettings Window = new() { TaskRetentionDays = 180 };

    /// <summary>CARD-2896 S3. The old prune, or the new mark pass then delete pass.</summary>
    private static Task<int> PruneAsync(AppDbContext db, string pass) =>
        TaskRetentionPasses.PruneAsync(pass, db, Window, new FakeTimeProvider(Now));

    private static Task<(int Trees, int Tasks)> PreviewAsync(AppDbContext db, string pass) =>
        TaskRetentionPasses.PreviewAsync(pass, db, Window, new FakeTimeProvider(Now));

    private static DataRetentionService Service(AppDbContext db, TaskRetentionMode mode) =>
        TaskRetentionPasses.Service(db, TaskRetentionPasses.With(Window, mode), new FakeTimeProvider(Now));

    private static DataRetentionService Service(AppDbContext db)
    {
        var work = new EfUnitOfWork(db);
        var audit = Options.Create(new AuditSettings());
        return new DataRetentionService(new DataRetentionStore(db, work), work, Options.Create(new RetentionSettings { TaskRetentionDays = 180, TaskRetentionMode = TaskRetentionMode.Delete }),
            audit, new FakeTimeProvider(Now), NullLogger<DataRetentionService>.Instance,
            new AuditService(new AuditStore(db), work, new EfSetBasedWriter(db), audit));
    }
}
