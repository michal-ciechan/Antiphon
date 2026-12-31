using System.Data.Common;
using System.Diagnostics;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2896 S3. The delete pass: a due tree is archived and deleted whole in one transaction; a changed tree loses its mark, a held
/// one keeps it; a foreign key nothing knew about refuses only its own tree; a writer holding a member row makes it give way; the
/// per-tree limit, the live mode and the window stop it; an archive that reads back different deletes nothing.
/// </summary>
[Category("Integration")]
public sealed class TaskRetentionDeletePassTests
{
    private static readonly DateTime Now = new(2026, 12, 31, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task C2896_A_due_tree_is_archived_and_deleted_whole()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var session = Session(db);
        var root = Task(db, null, session);
        var child = Task(db, root, session);
        Event(db, root);
        FinishedNote(db, child, session);
        var other = Task(db, null, session, days: 1);
        db.Diagnoses.Add(new DiagnosisRecord
        {
            Id = Guid.NewGuid(), Kind = DiagnosisKind.Title, TaskId = other.Id, DiagnoseTaskId = child.Id,
            Outcome = DiagnosisOutcome.Applied, CreatedAt = Now,
        });
        await db.SaveChangesAsync();

        (await Mark(db)).NewMarks.ShouldBe(1);
        var report = await Delete(db);

        report.DueMarks.ShouldBe(1);
        report.DeletedTrees.ShouldBe(1);
        report.DeletedTasks.ShouldBe(2);
        report.Rows.ShouldBeGreaterThanOrEqualTo(7, "two tasks, two events, a note, its queue row, the set-null diagnosis, the mark");
        (await db.AgentTasks.Select(t => t.Id).ToListAsync()).ShouldBe([other.Id]);
        (await db.AgentTaskEvents.AnyAsync()).ShouldBeFalse();
        (await db.AgentTaskLandNotifications.AnyAsync()).ShouldBeFalse();
        (await db.SessionQueuedMessages.AnyAsync()).ShouldBeFalse();
        (await db.TaskRetentionMarks.AnyAsync()).ShouldBeFalse();
        (await db.Diagnoses.AsNoTracking().SingleAsync()).DiagnoseTaskId.ShouldBeNull();
        var archive = await db.TaskRetentionArchives.AsNoTracking().SingleAsync();
        archive.RootTaskId.ShouldBe(root.Id);
        archive.Members.ShouldBe(2);
        archive.Rows.ShouldBe(report.Rows);
        var payload = TaskTreeArchive.Decompress(archive.Payload);
        payload.Single(p => p.Key.StartsWith("Diagnoses.DiagnoseTaskId", StringComparison.Ordinal)).Value.Single()
            .ShouldContain(child.Id.ToString(), customMessage: "the archive keeps the diagnosis as it was before the update");
    }

    [Test]
    public async Task C2896_A_tree_that_changed_after_its_mark_stays_and_loses_the_mark()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var root = Task(db, null, Session(db));
        await db.SaveChangesAsync();
        await Mark(db);
        Event(db, root);
        await db.SaveChangesAsync();

        var report = await Delete(db);

        report.DeletedTrees.ShouldBe(0);
        report.RemovedMarks.ShouldBe(1);
        report.Kept.Select(k => k.Reason).ShouldBe([TaskRetentionRefusal.Changed]);
        (await db.AgentTasks.AnyAsync()).ShouldBeTrue();
        (await db.TaskRetentionMarks.AnyAsync()).ShouldBeFalse();
        (await db.TaskRetentionArchives.AnyAsync()).ShouldBeFalse();
    }

    [Test]
    public async Task C2896_A_tree_held_after_its_mark_stays_and_keeps_the_mark()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var session = Session(db);
        var root = Task(db, null, session);
        await db.SaveChangesAsync();
        await Mark(db);
        Task(db, null, session, days: 0).ReviewSubjectTaskId = root.Id;
        await db.SaveChangesAsync();

        var report = await Delete(db);

        report.DeletedTrees.ShouldBe(0);
        report.RemovedMarks.ShouldBe(0);
        report.Kept.ShouldHaveSingleItem().Reason.ShouldContain("ReviewSubjectTaskId");
        (await db.TaskRetentionMarks.AsNoTracking().SingleAsync()).RootTaskId.ShouldBe(root.Id);
    }

    [Test]
    public async Task C2896_A_foreign_key_nothing_knew_about_refuses_only_its_own_tree()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var session = Session(db);
        var good = Task(db, null, session);
        var bad = Task(db, null, session);
        var named = Event(db, bad);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync("""CREATE TABLE "UnknownEventRefs" ("EventId" uuid REFERENCES "AgentTaskEvents" ("Id"))""");
        await db.Database.ExecuteSqlInterpolatedAsync($"""INSERT INTO "UnknownEventRefs" VALUES ({named})""");
        await Mark(db);

        var report = await Delete(db);

        report.DeletedTrees.ShouldBe(1);
        report.Batches.ShouldBe(3, "the batch of both, then each alone");
        var refusal = report.Refusals.ShouldHaveSingleItem();
        refusal.RootTaskId.ShouldBe(bad.Id);
        refusal.Status.ShouldBe(TaskRetentionBatchStatus.ConstraintRefused);
        refusal.Detail.ShouldBe("UnknownEventRefs_EventId_fkey");
        (await db.AgentTasks.Select(t => t.Id).ToListAsync()).ShouldBe([bad.Id]);
        (await db.TaskRetentionMarks.AsNoTracking().SingleAsync()).DeleteRefusal.ShouldBe("UnknownEventRefs_EventId_fkey");

        // Left out until its mark restarts.
        var again = await Delete(db);
        again.DueMarks.ShouldBe(0);
        again.Batches.ShouldBe(0);
    }

    [Test]
    public async Task C2896_A_batch_retried_tree_by_tree_still_stops_when_the_mode_goes_off()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var session = Session(db);
        var trees = Enumerable.Range(0, 20).Select(_ => Task(db, null, session)).ToList();
        var bad = trees.MaxBy(tree => tree.Id)!; // marks go in root id order: the refused tree is retried last
        var named = Event(db, bad);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync("""CREATE TABLE "UnknownEventRefs" ("EventId" uuid REFERENCES "AgentTaskEvents" ("Id"))""");
        await db.Database.ExecuteSqlInterpolatedAsync($"""INSERT INTO "UnknownEventRefs" VALUES ({named})""");
        await Mark(db);
        var off = DeleteSettings();
        off.TaskRetentionMode = TaskRetentionMode.Off;

        // Reads: the constructor, the batch of 20, the first tree alone; Off from the second retry on.
        var report = await Service(db, new SwitchingAfter(DeleteSettings(), off, reads: 3)).RunTaskDeletePassAsync(default);

        report.DeletedTrees.ShouldBe(1, "the retries pass the same live check as any batch");
        report.StoppedByMode.ShouldBeTrue();
        report.Batches.ShouldBe(2, "the batch of 20, then one tree alone");
        (await db.AgentTasks.CountAsync()).ShouldBe(19);
    }

    [Test]
    public async Task C2896_An_unexpected_error_refuses_only_its_own_tree_by_type_and_keeps_its_mark()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var session = Session(db);
        Task(db, null, session);
        Task(db, null, session);
        var bad = Task(db, null, session);
        Event(db, bad, "explode");
        await db.SaveChangesAsync();
        await Explode(db);
        await Mark(db);

        var report = await Delete(db);

        report.DeletedTrees.ShouldBe(2);
        report.Batches.ShouldBe(4, "the batch of three, then each alone");
        var refusal = report.Refusals.ShouldHaveSingleItem();
        refusal.RootTaskId.ShouldBe(bad.Id);
        refusal.Status.ShouldBe(TaskRetentionBatchStatus.Failed);
        refusal.Detail.ShouldContain("Npgsql.PostgresException");
        refusal.Detail.ShouldNotContain("row content", Case.Insensitive, "the error's type only, never its text");
        report.StoppedByErrors.ShouldBeFalse();
        (await db.AgentTasks.Select(t => t.Id).ToListAsync()).ShouldBe([bad.Id]);
        (await db.TaskRetentionMarks.AsNoTracking().SingleAsync()).DeleteRefusal.ShouldBeNull("a passing fault must not keep the tree out");
        (await Delete(db)).DueMarks.ShouldBe(1, "the next sweep tries it again");
    }

    [Test]
    public async Task C2896_Trees_that_always_fail_do_not_hold_back_the_others()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var session = Session(db);
        var trees = Enumerable.Range(0, 10).Select(_ => Task(db, null, session)).OrderBy(tree => tree.Id).ToList();
        foreach (var bad in trees.Take(3)) // the first three in mark order, every sweep
            Event(db, bad, "explode");
        await db.SaveChangesAsync();
        await Explode(db);
        await Mark(db);

        var report = await Delete(db);

        report.DeletedTrees.ShouldBe(7, "a tree's own error is refused and the next tree goes on");
        report.Refusals.Select(r => r.RootTaskId).ShouldBe(trees.Take(3).Select(tree => tree.Id));
        report.StoppedByErrors.ShouldBeFalse();
        report.Batches.ShouldBe(11, "the batch of ten, then each alone");
        var next = await Delete(db);
        (next.DueMarks, next.DeletedTrees, next.Refusals.Count, next.StoppedByErrors).ShouldBe((3, 0, 3, false));
    }

    [Test]
    public async Task C2896_Three_connection_failures_in_a_row_end_the_pass()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var session = Session(db);
        for (var i = 0; i < 5; i++)
            Task(db, null, session);
        await db.SaveChangesAsync();
        await Mark(db);
        await using var deleting = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>(options).AddInterceptors(new LostConnection(beforeCommit: true)).Options);

        var report = await Delete(deleting);

        report.StoppedByErrors.ShouldBeTrue();
        report.Batches.ShouldBe(4, "the batch of five, then three trees alone");
        report.Refusals.Count.ShouldBe(3);
        report.Refusals.ShouldAllBe(r => r.Detail.Contains("Npgsql.NpgsqlException"));
        report.DeletedTrees.ShouldBe(0);
        (await db.TaskRetentionMarks.CountAsync()).ShouldBe(5);
        (await db.TaskRetentionArchives.AnyAsync()).ShouldBeFalse();
    }

    [Test]
    public async Task C2896_A_commit_answered_with_an_error_counts_its_trees_as_deleted()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var session = Session(db);
        for (var i = 0; i < 4; i++)
            Event(db, Task(db, null, session));
        await db.SaveChangesAsync();
        await Mark(db);
        await using var deleting = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>(options).AddInterceptors(new LostConnection(beforeCommit: false)).Options);

        var report = await Delete(deleting);

        report.DeletedTrees.ShouldBe(4, "the database says the commit went through");
        report.DeletedTasks.ShouldBe(4);
        report.Rows.ShouldBeGreaterThan(0);
        report.ArchiveBytes.ShouldBeGreaterThan(0);
        report.Batches.ShouldBe(1, "nothing is retried");
        report.Refusals.ShouldBeEmpty();
        report.Kept.ShouldBeEmpty("not gone: deleted");
        (await db.TaskRetentionArchives.CountAsync()).ShouldBe(4);
        (await db.AgentTasks.CountAsync()).ShouldBe(0);
    }

    [Test]
    public async Task C2896_A_batch_that_fails_as_a_whole_says_so_at_once_by_type()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var session = Session(db);
        Task(db, null, session);
        Event(db, Task(db, null, session), "explode");
        await db.SaveChangesAsync();
        await Explode(db);
        await Mark(db);
        var logger = new ListLogger<DataRetentionService>();

        await Service(db, Options.Create(DeleteSettings()), logger).RunTaskDeletePassAsync(default);

        var warning = logger.Entries.First(e => e.Level == LogLevel.Warning);
        warning.Message.ShouldStartWith("Task retention delete: a batch of 2 tree(s) failed as a whole: Failed Npgsql.PostgresException");
        logger.Entries.ShouldAllBe(e => !e.Message.Contains("row content"));
    }

    /// <summary>The connection drops at the commit: before it is sent (nothing committed) or after it went through.</summary>
    private sealed class LostConnection(bool beforeCommit) : DbTransactionInterceptor
    {
        private bool thrown;

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction, TransactionEventData eventData,
            InterceptionResult result, CancellationToken cancellationToken = default) =>
            beforeCommit ? throw Lost() : ValueTask.FromResult(result);

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (beforeCommit || thrown)
                return System.Threading.Tasks.Task.CompletedTask;
            thrown = true;
            throw Lost();
        }

        private static Npgsql.NpgsqlException Lost() => new("connection lost", new System.IO.IOException("broken pipe"));
    }

    [Test]
    public async Task C2896_A_batch_that_gave_way_goes_tree_by_tree_and_names_the_held_tree()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var session = Session(db);
        var trees = Enumerable.Range(0, 3).Select(_ => Task(db, null, session)).ToList();
        await db.SaveChangesAsync();
        await Mark(db);
        var heldTree = trees[1];

        await using var writer = new AppDbContext(options);
        await using var held = await writer.Database.BeginTransactionAsync();
        await writer.Database.ExecuteSqlInterpolatedAsync($"""SELECT 1 FROM "AgentTasks" WHERE "Id" = {heldTree.Id} FOR UPDATE""");
        var settings = DeleteSettings();
        settings.TaskRetentionLockTimeoutMilliseconds = 100;
        var report = await Service(db, settings).RunTaskDeletePassAsync(default);
        await held.RollbackAsync();

        report.DeletedTrees.ShouldBe(2, "the held row no longer keeps back its whole batch");
        report.GaveWay.ShouldBe(2, "the batch, then the held tree alone");
        report.GaveWayRoots.ShouldBe([heldTree.Id]);
        (await db.AgentTasks.Select(t => t.Id).ToListAsync()).ShouldBe([heldTree.Id]);
        (await db.TaskRetentionMarks.AsNoTracking().SingleAsync()).RootTaskId.ShouldBe(heldTree.Id);
    }

    /// <summary>An error none of the delete's handled cases covers: a trigger that raises on deleting an event marked explode.</summary>
    private static Task<int> Explode(AppDbContext db) => db.Database.ExecuteSqlRawAsync("""
        CREATE FUNCTION explode() RETURNS trigger LANGUAGE plpgsql AS $f$ BEGIN RAISE EXCEPTION 'row content that must not leak' USING ERRCODE = 'P0001'; END $f$;
        CREATE TRIGGER explode BEFORE DELETE ON "AgentTaskEvents" FOR EACH ROW WHEN (OLD."Detail" = 'explode') EXECUTE FUNCTION explode();
        """);

    [Test]
    public async Task C2896_A_database_cascade_the_model_does_not_know_stops_every_delete()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var root = Task(db, null, Session(db));
        var named = Event(db, root);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync(
            """CREATE TABLE "CascadingEventRefs" ("EventId" uuid REFERENCES "AgentTaskEvents" ("Id") ON DELETE CASCADE)""");
        await db.Database.ExecuteSqlInterpolatedAsync($"""INSERT INTO "CascadingEventRefs" VALUES ({named})""");
        await Mark(db);

        var report = await Delete(db);

        report.SkipReason.ShouldBe("foreign keys resolve on delete outside the plan: CascadingEventRefs.EventId (cascade from AgentTaskEvents)");
        report.Batches.ShouldBe(0);
        (await db.AgentTasks.AnyAsync()).ShouldBeTrue();
        (await db.Database.SqlQueryRaw<int>("""SELECT count(*)::int AS "Value" FROM "CascadingEventRefs" """).SingleAsync()).ShouldBe(1);
    }

    [Test]
    public async Task C2896_A_tree_that_leaves_the_batch_holds_the_rows_its_staying_rows_name()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var session = Session(db);
        var leaving = Task(db, null, session);
        var named = Task(db, null, session);
        // A finished note of one tree names an event of the other: with both in the batch the note goes with its tree.
        FinishedNote(db, leaving, session, sourceEvent: Event(db, named));
        await db.SaveChangesAsync();
        (await Mark(db)).NewMarks.ShouldBe(2);
        // The hold lands after the wide check, as the transaction begins: the tree leaves the batch inside the locks.
        var hold = new OnTransactionStart(async () =>
        {
            await using var other = new AppDbContext(options);
            Task(other, null, session, days: 0).ReviewSubjectTaskId = leaving.Id;
            await other.SaveChangesAsync();
        });
        await using var deleting = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>(options).AddInterceptors(hold).Options);

        var report = await Service(deleting, DeleteSettings()).RunTaskDeletePassAsync(default);

        hold.Ran.ShouldBeTrue();

        report.Batches.ShouldBe(1, "decided inside the first transaction, not by a refused delete");
        report.Refusals.ShouldBeEmpty();
        report.DeletedTrees.ShouldBe(0);
        report.Kept.Select(k => k.Reason).Order(StringComparer.Ordinal).ShouldBe(
            ["AgentTasks.ReviewSubjectTaskId", "restrict:AgentTaskLandNotifications.SourceEventId"]);
        (await db.TaskRetentionMarks.CountAsync()).ShouldBe(2);
    }

    [Test]
    public async Task C2896_A_reference_written_after_the_wide_check_is_found_inside_the_locks()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var session = Session(db);
        var root = Task(db, null, session);
        await db.SaveChangesAsync();
        await Mark(db);
        // The wide check runs before the transaction; this lands as the transaction begins, before the locks.
        var write = new OnTransactionStart(async () =>
        {
            await using var other = new AppDbContext(options);
            var owner = Task(other, null, session, days: 0);
            owner.Status = AgentTaskStatus.Queued;
            owner.CompletedAt = null;
            owner.WorktreeBasePreviewJson = $$$"""{"decision":{"SourceTaskId":"{{{root.Id}}}"}}""";
            await other.SaveChangesAsync();
        });
        await using var deleting = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>(options).AddInterceptors(write).Options);

        var report = await Service(deleting, DeleteSettings()).RunTaskDeletePassAsync(default);

        write.Ran.ShouldBeTrue();
        report.DeletedTrees.ShouldBe(0);
        report.Kept.ShouldHaveSingleItem().Reason.ShouldContain("WorktreeBasePreviewJson");
        (await db.AgentTasks.AnyAsync(t => t.Id == root.Id)).ShouldBeTrue();
        (await db.TaskRetentionMarks.AnyAsync()).ShouldBeTrue();
    }

    /// <summary>
    /// The short check inside the locks reads only references written since the wide check's snapshot, by xmin. A writer whose
    /// transaction began, and wrote its reference, before that snapshot and commits after it is still in progress at the snapshot, so
    /// its xid (and the subtransaction id of a write under a savepoint, assigned after the top xid) is at or above the snapshot's
    /// xmin: the short check finds it although the wide check could not see it.
    /// </summary>
    [Test]
    [Arguments("top")]
    [Arguments("savepoint")]
    public async Task C2896_A_reference_written_before_the_snapshot_and_committed_after_it_is_found(string write)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var session = Session(db);
        var root = Task(db, null, session);
        await db.SaveChangesAsync();
        await Mark(db);

        await using var writer = new AppDbContext(options);
        writer.Database.AutoSavepointsEnabled = false;
        await using var open = await writer.Database.BeginTransactionAsync();
        var topXid = await writer.Database.SqlQueryRaw<long>("""SELECT pg_current_xact_id()::text::bigint AS "Value" """).SingleAsync();
        if (write == "savepoint")
            await open.CreateSavepointAsync("reference");
        var owner = Task(writer, null, session, days: 0);
        owner.Status = AgentTaskStatus.Queued;
        owner.CompletedAt = null;
        owner.WorktreeBasePreviewJson = $$$"""{"decision":{"SourceTaskId":"{{{root.Id}}}"}}""";
        await writer.SaveChangesAsync();
        var rowXid = await writer.Database.SqlQuery<long>(
            $"""SELECT xmin::text::bigint AS "Value" FROM "AgentTasks" WHERE "Id" = {owner.Id}""").SingleAsync();
        if (write == "savepoint")
        {
            rowXid.ShouldBeGreaterThan(topXid % (1L << 32), "the row carries the subtransaction's id");
            await open.ReleaseSavepointAsync("reference");
        }
        else
            rowXid.ShouldBe(topXid % (1L << 32));
        // Other writers commit after it, so the open xid is below the newest one when the wide check takes its snapshot.
        for (var other = 0; other < 3; other++)
        {
            Task(db, null, session, days: 0);
            await db.SaveChangesAsync();
        }
        // The wide check reads before the transaction and cannot see the open write; it commits as the transaction begins.
        var commit = new OnTransactionStart(() => open.CommitAsync());
        await using var deleting = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>(options).AddInterceptors(commit).Options);

        var report = await Service(deleting, DeleteSettings()).RunTaskDeletePassAsync(default);

        commit.Ran.ShouldBeTrue();
        report.DeletedTrees.ShouldBe(0);
        report.Kept.ShouldHaveSingleItem().Reason.ShouldContain("WorktreeBasePreviewJson");
        (await db.AgentTasks.AnyAsync(t => t.Id == root.Id)).ShouldBeTrue();
        (await db.TaskRetentionMarks.AnyAsync()).ShouldBeTrue();
    }

    [Test]
    public async Task C2896_Trees_past_the_transaction_byte_limit_go_in_later_transactions()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var session = Session(db);
        for (var i = 0; i < 3; i++)
            Event(db, Task(db, null, session));
        await db.SaveChangesAsync();
        await Mark(db);
        var settings = DeleteSettings();
        settings.TaskRetentionMaxBatchBytes = 1;

        var report = await Service(db, settings).RunTaskDeletePassAsync(default);

        report.Batches.ShouldBe(3, "one tree per transaction: the first tree always fits");
        report.DeletedTrees.ShouldBe(3);
        report.Kept.ShouldBeEmpty();
        (await db.AgentTasks.CountAsync()).ShouldBe(0);
    }

    [Test]
    public async Task C2896_A_writer_holding_a_member_row_makes_the_delete_give_way()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var root = Task(db, null, Session(db));
        await db.SaveChangesAsync();
        await Mark(db);

        await using var writer = new AppDbContext(options);
        await using var held = await writer.Database.BeginTransactionAsync();
        await writer.Database.ExecuteSqlInterpolatedAsync($"""SELECT 1 FROM "AgentTasks" WHERE "Id" = {root.Id} FOR UPDATE""");
        var settings = DeleteSettings();
        settings.TaskRetentionLockTimeoutMilliseconds = 100;
        var clock = Stopwatch.StartNew();
        var report = await Service(db, settings).RunTaskDeletePassAsync(default);
        clock.Stop();
        await held.RollbackAsync();

        report.GaveWay.ShouldBe(1);
        report.GaveWayRoots.ShouldBe([root.Id]);
        report.DeletedTrees.ShouldBe(0);
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(5), "the deleter waits about the lock timeout, not the transaction limit");
        (await db.AgentTasks.AnyAsync()).ShouldBeTrue();
        (await db.TaskRetentionMarks.AnyAsync()).ShouldBeTrue("the next sweep tries again");
    }

    [Test]
    public async Task C2896_A_tree_over_the_row_limit_stays_and_is_reported()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var root = Task(db, null, Session(db));
        Event(db, root);
        Event(db, root);
        await db.SaveChangesAsync();
        await Mark(db);
        var settings = DeleteSettings();
        settings.TaskRetentionMaxTreeRows = 2;

        var report = await Service(db, settings).RunTaskDeletePassAsync(default);

        report.DeletedTrees.ShouldBe(0);
        report.Kept.Select(k => k.Reason).ShouldBe([TaskRetentionRefusal.OverLimit]);
        (await db.AgentTasks.AnyAsync()).ShouldBeTrue();
        (await db.TaskRetentionMarks.AnyAsync()).ShouldBeTrue();
    }

    [Test]
    [Arguments("mode")]
    [Arguments("window")]
    public async Task C2896_Turning_the_mode_off_or_the_window_to_zero_stops_the_deletes(string change)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        Task(db, null, Session(db));
        await db.SaveChangesAsync();
        await Mark(db);
        var later = DeleteSettings();
        if (change == "mode")
            later.TaskRetentionMode = TaskRetentionMode.Off;
        else
            later.TaskRetentionDays = 0;

        var report = await Service(db, new SwitchingOptions(DeleteSettings(), later)).RunTaskDeletePassAsync(default);

        report.StoppedByMode.ShouldBeTrue();
        report.Batches.ShouldBe(0);
        (await db.AgentTasks.AnyAsync()).ShouldBeTrue();
    }

    [Test]
    public async Task C2896_An_archive_that_reads_back_different_deletes_nothing_and_drops_the_mark()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var root = Task(db, null, Session(db));
        Event(db, root);
        await db.SaveChangesAsync();
        await Mark(db);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE FUNCTION archive_tamper() RETURNS trigger LANGUAGE plpgsql AS $f$ BEGIN NEW."Manifest" := jsonb_build_object(); RETURN NEW; END $f$;
            CREATE TRIGGER archive_tamper BEFORE INSERT ON "TaskRetentionArchives" FOR EACH ROW EXECUTE FUNCTION archive_tamper();
            """);

        var report = await Delete(db);

        report.DeletedTrees.ShouldBe(0);
        report.Refusals.ShouldHaveSingleItem().Status.ShouldBe(TaskRetentionBatchStatus.Mismatch);
        (await db.AgentTasks.AnyAsync()).ShouldBeTrue();
        (await db.AgentTaskEvents.AnyAsync()).ShouldBeTrue();
        (await db.TaskRetentionArchives.AnyAsync()).ShouldBeFalse();
        (await db.TaskRetentionMarks.AnyAsync()).ShouldBeFalse("a mismatch removes the mark; the next mark pass starts a new wait");
    }

    /// <summary>
    /// The batch size comes from this measurement: ten trees of five tasks with 30 events each (50 tasks, 1500 events) beside 50000
    /// recent tasks with JSON references, deleted in one transaction. A writer touching the batch waits at most the locked time:
    /// about 0.4 s on an idle machine, up to 2.4 s measured under load (the S3b review's busy host, 1.0 to 2.4 s).
    /// </summary>
    /// <summary>
    /// Also takes the place of the old pass's 20,000-note measurement (CARD-2892): every tree carries a finished caller note and
    /// its queue row, and the transaction holds no table lock that blocks a writer, only row locks.
    /// </summary>
    [Test]
    public async Task C2896_Fifty_tasks_with_their_events_go_in_one_transaction_well_inside_its_limit()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var session = Session(db);
        var template = Task(db, null, session, days: 1);
        for (var tree = 0; tree < 10; tree++)
        {
            var root = Task(db, null, session);
            var members = new List<AgentTask> { root };
            for (var i = 0; i < 4; i++)
                members.Add(Task(db, members[^1], session));
            foreach (var member in members)
                for (var e = 0; e < 30; e++)
                    Event(db, member, $"event {e} of a finished task with a body of ordinary length for a progress line");
            FinishedNote(db, root, session);
        }
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "AgentTasks"
            SELECT r.*
            FROM "AgentTasks" t
            CROSS JOIN (SELECT gen_random_uuid() AS id, n FROM generate_series(1, 50000) AS n) g
            CROSS JOIN LATERAL jsonb_populate_record(t, jsonb_build_object('Id', g.id, 'RootTaskId', g.id,
                'WorktreeBranch', 'feat/b-' || g.n, 'WorktreePath', 'C:/w/' || g.n,
                'WorktreeBasePreviewJson', jsonb_build_object('decision', jsonb_build_object('SourceTaskId', gen_random_uuid())))) r
            WHERE t."Id" = {template.Id}
            """);
        await db.Database.ExecuteSqlRawAsync("""ANALYZE""");

        var marking = Stopwatch.StartNew();
        (await Mark(db)).NewMarks.ShouldBe(10);
        marking.Stop();
        var locks = new StrongLocksAtCommit();
        await using var deleting = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>(options).AddInterceptors(locks).Options);
        var report = await Delete(deleting);
        Console.WriteLine($"C2896 delete: 50 tasks, 1510 events, 10 notes, {report.Rows} rows, {report.ArchiveBytes} archived bytes; " +
            $"mark pass {marking.ElapsedMilliseconds} ms; delete transaction(s) {string.Join(", ", report.BatchMilliseconds)} ms " +
            $"(wide check before the locks {string.Join(", ", report.CheckMilliseconds)} ms, locks held {string.Join(", ", report.LockedMilliseconds)} ms); " +
            $"pass {report.ElapsedMilliseconds} ms");

        report.Batches.ShouldBe(1);
        report.DeletedTrees.ShouldBe(10);
        report.DeletedTasks.ShouldBe(50);
        (await db.AgentTaskEvents.AnyAsync()).ShouldBeFalse();
        (await db.AgentTaskLandNotifications.AnyAsync()).ShouldBeFalse();
        (await db.SessionQueuedMessages.AnyAsync()).ShouldBeFalse();
        locks.Count.ShouldBe(0, "a delete transaction takes row locks only, no table lock that blocks a writer");
        report.BatchMilliseconds.Single().ShouldBeLessThan(5_000, "half the default 10 s transaction limit");
        report.LockedMilliseconds.Single().ShouldBeLessThan(report.BatchMilliseconds.Single());
    }

    private static RetentionSettings MarkSettings() =>
        new() { TaskRetentionDays = 90, TaskRetentionMode = TaskRetentionMode.Mark, TaskRetentionGraceDays = 0 };

    private static RetentionSettings DeleteSettings() =>
        new() { TaskRetentionDays = 90, TaskRetentionMode = TaskRetentionMode.Delete, TaskRetentionGraceDays = 0 };

    private static Task<TaskRetentionMarkReport> Mark(AppDbContext db) => Service(db, MarkSettings()).RunTaskMarkPassAsync(default);

    private static Task<TaskRetentionDeleteReport> Delete(AppDbContext db) => Service(db, DeleteSettings()).RunTaskDeletePassAsync(default);

    private static DataRetentionService Service(AppDbContext db, RetentionSettings settings) => Service(db, Options.Create(settings));

    private static DataRetentionService Service(AppDbContext db, IOptions<RetentionSettings> settings) =>
        Service(db, settings, NullLogger<DataRetentionService>.Instance);

    private static DataRetentionService Service(AppDbContext db, IOptions<RetentionSettings> settings, ILogger<DataRetentionService> logger)
    {
        var work = new EfUnitOfWork(db);
        var audit = Options.Create(new AuditSettings());
        return new DataRetentionService(new DataRetentionStore(db, work), work, settings, audit, new FakeTimeProvider(Now),
            logger, new AuditService(new AuditStore(db), work, new EfSetBasedWriter(db), audit));
    }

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

    private static AgentTask Task(AppDbContext db, AgentTask? parent, Guid session, int days = 200)
    {
        var at = Now.AddDays(-days);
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

    private static Guid Event(AppDbContext db, AgentTask task, string? detail = null)
    {
        var id = Guid.NewGuid();
        db.AgentTaskEvents.Add(new AgentTaskEvent
        {
            Id = id, AgentTaskId = task.Id, Type = AgentTaskEventType.Replied, At = task.CreatedAt.AddSeconds(db.AgentTaskEvents.Local.Count),
            Detail = detail ?? "progress",
        });
        return id;
    }

    private static void FinishedNote(AppDbContext db, AgentTask task, Guid session, Guid? sourceEvent = null)
    {
        var at = task.CreatedAt;
        var note = new AgentTaskLandNotification
        {
            Id = Guid.NewGuid(), TaskId = task.Id, SourceEventId = sourceEvent ?? Guid.NewGuid(), Kind = LandNotificationKind.TaskCompletion,
            State = LandNotificationState.Confirmed, Body = "report", ContentDigest = DelegationNoteDigest.Compute("report"),
            ReplyTo = AgentTaskReplyTo.Session, ParentSessionId = session, CreatedAt = at, NextAttemptAt = at,
            ConfirmedAt = at, ConfirmingPromptSequence = 21, QueueMessageId = Guid.NewGuid(),
        };
        if (sourceEvent is null)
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
    }

    private sealed class OnTransactionStart(Func<Task> change) : DbTransactionInterceptor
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

    /// <summary>Counts, at the first commit, the table locks this session holds in a mode that blocks a writer's row changes.</summary>
    private sealed class StrongLocksAtCommit : DbTransactionInterceptor
    {
        public int? Count { get; private set; }

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (Count is null)
            {
                await using var command = transaction.Connection!.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = """
                    SELECT count(*)::int FROM pg_locks WHERE pid = pg_backend_pid() AND locktype = 'relation'
                    AND mode IN ('ShareLock', 'ShareRowExclusiveLock', 'ExclusiveLock', 'AccessExclusiveLock')
                    """;
                Count = (int)(await command.ExecuteScalarAsync(cancellationToken))!;
            }
            return result;
        }
    }

    /// <summary>The first value for the first <c>reads</c> reads (the constructor's included), the second after that.</summary>
    private sealed class SwitchingAfter(RetentionSettings first, RetentionSettings later, int reads) : IOptions<RetentionSettings>
    {
        private int count;
        public RetentionSettings Value => count++ < reads ? first : later;
    }

    /// <summary>The service copies the first value when it is built; every later read sees the second, as a live override would.</summary>
    private sealed class SwitchingOptions(RetentionSettings first, RetentionSettings later) : IOptions<RetentionSettings>
    {
        private int reads;
        public RetentionSettings Value => reads++ == 0 ? first : later;
    }
}
