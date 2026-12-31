using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// CARD-2896 S3. A task tree's archive holds every row the delete plan removes or changes, exactly as PostgreSQL gave it, and is
/// read back from the database and checked step by step before anything is deleted.
/// </summary>
[Category("Integration")]
public sealed class TaskTreeArchiveTests
{
    private static readonly DateTime Now = new(2026, 12, 31, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task C2896_A_tree_is_archived_with_every_row_the_delete_touches_and_read_back()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var session = Session(db);
        var root = Task(db, null, session);
        var child = Task(db, root, session);
        var note = FinishedNote(db, child, session);
        var other = Task(db, null, session);
        var diagnosis = new DiagnosisRecord
        {
            Id = Guid.NewGuid(), Kind = DiagnosisKind.Title, TaskId = other.Id, DiagnoseTaskId = child.Id,
            Outcome = DiagnosisOutcome.Applied, CreatedAt = Now,
        };
        db.Diagnoses.Add(diagnosis);
        await db.SaveChangesAsync();
        var steps = TaskTreeDeletePlan.Build(db.Model);
        var memberRoots = new Dictionary<Guid, Guid> { [root.Id] = root.Id, [child.Id] = root.Id };

        await using var tx = await db.Database.BeginTransactionAsync();
        var trees = await TaskTreeArchive.ReadAsync(db, steps, memberRoots, default);
        var ids = await TaskTreeArchive.WriteAsync(db, trees, TaskReferenceInventory.Version, Now, default);
        await tx.CommitAsync();

        var tree = trees.ShouldHaveSingleItem();
        tree.Members.ShouldBe(new[] { root.Id, child.Id }.Order().ToList());
        tree.Rows.Keys.ShouldBe(steps.Select(s => s.Name), ignoreOrder: true);
        Count(tree, "AgentTasks").ShouldBe(2);
        Count(tree, "AgentTaskEvents").ShouldBe(1);
        Count(tree, "AgentTaskLandNotifications").ShouldBe(1);
        Count(tree, "SessionQueuedMessages").ShouldBe(1);
        Count(tree, "Diagnoses", TaskTreeDeleteKind.SetNull).ShouldBe(1);
        tree.Rows[steps.Single(s => s.Table == "SessionQueuedMessages").Name].Single().ShouldContain("keep these bytes");
        tree.Rows[steps.Single(s => s.Table == "Diagnoses" && s.Kind == TaskTreeDeleteKind.SetNull).Name].Single()
            .ShouldContain(child.Id.ToString(), customMessage: "the set-null row is kept as it is before the update");

        var stored = await db.TaskRetentionArchives.AsNoTracking().SingleAsync();
        stored.Id.ShouldBe(ids[root.Id]);
        stored.RootTaskId.ShouldBe(root.Id);
        stored.Members.ShouldBe(2);
        stored.Rows.ShouldBe(tree.RowCount);
        stored.MigrationId.ShouldBe((await db.Database.GetAppliedMigrationsAsync()).Last());
        stored.ProductVersion.ShouldNotBeNullOrWhiteSpace();
        stored.InventoryVersion.ShouldBe(TaskReferenceInventory.Version);
        var payload = TaskTreeArchive.Decompress(stored.Payload);
        payload.Keys.ShouldBe(tree.Rows.Keys, ignoreOrder: true);
        foreach (var (step, rows) in tree.Rows)
            payload[step].ShouldBe(rows, $"step {step}");

        // Archiving deletes nothing.
        (await db.AgentTasks.CountAsync()).ShouldBe(3);
        (await db.Diagnoses.AsNoTracking().SingleAsync()).DiagnoseTaskId.ShouldBe(child.Id);
        note.Id.ShouldNotBe(Guid.Empty);
    }

    [Test]
    [Arguments("manifest")]
    [Arguments("payload")]
    public async Task C2896_An_archive_that_reads_back_different_is_refused(string part)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var session = Session(db);
        var first = Task(db, null, session);
        var second = Task(db, null, session);
        FinishedNote(db, second, session);
        await db.SaveChangesAsync();
        // Stands in for storage that loses or mixes up what was written: the second insert gets the first archive's payload.
        var change = part == "manifest"
            ? """NEW."Manifest" := jsonb_build_object();"""
            : """NEW."Payload" := COALESCE((SELECT a."Payload" FROM "TaskRetentionArchives" a LIMIT 1), NEW."Payload");""";
        await db.Database.ExecuteSqlRawAsync($"""
            CREATE FUNCTION archive_tamper() RETURNS trigger LANGUAGE plpgsql AS $f$ BEGIN {change} RETURN NEW; END $f$;
            CREATE TRIGGER archive_tamper BEFORE INSERT ON "TaskRetentionArchives" FOR EACH ROW EXECUTE FUNCTION archive_tamper();
            """);
        var steps = TaskTreeDeletePlan.Build(db.Model);
        var memberRoots = new Dictionary<Guid, Guid> { [first.Id] = first.Id, [second.Id] = second.Id };

        await using var tx = await db.Database.BeginTransactionAsync();
        var trees = await TaskTreeArchive.ReadAsync(db, steps, memberRoots, default);
        var error = await Should.ThrowAsync<TaskTreeArchiveMismatchException>(
            () => TaskTreeArchive.WriteAsync(db, trees, TaskReferenceInventory.Version, Now, default));
        await tx.RollbackAsync();

        error.Message.ShouldContain($"the {part} read back differs");
        error.Message.ShouldNotContain("report", customMessage: "an archive message names steps, never row content");
        (await db.TaskRetentionArchives.AnyAsync()).ShouldBeFalse();
    }

    private static int Count(TaskTreeArchiveContent tree, string table, TaskTreeDeleteKind kind = TaskTreeDeleteKind.Delete) =>
        tree.Rows.Where(p => p.Key.StartsWith(table + ".", StringComparison.Ordinal) || p.Key == table)
            .Where(p => kind == TaskTreeDeleteKind.SetNull ? p.Key.EndsWith(":set-null", StringComparison.Ordinal) : !p.Key.EndsWith(":set-null", StringComparison.Ordinal))
            .Sum(p => p.Value.Count);

    private static Guid Session(AppDbContext db)
    {
        var id = Guid.NewGuid();
        db.AgentSessions.Add(new AgentSession
        {
            Id = id, DefinitionName = "caller", Cwd = ".", Status = SessionStatus.Running,
            CreatedAt = Now.AddDays(-200), StartedAt = Now.AddDays(-200), LastSeenAt = Now,
        });
        return id;
    }

    private static AgentTask Task(AppDbContext db, AgentTask? parent, Guid session)
    {
        var at = Now.AddDays(-200);
        var id = Guid.NewGuid();
        var task = new AgentTask
        {
            Id = id, RootTaskId = parent?.RootTaskId ?? id, ParentTaskId = parent?.Id, Depth = parent is null ? 0 : parent.Depth + 1,
            Title = "retention", Goal = "report", WorkingDirectory = ".", ParentSessionId = session,
            Status = AgentTaskStatus.Succeeded, ReplyTo = AgentTaskReplyTo.Session, CreatedAt = at, CompletedAt = at,
        };
        db.AgentTasks.Add(task);
        return task;
    }

    private static AgentTaskLandNotification FinishedNote(AppDbContext db, AgentTask task, Guid session)
    {
        var at = task.CreatedAt;
        var note = new AgentTaskLandNotification
        {
            Id = Guid.NewGuid(), TaskId = task.Id, SourceEventId = Guid.NewGuid(), Kind = LandNotificationKind.TaskCompletion,
            State = LandNotificationState.Confirmed, Body = "report", ContentDigest = DelegationNoteDigest.Compute("report"),
            ReplyTo = AgentTaskReplyTo.Session, ParentSessionId = session, CreatedAt = at, NextAttemptAt = at,
            ConfirmedAt = at, ConfirmingPromptSequence = 21, QueueMessageId = Guid.NewGuid(),
        };
        db.AgentTaskEvents.Add(new AgentTaskEvent
        {
            Id = note.SourceEventId, AgentTaskId = task.Id, At = at, Type = AgentTaskEventType.Completed, Detail = "report",
        });
        db.AgentTaskLandNotifications.Add(note);
        db.SessionQueuedMessages.Add(new SessionQueuedMessage
        {
            Id = note.QueueMessageId.Value, SourceTaskId = task.Id, SourceLandNotificationId = note.Id, AgentSessionId = session,
            Sequence = db.SessionQueuedMessages.Local.Count + 1, Body = note.Body, ConversationKey = $"task:{task.RootTaskId:N}",
            Origin = QueuedMessageOrigin.Delegation, ContentDigest = note.ContentDigest, CreatedAt = at,
            RemoteSpillBody = "keep these bytes", ChannelReplyDiscoveryClosedAt = at, Status = QueuedMessageStatus.Sent,
        });
        return note;
    }
}
