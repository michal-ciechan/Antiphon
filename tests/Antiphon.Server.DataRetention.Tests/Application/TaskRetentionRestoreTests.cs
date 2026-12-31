using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2896 S4. Restore: a deleted tree comes back from its archive with every row as it was (to_jsonb equal per table, cascaded
/// and set-null rows included), parents first and with its original ids; a set-null value goes back only where the column is still
/// null; a dry run changes nothing; an archive is not used twice without a word; existing ids, a newer migration, a damaged archive
/// are refused; rows naming a row that went away since are left out or cleared as the database would, the tree's tasks excepted; a
/// value that no longer fits its column is refused without the value; a column added since gets its default and one dropped since is listed; a restored tree
/// waits a whole window before the mark pass marks it again. The archives' own retention deletes in mode Delete only.
/// </summary>
[Category("Integration")]
public sealed class TaskRetentionRestoreTests
{
    private static readonly DateTime Now = new(2026, 12, 31, 12, 0, 0, DateTimeKind.Utc);

    private sealed record Tree(Guid Session, AgentTask Root, AgentTask Child, Guid Diagnosis, Guid Other);

    [Test]
    public async Task C2896_A_restored_tree_is_every_row_it_was()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var tree = await SeedAsync(db);
        var before = await SnapshotAsync(db, tree);
        await DeleteAsync(db, tree);
        (await db.AgentTasks.AnyAsync(t => t.RootTaskId == tree.Root.Id)).ShouldBeFalse();

        var clock = new FakeTimeProvider(Now.AddDays(1));
        var result = await Service(db, Settings(TaskRetentionMode.Delete), clock)
            .RestoreTaskTreeAsync(tree.Root.Id, null, dryRun: false, again: false, "mc", default);

        result.Status.ShouldBe(TaskRetentionRestoreStatus.Restored, result.Detail);
        result.DroppedColumns.ShouldBeEmpty();
        result.Steps.Single(s => s.Table == "AgentTasks").Restored.ShouldBe(2);
        result.Steps.Single(s => s.Kind == "set-back").Restored.ShouldBe(1);
        db.ChangeTracker.Clear();
        var after = await SnapshotAsync(db, tree);
        foreach (var (table, rows) in before)
            after[table].ShouldBe(rows, $"{table} must come back exactly as it was");
        (await db.TaskRetentionMarks.AnyAsync()).ShouldBeFalse("the mark does not come back");
        var archive = await db.TaskRetentionArchives.AsNoTracking().SingleAsync();
        archive.RestoredAt.ShouldBe(Now.AddDays(1));
        archive.RestoredBy.ShouldBe("mc");
        result.ArchiveId.ShouldBe(archive.Id);
    }

    [Test]
    public async Task C2896_A_dry_run_says_what_would_come_back_and_changes_nothing()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var tree = await SeedAsync(db);
        await DeleteAsync(db, tree);

        var result = await Restore(db, tree, dryRun: true);

        result.Status.ShouldBe(TaskRetentionRestoreStatus.WouldRestore, result.Detail);
        result.DryRun.ShouldBeTrue();
        result.Steps.Single(s => s.Table == "AgentTasks").Restored.ShouldBe(2);
        result.Steps.Single(s => s.Table == "AgentTaskEvents").Restored.ShouldBe(3);
        result.Steps.Single(s => s.Kind == "set-back").Restored.ShouldBe(1);
        (await db.AgentTasks.AnyAsync(t => t.RootTaskId == tree.Root.Id)).ShouldBeFalse();
        (await db.Diagnoses.AsNoTracking().SingleAsync()).DiagnoseTaskId.ShouldBeNull();
        (await db.TaskRetentionArchives.AsNoTracking().SingleAsync()).RestoredAt.ShouldBeNull();
    }

    [Test]
    public async Task C2896_An_archive_is_not_used_twice_without_a_word_and_existing_ids_refuse_it()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var tree = await SeedAsync(db);
        await DeleteAsync(db, tree);
        (await Restore(db, tree)).Status.ShouldBe(TaskRetentionRestoreStatus.Restored);

        var twice = await Restore(db, tree);
        twice.Status.ShouldBe(TaskRetentionRestoreStatus.AlreadyRestored);
        twice.Detail.ShouldContain("by mc");
        var again = await Restore(db, tree, again: true);
        again.Status.ShouldBe(TaskRetentionRestoreStatus.IdsExist);
        again.Detail.ShouldContain("AgentTasks: 2");
        (await db.AgentTasks.CountAsync(t => t.RootTaskId == tree.Root.Id)).ShouldBe(2);
    }

    [Test]
    public async Task C2896_One_existing_id_refuses_the_whole_restore()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var tree = await SeedAsync(db);
        await DeleteAsync(db, tree);
        // Someone wrote a row with an archived id since the delete.
        db.AgentTasks.Add(new AgentTask
        {
            Id = tree.Child.Id, RootTaskId = tree.Child.Id, Title = "new", Goal = "g", WorkingDirectory = ".", ParentSessionId = tree.Session,
            Status = AgentTaskStatus.Queued, ReplyTo = AgentTaskReplyTo.Session, CreatedAt = Now,
        });
        await db.SaveChangesAsync();

        var result = await Restore(db, tree);

        result.Status.ShouldBe(TaskRetentionRestoreStatus.IdsExist);
        (await db.AgentTasks.AnyAsync(t => t.Id == tree.Root.Id)).ShouldBeFalse("nothing comes back when one id exists");
        (await db.AgentTaskEvents.AnyAsync()).ShouldBeFalse();
        (await db.TaskRetentionArchives.AsNoTracking().SingleAsync()).RestoredAt.ShouldBeNull();
    }

    [Test]
    public async Task C2896_An_archive_from_a_newer_migration_is_refused()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var tree = await SeedAsync(db);
        await DeleteAsync(db, tree);
        await db.TaskRetentionArchives.ExecuteUpdateAsync(s => s.SetProperty(a => a.MigrationId, "99991231000000_FromTheFuture"));

        var result = await Restore(db, tree);

        result.Status.ShouldBe(TaskRetentionRestoreStatus.NewerMigration);
        result.Detail.ShouldContain("99991231000000_FromTheFuture");
        (await db.AgentTasks.AnyAsync(t => t.RootTaskId == tree.Root.Id)).ShouldBeFalse();
    }

    [Test]
    public async Task C2896_A_damaged_archive_is_refused()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var tree = await SeedAsync(db);
        await DeleteAsync(db, tree);
        await db.Database.ExecuteSqlRawAsync(
            """UPDATE "TaskRetentionArchives" SET "Manifest" = jsonb_set("Manifest", '{{AgentTasks,Rows}}', '9'::jsonb)""");

        var result = await Restore(db, tree);

        result.Status.ShouldBe(TaskRetentionRestoreStatus.Mismatch);
        result.Detail.ShouldContain("AgentTasks");
        (await db.AgentTasks.AnyAsync(t => t.RootTaskId == tree.Root.Id)).ShouldBeFalse();
    }

    [Test]
    public async Task C2896_Rows_naming_a_row_that_is_gone_are_left_out_or_cleared_as_the_database_would()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var tree = await SeedAsync(db);
        await DeleteAsync(db, tree);
        await db.Diagnoses.ExecuteDeleteAsync();
        await db.AgentTasks.Where(t => t.Id == tree.Other).ExecuteDeleteAsync();
        await db.AgentSessions.ExecuteDeleteAsync();

        var dryRun = await Restore(db, tree, dryRun: true);
        var result = await Restore(db, tree);

        result.Status.ShouldBe(TaskRetentionRestoreStatus.Restored, result.Detail);
        dryRun.Adjustments.ShouldBe(result.Adjustments, "the dry run lists the same");
        result.Adjustments.ShouldNotBeEmpty();
        result.Adjustments.ShouldAllBe(a => a.Rows > 0 && (a.Action == "left-out" || a.Action == "cleared") && a.Constraint.StartsWith("FK_"));
        foreach (var step in result.Steps.Where(s => s.Kind == "insert"))
            step.Kept.ShouldBe(result.Adjustments.Where(a => a.Table == step.Table && a.Action == "left-out").Sum(a => a.Rows), step.Table);
        (await db.AgentTasks.CountAsync()).ShouldBe(2, "the tree's tasks are back");
        (await db.TaskRetentionArchives.SingleAsync()).Rows.ShouldBeGreaterThan(result.Steps.Sum(s => s.Kind == "insert" ? s.Restored : 0),
            "the archive still holds the rows left out");
    }

    [Test]
    public async Task C2896_A_whole_sweep_between_delete_and_restore_leaves_the_tree_restorable()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var caller = Session(db);
        var delegateSession = Session(db, SessionStatus.Stopped);
        var root = Task(db, null, caller);
        root.AgentSessionId = delegateSession;
        Event(db, root);
        db.AgentTaskDecisionQuestions.Add(new AgentTaskDecisionQuestion
        {
            Id = Guid.NewGuid(), AgentTaskId = root.Id, Attempt = 1, AgentSessionId = delegateSession, RequestId = Guid.NewGuid(),
            CanonicalPayloadJson = "{}", PayloadHash = "h", Disposition = InternalDecisionDisposition.Continue, Reason = "r",
            CreatedAt = root.CreatedAt,
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        (await Service(db, Settings(TaskRetentionMode.Mark), new FakeTimeProvider(Now)).RunTaskMarkPassAsync(default)).NewMarks.ShouldBe(1);
        (await Service(db, Settings(TaskRetentionMode.Delete), new FakeTimeProvider(Now)).RunTaskDeletePassAsync(default)).DeletedTrees.ShouldBe(1);

        // Six hours later the whole sweep runs: no task names the delegate's ended session any more, so the session pass removes it.
        await Service(db, Settings(TaskRetentionMode.Delete), new FakeTimeProvider(Now.AddHours(6))).RunOnceAsync(default);
        (await db.AgentSessions.AnyAsync(s => s.Id == delegateSession)).ShouldBeFalse();

        var dryRun = await Service(db, Settings(TaskRetentionMode.Delete), new FakeTimeProvider(Now.AddHours(7)))
            .RestoreTaskTreeAsync(root.Id, null, true, false, "mc", default);
        dryRun.Status.ShouldBe(TaskRetentionRestoreStatus.WouldRestore, dryRun.Detail);
        dryRun.Adjustments.ShouldContain(a => a.Table == "AgentTaskDecisionQuestions" && a.Action == "left-out" && a.Rows == 1
            && a.Constraint == "FK_AgentTaskDecisionQuestions_AgentSessions_AgentSessionId");
        var result = await Service(db, Settings(TaskRetentionMode.Delete), new FakeTimeProvider(Now.AddHours(7)))
            .RestoreTaskTreeAsync(root.Id, null, false, false, "mc", default);
        result.Status.ShouldBe(TaskRetentionRestoreStatus.Restored, result.Detail);
        result.Adjustments.ShouldBe(dryRun.Adjustments);
        (await db.AgentTasks.AnyAsync(t => t.Id == root.Id)).ShouldBeTrue();
        (await db.AgentTaskEvents.CountAsync(e => e.AgentTaskId == root.Id)).ShouldBe(1);
        (await db.AgentTaskDecisionQuestions.AnyAsync()).ShouldBeFalse("its session is gone; the archive keeps the question");
    }

    [Test]
    public async Task C2896_A_longer_grace_reaches_marks_that_exist()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var tree = await SeedAsync(db);
        (await Service(db, Settings(TaskRetentionMode.Mark), new FakeTimeProvider(Now)).RunTaskMarkPassAsync(default)).NewMarks.ShouldBe(1);
        var longer = Settings(TaskRetentionMode.Delete);
        longer.TaskRetentionGraceDays = 30;

        var markSettings = Settings(TaskRetentionMode.Mark);
        markSettings.TaskRetentionGraceDays = 30;
        var marks = await Service(db, markSettings, new FakeTimeProvider(Now.AddDays(1))).RunTaskMarkPassAsync(default);
        var early = await Service(db, longer, new FakeTimeProvider(Now.AddDays(29))).RunTaskDeletePassAsync(default);
        var due = await Service(db, longer, new FakeTimeProvider(Now.AddDays(30))).RunTaskDeletePassAsync(default);

        marks.DueMarks.ShouldBe(0, "30 days from the mark have not passed");
        (early.DueMarks, early.DeletedTrees).ShouldBe((0, 0));
        (due.DueMarks, due.DeletedTrees).ShouldBe((1, 1));
        (await db.AgentTasks.AnyAsync(t => t.RootTaskId == tree.Root.Id)).ShouldBeFalse();
    }

    [Test]
    public async Task C2896_An_archive_stays_while_its_restore_protects_the_tree()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var recent = Archive(db, Now.AddDays(-400), Now.AddDays(-40));
        var old = Archive(db, Now.AddDays(-400), Now.AddDays(-100));
        await db.SaveChangesAsync();
        var settings = Settings(TaskRetentionMode.Delete);
        settings.TaskRetentionArchiveDays = 30; // shorter than the 90-day window a restore protects the tree for

        var report = await Service(db, settings, new FakeTimeProvider(Now)).RunTaskArchivePassAsync(null, default);

        (report.Expired, report.Deleted).ShouldBe((1, 1));
        report.Archives.Select(a => a.Id).ShouldBe([old]);
        (await db.TaskRetentionArchives.Select(a => a.Id).ToListAsync()).ShouldBe([recent]);
    }

    [Test]
    public async Task C2896_An_archive_that_cannot_be_read_is_a_mismatch()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var tree = await SeedAsync(db);
        await DeleteAsync(db, tree);
        await db.Database.ExecuteSqlRawAsync("""UPDATE "TaskRetentionArchives" SET "Payload" = '\x0001'::bytea""");

        var result = await Restore(db, tree);

        result.Status.ShouldBe(TaskRetentionRestoreStatus.Mismatch);
        result.Detail.ShouldNotBeNull().ShouldContain("cannot be read");
    }

    [Test]
    public async Task C2896_A_value_that_no_longer_fits_its_column_is_refused_without_the_value()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var tree = await SeedAsync(db);
        await DeleteAsync(db, tree);
        await db.Database.ExecuteSqlRawAsync("""ALTER TABLE "AgentTaskEvents" ALTER COLUMN "Detail" TYPE integer USING NULL""");
        var logger = new ListLogger<DataRetentionService>();

        var result = await Service(db, Settings(TaskRetentionMode.Delete), new FakeTimeProvider(Now.AddDays(1)), logger)
            .RestoreTaskTreeAsync(tree.Root.Id, null, false, false, "mc", default);

        result.Status.ShouldBe(TaskRetentionRestoreStatus.IncompatibleColumn);
        result.Detail.ShouldNotBeNull().ShouldContain("AgentTaskEvents");
        result.Detail.ShouldNotContain("progress");
        logger.Entries.ShouldNotBeEmpty();
        logger.Entries.ShouldAllBe(e => !e.Message.Contains("progress") && !e.Message.Contains("report"));
        (await db.AgentTasks.AnyAsync(t => t.RootTaskId == tree.Root.Id)).ShouldBeFalse();
    }

    [Test]
    public async Task C2896_A_set_null_value_goes_back_only_where_the_column_is_still_null()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var tree = await SeedAsync(db);
        await DeleteAsync(db, tree);
        // Written since the delete: the newer value wins.
        await db.Diagnoses.ExecuteUpdateAsync(s => s.SetProperty(d => d.DiagnoseTaskId, tree.Other));

        var result = await Restore(db, tree);

        result.Status.ShouldBe(TaskRetentionRestoreStatus.Restored, result.Detail);
        var setBack = result.Steps.Single(s => s.Kind == "set-back");
        (setBack.Restored, setBack.Kept).ShouldBe((0, 1));
        (await db.Diagnoses.AsNoTracking().SingleAsync()).DiagnoseTaskId.ShouldBe(tree.Other);
    }

    [Test]
    public async Task C2896_A_column_added_since_gets_its_default_and_one_dropped_since_is_listed()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var tree = await SeedAsync(db);
        await DeleteAsync(db, tree);
        await db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE "AgentTaskEvents" ADD COLUMN "AddedSince" text NOT NULL DEFAULT 'filled';
            ALTER TABLE "AgentTaskEvents" DROP COLUMN "Detail";
            """);

        var result = await Restore(db, tree);

        result.Status.ShouldBe(TaskRetentionRestoreStatus.Restored, result.Detail);
        result.DroppedColumns.ShouldBe(["AgentTaskEvents.Detail"]);
        result.AddedColumns.ShouldBe(["AgentTaskEvents.AddedSince"]);
        (await db.Database.SqlQueryRaw<string>("""SELECT DISTINCT "AddedSince" AS "Value" FROM "AgentTaskEvents" """).ToListAsync())
            .ShouldBe(["filled"]);
        (await db.Database.SqlQueryRaw<int>("""SELECT count(*)::int AS "Value" FROM "AgentTaskEvents" """).SingleAsync()).ShouldBe(3);
    }

    [Test]
    public async Task C2896_A_restored_tree_waits_a_whole_window_before_it_is_marked_again()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var tree = await SeedAsync(db);
        await DeleteAsync(db, tree);
        var restoredAt = Now.AddDays(1);
        (await Service(db, Settings(TaskRetentionMode.Delete), new FakeTimeProvider(restoredAt))
            .RestoreTaskTreeAsync(tree.Root.Id, null, false, false, "mc", default)).Status.ShouldBe(TaskRetentionRestoreStatus.Restored);

        var next = await Service(db, Settings(TaskRetentionMode.Mark), new FakeTimeProvider(restoredAt.AddDays(89))).RunTaskMarkPassAsync(default);
        next.Reasons.ShouldContain(r => r.Reason == DataRetentionService.TaskRetentionRestored);
        (await db.TaskRetentionMarks.AnyAsync(m => m.RootTaskId == tree.Root.Id)).ShouldBeFalse();

        var later = await Service(db, Settings(TaskRetentionMode.Mark), new FakeTimeProvider(restoredAt.AddDays(91))).RunTaskMarkPassAsync(default);
        later.Reasons.ShouldNotContain(r => r.Reason == DataRetentionService.TaskRetentionRestored);
        (await db.TaskRetentionMarks.AnyAsync(m => m.RootTaskId == tree.Root.Id))
            .ShouldBeTrue("a whole window (90 days) after the restore it may be marked again, and then waits the grace");
    }

    [Test]
    [Arguments("Off")]
    [Arguments("DryRun")]
    [Arguments("Mark")]
    [Arguments("Delete")]
    public async Task C2896_Archives_past_their_days_go_in_mode_Delete_only(string mode)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var old = Archive(db, Now.AddDays(-400), restoredAt: null);
        var restored = Archive(db, Now.AddDays(-400), restoredAt: Now.AddDays(-10));
        var young = Archive(db, Now.AddDays(-30), restoredAt: null);
        await db.SaveChangesAsync();

        var report = await Service(db, Settings(Enum.Parse<TaskRetentionMode>(mode)), new FakeTimeProvider(Now)).RunTaskArchivePassAsync(null, default);

        var left = await db.TaskRetentionArchives.Select(a => a.Id).ToListAsync();
        if (mode == "Off")
        {
            report.SkipReason.ShouldNotBeNull();
            left.Count.ShouldBe(3);
            return;
        }
        report.Expired.ShouldBe(1, "a restored archive counts its days from the restore");
        report.Archives.ShouldHaveSingleItem().Id.ShouldBe(old);
        report.Deleted.ShouldBe(mode == "Delete" ? 1 : 0);
        report.CountedOnly.ShouldBe(mode != "Delete");
        left.ShouldBe(mode == "Delete" ? [restored, young] : [old, restored, young], ignoreOrder: true);
    }

    [Test]
    public async Task C2896_The_operator_archive_run_is_a_dry_run_unless_executed_and_refused_while_Off()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var old = Archive(db, Now.AddDays(-400), restoredAt: null);
        await db.SaveChangesAsync();
        var clock = new FakeTimeProvider(Now);

        (await Service(db, Settings(TaskRetentionMode.Off), clock).RunTaskArchivePassAsync(true, default)).SkipReason.ShouldNotBeNull();
        var dry = await Service(db, Settings(TaskRetentionMode.Mark), clock).RunTaskArchivePassAsync(false, default);
        (dry.Expired, dry.Deleted, dry.CountedOnly).ShouldBe((1, 0, true));
        (await db.TaskRetentionArchives.AnyAsync()).ShouldBeTrue();
        var executed = await Service(db, Settings(TaskRetentionMode.Mark), clock).RunTaskArchivePassAsync(true, default);
        (executed.Expired, executed.Deleted).ShouldBe((1, 1));
        (await db.TaskRetentionArchives.AnyAsync(a => a.Id == old)).ShouldBeFalse();
    }

    [Test]
    public async Task C2896_The_list_shows_archives_newest_first_without_their_rows()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var tree = await SeedAsync(db);
        await DeleteAsync(db, tree);
        var older = Archive(db, Now.AddDays(-5), restoredAt: null);
        await db.SaveChangesAsync();

        var list = await Service(db, Settings(TaskRetentionMode.Mark), new FakeTimeProvider(Now)).ListTaskArchivesAsync(null, 10, default);
        list.Count.ShouldBe(2);
        list[1].Id.ShouldBe(older);
        list[0].RootTaskId.ShouldBe(tree.Root.Id);
        list[0].Members.ShouldBe(2);
        list[0].PayloadBytes.ShouldBeGreaterThan(0);
        (await Service(db, Settings(TaskRetentionMode.Mark), new FakeTimeProvider(Now)).ListTaskArchivesAsync(tree.Root.Id, 10, default))
            .ShouldHaveSingleItem().RootTaskId.ShouldBe(tree.Root.Id);
    }

    private static async Task<Tree> SeedAsync(AppDbContext db)
    {
        var session = Session(db);
        var root = Task(db, null, session);
        var child = Task(db, root, session);
        Event(db, root);
        Event(db, child);
        FinishedNote(db, child, session);
        var other = Task(db, null, session, days: 1);
        var diagnosis = Guid.NewGuid();
        db.Diagnoses.Add(new DiagnosisRecord
        {
            Id = diagnosis, Kind = DiagnosisKind.Title, TaskId = other.Id, DiagnoseTaskId = child.Id,
            Outcome = DiagnosisOutcome.Applied, CreatedAt = Now,
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return new(session, root, child, diagnosis, other.Id);
    }

    private static async Task DeleteAsync(AppDbContext db, Tree tree)
    {
        (await Service(db, Settings(TaskRetentionMode.Mark), new FakeTimeProvider(Now)).RunTaskMarkPassAsync(default)).NewMarks.ShouldBe(1);
        var report = await Service(db, Settings(TaskRetentionMode.Delete), new FakeTimeProvider(Now)).RunTaskDeletePassAsync(default);
        report.DeletedTrees.ShouldBe(1);
        db.ChangeTracker.Clear();
    }

    /// <summary>Every row the tree owned or changed, as <c>to_jsonb</c> text, per table.</summary>
    private static async Task<Dictionary<string, List<string>>> SnapshotAsync(AppDbContext db, Tree tree)
    {
        var ids = new[] { tree.Root.Id, tree.Child.Id };
        async Task<List<string>> Rows(string sql) =>
            (await db.Database.SqlQueryRaw<string>(sql, new Npgsql.NpgsqlParameter("ids", ids)).ToListAsync()).Order(StringComparer.Ordinal).ToList();
        return new()
        {
            ["AgentTasks"] = await Rows("""SELECT to_jsonb(t)::text AS "Value" FROM "AgentTasks" t WHERE t."Id" = ANY(@ids)"""),
            ["AgentTaskEvents"] = await Rows("""SELECT to_jsonb(e)::text AS "Value" FROM "AgentTaskEvents" e WHERE e."AgentTaskId" = ANY(@ids)"""),
            ["AgentTaskLandNotifications"] = await Rows("""SELECT to_jsonb(n)::text AS "Value" FROM "AgentTaskLandNotifications" n WHERE n."TaskId" = ANY(@ids)"""),
            ["SessionQueuedMessages"] = await Rows("""SELECT to_jsonb(s)::text AS "Value" FROM "SessionQueuedMessages" s WHERE s."SourceTaskId" = ANY(@ids)"""),
            ["Diagnoses"] = await Rows("""SELECT to_jsonb(d)::text AS "Value" FROM "Diagnoses" d WHERE d."DiagnoseTaskId" = ANY(@ids) OR d."TaskId" = ANY(@ids)"""),
        };
    }

    private static Task<TaskRetentionRestoreResult> Restore(AppDbContext db, Tree tree, bool dryRun = false, bool again = false) =>
        Service(db, Settings(TaskRetentionMode.Delete), new FakeTimeProvider(Now.AddDays(1)))
            .RestoreTaskTreeAsync(tree.Root.Id, null, dryRun, again, "mc", default);

    private static Guid Archive(AppDbContext db, DateTime archivedAt, DateTime? restoredAt)
    {
        var id = Guid.NewGuid();
        db.TaskRetentionArchives.Add(new TaskRetentionArchive
        {
            Id = id, RootTaskId = Guid.NewGuid(), ArchivedAt = archivedAt, MigrationId = "m", ProductVersion = "p", InventoryVersion = "i",
            Members = 1, Rows = 1, Manifest = "{}", Payload = [1], RestoredAt = restoredAt, RestoredBy = restoredAt is null ? null : "mc",
        });
        return id;
    }

    private static RetentionSettings Settings(TaskRetentionMode mode) =>
        new() { TaskRetentionDays = 90, TaskRetentionMode = mode, TaskRetentionGraceDays = 0, TaskRetentionArchiveDays = 365 };

    private static DataRetentionService Service(AppDbContext db, RetentionSettings settings, TimeProvider clock) =>
        Service(db, settings, clock, NullLogger<DataRetentionService>.Instance);

    private static DataRetentionService Service(AppDbContext db, RetentionSettings settings, TimeProvider clock,
        Microsoft.Extensions.Logging.ILogger<DataRetentionService> logger)
    {
        var work = new EfUnitOfWork(db);
        var audit = Options.Create(new AuditSettings());
        return new DataRetentionService(new DataRetentionStore(db, work), work, Options.Create(settings), audit, clock,
            logger, new AuditService(new AuditStore(db), work, new EfSetBasedWriter(db), audit));
    }

    private static Guid Session(AppDbContext db, SessionStatus status = SessionStatus.Running)
    {
        var id = Guid.NewGuid();
        db.AgentSessions.Add(new AgentSession
        {
            Id = id, DefinitionName = "caller", Cwd = ".", Status = status,
            CreatedAt = Now.AddDays(-200), StartedAt = Now.AddDays(-200),
            LastSeenAt = status == SessionStatus.Running ? Now : Now.AddDays(-200),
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

    private static void Event(AppDbContext db, AgentTask task) =>
        db.AgentTaskEvents.Add(new AgentTaskEvent
        {
            Id = Guid.NewGuid(), AgentTaskId = task.Id, Type = AgentTaskEventType.Replied,
            At = task.CreatedAt.AddSeconds(db.AgentTaskEvents.Local.Count), Detail = "progress",
        });

    private static void FinishedNote(AppDbContext db, AgentTask task, Guid session)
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
    }
}
