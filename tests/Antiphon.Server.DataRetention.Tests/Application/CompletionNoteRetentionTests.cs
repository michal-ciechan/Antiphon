using System.Data.Common;
using Antiphon.Server.Application.Interfaces;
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

        (await PreviewAsync(db)).ShouldBe((4, 5));
        (await db.AgentTaskLandNotifications.CountAsync()).ShouldBe(14);
        (await PruneAsync(db)).ShouldBe(5);
        (await PreviewAsync(db)).Tasks.ShouldBe(0);
        (await PruneAsync(db)).ShouldBe(0);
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
        (await PreviewAsync(db)).Tasks.ShouldBe(0);

        await using (var other = new AppDbContext(options))
        {
            var waiting = await other.AgentTaskLandNotifications.SingleAsync();
            waiting.State = LandNotificationState.Confirmed;
            waiting.ConfirmedAt = Now;
            waiting.ConfirmingPromptSequence = 22;
            await other.SaveChangesAsync();
        }

        (await PruneAsync(db)).ShouldBe(1);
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
        // The mark is written first; the change lands as the delete transaction begins, after the choice.
        (await Service(db, TaskRetentionMode.Mark).RunTaskMarkPassAsync(default)).NewMarks.ShouldBe(1);
        await using var prune = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>(options).AddInterceptors(reopen).Options);
        (await Service(prune, TaskRetentionMode.Delete).RunTaskDeletePassAsync(default)).DeletedTasks.ShouldBe(0);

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
            (await PruneAsync(db)).ShouldBe(1);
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
        (await Service(db, TaskRetentionMode.Mark).RunTaskMarkPassAsync(default)).NewMarks.ShouldBe(1);
        // CARD-2896 S3b review: an unexpected error refuses its tree alone (by type, no text) and the pass goes on.
        var report = await Service(prune, TaskRetentionMode.Delete).RunTaskDeletePassAsync(default);
        var refusal = report.Refusals.ShouldHaveSingleItem();
        refusal.Status.ShouldBe(TaskRetentionBatchStatus.Failed);
        refusal.Detail.ShouldBe("System.InvalidOperationException");
        report.DeletedTrees.ShouldBe(0);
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

    /// <summary>CARD-2896 S3. The mark pass then the delete pass.</summary>
    private static Task<int> PruneAsync(AppDbContext db) =>
        TaskRetentionPasses.PruneAsync(db, Window, new FakeTimeProvider(Now));

    private static Task<(int Trees, int Tasks)> PreviewAsync(AppDbContext db) =>
        TaskRetentionPasses.PreviewAsync(db, Window, new FakeTimeProvider(Now));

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
