using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2896 S2. The task retention mark pass: off by default, a dry run that only counts and gives reasons, marks that wait and
/// restart on a change, a held tree losing its mark, and the live mode and time budget stopping the writes. It never deletes.
/// </summary>
[Category("Integration")]
public sealed class TaskRetentionMarkPassTests
{
    private static readonly DateTime Now = new(2026, 12, 31, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task With_default_settings_no_task_pass_runs()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var old = Tree(db, 200);
        await db.SaveChangesAsync();

        var result = await Service(db, new RetentionSettings()).RunOnceAsync(default);

        result.Passes!.Single(p => p.Pass == "TaskMarks").Status.ShouldBe(DataRetentionPassStatus.Skipped);
        result.Passes!.Single(p => p.Pass == "TaskDeletes").Status.ShouldBe(DataRetentionPassStatus.Skipped);
        result.TaskMarks.ShouldBeNull();
        (await db.AgentTasks.AnyAsync(t => t.Id == old.Id)).ShouldBeTrue();
        (await db.TaskRetentionMarks.AnyAsync()).ShouldBeFalse();
    }

    [Test]
    public async Task A_dry_run_counts_trees_and_reasons_and_writes_nothing()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var free = Tree(db, 200);
        var followUp = Child(db, free, 200);
        followUp.FollowUpOfTaskId = free.Id;
        var subject = Tree(db, 200);
        var review = Tree(db, 1);
        review.ReviewSubjectTaskId = subject.Id;
        var live = Tree(db, 200);
        Child(db, live, 200).Status = AgentTaskStatus.Working;
        Tree(db, 10);
        await db.SaveChangesAsync();

        var result = await Service(db, Settings(TaskRetentionMode.DryRun)).RunOnceAsync(default);

        result.Passes!.Single(p => p.Pass == "TaskMarks").Status.ShouldBe(DataRetentionPassStatus.Completed);
        result.Passes!.Single(p => p.Pass == "TaskDeletes").Status.ShouldBe(DataRetentionPassStatus.Skipped);
        var report = result.TaskMarks.ShouldNotBeNull();
        report.Mode.ShouldBe(TaskRetentionMode.DryRun);
        report.OldTrees.ShouldBe(3);
        report.OldTasks.ShouldBe(5);
        report.MarkableTrees.ShouldBe(1, "a follow-up inside the same tree goes with it");
        report.MarkableTasks.ShouldBe(2);
        report.EstimatedBytes.ShouldBeGreaterThan(0);
        report.NewMarks.ShouldBe(1);
        report.Written.ShouldBe(0);
        report.Reasons.ShouldContain(new TaskRetentionReasonCount("AgentTasks.ReviewSubjectTaskId", 1, 1));
        report.Reasons.ShouldContain(new TaskRetentionReasonCount(DataRetentionService.TaskRetentionLiveMember, 1, 1));
        report.Reasons.ShouldNotContain(r => r.Reason == DataRetentionService.TaskRetentionLegacyRule);
        (await db.TaskRetentionMarks.AnyAsync()).ShouldBeFalse();
        (await db.AgentTasks.CountAsync()).ShouldBe(7);
    }

    [Test]
    public async Task A_mark_waits_its_grace_days_and_a_new_event_restarts_it()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var tree = Tree(db, 200);
        await db.SaveChangesAsync();
        var clock = new FakeTimeProvider(Now);

        var first = await Service(db, Settings(TaskRetentionMode.Mark), clock).RunTaskMarkPassAsync(default);
        first.NewMarks.ShouldBe(1);
        first.Written.ShouldBe(1);
        var mark = await db.TaskRetentionMarks.AsNoTracking().SingleAsync();
        mark.RootTaskId.ShouldBe(tree.Id);
        mark.MarkedAt.ShouldBe(Now);
        mark.DeleteAfter.ShouldBe(Now.AddDays(30));
        mark.InventoryVersion.ShouldBe(TaskReferenceInventory.Version);

        var again = await Service(db, Settings(TaskRetentionMode.Mark), clock).RunTaskMarkPassAsync(default);
        again.UnchangedMarks.ShouldBe(1);
        again.DueMarks.ShouldBe(0);
        again.Written.ShouldBe(0);

        db.AgentTaskEvents.Add(new AgentTaskEvent { Id = Guid.NewGuid(), AgentTaskId = tree.Id, Type = AgentTaskEventType.Created, At = Now });
        await db.SaveChangesAsync();
        clock.Advance(TimeSpan.FromDays(1));
        var changed = await Service(db, Settings(TaskRetentionMode.Mark), clock).RunTaskMarkPassAsync(default);
        changed.RestartedMarks.ShouldBe(1);
        var restarted = await db.TaskRetentionMarks.AsNoTracking().SingleAsync();
        restarted.MarkedAt.ShouldBe(Now.AddDays(1));
        restarted.Fingerprint.ShouldNotBe(mark.Fingerprint);

        clock.Advance(TimeSpan.FromDays(30));
        (await Service(db, Settings(TaskRetentionMode.Mark), clock).RunTaskMarkPassAsync(default)).DueMarks.ShouldBe(1);
        (await db.AgentTasks.AnyAsync(t => t.Id == tree.Id)).ShouldBeTrue("S2 never deletes");
    }

    [Test]
    public async Task A_tree_that_becomes_held_loses_its_mark()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var tree = Tree(db, 200);
        await db.SaveChangesAsync();
        (await Service(db, Settings(TaskRetentionMode.Mark)).RunTaskMarkPassAsync(default)).NewMarks.ShouldBe(1);

        Tree(db, 0).ReviewSubjectTaskId = tree.Id;
        await db.SaveChangesAsync();
        var report = await Service(db, Settings(TaskRetentionMode.Mark)).RunTaskMarkPassAsync(default);

        report.RemovedMarks.ShouldBe(1);
        report.MarkableTrees.ShouldBe(0);
        (await db.TaskRetentionMarks.AnyAsync()).ShouldBeFalse();
    }

    [Test]
    public async Task Turning_the_mode_off_stops_the_pass_before_its_next_write()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        Tree(db, 200);
        await db.SaveChangesAsync();
        var options = new SwitchingOptions(Settings(TaskRetentionMode.Mark), Settings(TaskRetentionMode.Off));

        var log = new CaptureLogger();
        var report = await Service(db, options, new FakeTimeProvider(Now), log).RunTaskMarkPassAsync(default);

        report.StoppedByMode.ShouldBeTrue();
        log.Lines.ShouldHaveSingleItem().ShouldContain("stopped by mode True");
        report.NewMarks.ShouldBe(1);
        report.Written.ShouldBe(0);
        (await db.TaskRetentionMarks.AnyAsync()).ShouldBeFalse();
    }

    [Test]
    public async Task A_spent_time_budget_stops_the_writes()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        Tree(db, 200);
        await db.SaveChangesAsync();
        var clock = new FakeTimeProvider(Now) { AutoAdvanceAmount = TimeSpan.FromMinutes(3) };
        var settings = Settings(TaskRetentionMode.Mark);
        settings.TaskRetentionSweepSeconds = 120;

        var log = new CaptureLogger();
        var report = await Service(db, Options.Create(settings), clock, log).RunTaskMarkPassAsync(default);

        report.BudgetSpent.ShouldBeTrue();
        log.Lines.ShouldHaveSingleItem().ShouldContain("budget spent True");
        report.Written.ShouldBe(0);
        (await db.TaskRetentionMarks.AnyAsync()).ShouldBeFalse();
    }

    [Test]
    public async Task C2896_Reads_slower_than_the_budget_still_write()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        Tree(db, 200);
        await db.SaveChangesAsync();
        var settings = Settings(TaskRetentionMode.Mark);
        settings.TaskRetentionSweepSeconds = 120;

        // Every reading after the first is five minutes on: the reads took longer than the whole budget.
        var report = await Service(db, Options.Create(settings), new SlowReadsClock(Now, TimeSpan.FromMinutes(5))).RunTaskMarkPassAsync(default);

        report.BudgetSpent.ShouldBeFalse();
        report.Written.ShouldBe(1);
        (await db.TaskRetentionMarks.AsNoTracking().SingleAsync()).MarkedAt.ShouldBe(Now);
    }

    [Test]
    public async Task C2896_A_new_attempt_restarts_the_mark()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var tree = Tree(db, 200);
        await db.SaveChangesAsync();
        (await Service(db, Settings(TaskRetentionMode.Mark)).RunTaskMarkPassAsync(default)).NewMarks.ShouldBe(1);

        tree.Attempt = 2;
        await db.SaveChangesAsync();

        (await Service(db, Settings(TaskRetentionMode.Mark)).RunTaskMarkPassAsync(default)).RestartedMarks.ShouldBe(1);
    }

    [Test]
    public async Task C2896_An_event_replaced_by_one_with_the_same_time_restarts_the_mark()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var tree = Tree(db, 200);
        var at = Now.AddDays(-200);
        var first = new AgentTaskEvent { Id = Guid.NewGuid(), AgentTaskId = tree.Id, Type = AgentTaskEventType.Created, At = at };
        db.AgentTaskEvents.Add(first);
        await db.SaveChangesAsync();
        (await Service(db, Settings(TaskRetentionMode.Mark)).RunTaskMarkPassAsync(default)).NewMarks.ShouldBe(1);

        db.AgentTaskEvents.Remove(first);
        db.AgentTaskEvents.Add(new AgentTaskEvent { Id = Guid.NewGuid(), AgentTaskId = tree.Id, Type = AgentTaskEventType.Created, At = at });
        await db.SaveChangesAsync();

        (await Service(db, Settings(TaskRetentionMode.Mark)).RunTaskMarkPassAsync(default)).RestartedMarks.ShouldBe(1);
    }

    [Test]
    public async Task C2896_Setting_the_window_to_zero_stops_the_pass_before_its_next_write()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        Tree(db, 200);
        await db.SaveChangesAsync();
        var off = Settings(TaskRetentionMode.Mark);
        off.TaskRetentionDays = 0;

        var report = await Service(db, new SwitchingOptions(Settings(TaskRetentionMode.Mark), off), new FakeTimeProvider(Now))
            .RunTaskMarkPassAsync(default);

        report.StoppedByMode.ShouldBeTrue();
        report.Written.ShouldBe(0);
        (await db.TaskRetentionMarks.AnyAsync()).ShouldBeFalse();
    }

    [Test]
    public async Task C2896_Tables_without_statistics_are_analyzed_before_the_reads()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        Tree(db, 200);
        await db.SaveChangesAsync();
        (await RelTuples(db, "AgentTasks")).ShouldBeLessThan(0, "a new table has no statistics");

        var report = await Service(db, Settings(TaskRetentionMode.DryRun)).RunTaskMarkPassAsync(default);

        report.AnalyzedTables.ShouldContain("AgentTasks");
        report.AnalyzedTables.ShouldContain("AgentTaskEvents");
        report.SkipReason.ShouldBeNull();
        (await RelTuples(db, "AgentTasks")).ShouldBe(1);
        (await Service(db, Settings(TaskRetentionMode.DryRun)).RunTaskMarkPassAsync(default)).AnalyzedTables.ShouldBeEmpty();
    }

    [Test]
    public async Task C2896_A_row_that_stays_and_references_an_event_of_the_tree_keeps_it()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var tree = Tree(db, 200);
        var dispatched = new AgentTaskEvent { Id = Guid.NewGuid(), AgentTaskId = tree.Id, Type = AgentTaskEventType.Created, At = Now.AddDays(-200) };
        db.AgentTaskEvents.Add(dispatched);
        var other = Tree(db, 0);
        db.AgentTaskDispatchWarningIntents.Add(new AgentTaskDispatchWarningIntent
        {
            Id = Guid.NewGuid(), DispatchEventId = dispatched.Id, TaskId = other.Id, WarningKey = "default-unresolved",
            NotificationId = Guid.NewGuid(), Detail = "d", Body = "b", ContentDigest = "c", CreatedAt = Now,
        });
        await db.SaveChangesAsync();

        var report = await Service(db, Settings(TaskRetentionMode.Mark)).RunTaskMarkPassAsync(default);

        report.MarkableTrees.ShouldBe(0);
        report.Reasons.Select(r => r.Reason).ShouldContain("restrict:AgentTaskDispatchWarningIntents.DispatchEventId");
        (await db.TaskRetentionMarks.AnyAsync()).ShouldBeFalse();
    }

    private static async Task<float> RelTuples(AppDbContext db, string table) =>
        await db.Database.SqlQueryRaw<float>(
            """SELECT c.reltuples AS "Value" FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = current_schema() AND c.relname = @table""",
            new Npgsql.NpgsqlParameter("table", table)).SingleAsync();

    /// <summary>The first reading is <c>start</c>; every later one is <c>start + late</c>, as if the reads in between took that long.</summary>
    private sealed class SlowReadsClock(DateTime start, TimeSpan late) : TimeProvider
    {
        private int readings;
        public override DateTimeOffset GetUtcNow() => new(readings++ == 0 ? start : start + late, TimeSpan.Zero);
    }

    /// <summary>Keeps the task retention report lines (the S2 review asked for BudgetSpent and StoppedByMode in them).</summary>
    private sealed class CaptureLogger : ILogger<DataRetentionService>
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var line = formatter(state, exception);
            if (line.StartsWith("Task retention ", StringComparison.Ordinal))
                Lines.Add(line);
        }
    }

    private static RetentionSettings Settings(TaskRetentionMode mode) => new() { TaskRetentionDays = 90, TaskRetentionMode = mode };

    private static DataRetentionService Service(AppDbContext db, RetentionSettings settings, TimeProvider? clock = null) =>
        Service(db, Options.Create(settings), clock ?? new FakeTimeProvider(Now));

    private static DataRetentionService Service(AppDbContext db, IOptions<RetentionSettings> settings, TimeProvider clock,
        ILogger<DataRetentionService>? logger = null)
    {
        var work = new EfUnitOfWork(db);
        var audit = Options.Create(new AuditSettings());
        return new DataRetentionService(new DataRetentionStore(db, work), work, settings, audit, clock,
            logger ?? NullLogger<DataRetentionService>.Instance, new AuditService(new AuditStore(db), work, new EfSetBasedWriter(db), audit));
    }

    private static AgentTask Tree(AppDbContext db, int days)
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

    private static AgentTask Child(AppDbContext db, AgentTask parent, int days)
    {
        var at = Now.AddDays(-days);
        var task = new AgentTask
        {
            Id = Guid.NewGuid(), RootTaskId = parent.RootTaskId, ParentTaskId = parent.Id, Depth = parent.Depth + 1,
            Title = "retention", Goal = "report", WorkingDirectory = ".", Status = AgentTaskStatus.Succeeded, CreatedAt = at, CompletedAt = at,
        };
        db.AgentTasks.Add(task);
        return task;
    }

    /// <summary>The service copies the first value when it is built; every later read sees the second, as a live override would.</summary>
    private sealed class SwitchingOptions(RetentionSettings first, RetentionSettings later) : IOptions<RetentionSettings>
    {
        private int reads;
        public RetentionSettings Value => reads++ == 0 ? first : later;
    }
}
