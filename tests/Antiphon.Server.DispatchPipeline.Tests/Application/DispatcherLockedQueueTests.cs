using System.Data.Common;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
[Category("Slow")]
public sealed partial class DispatcherLockedQueueTests
{
    // Compile the admission queries and launch path once before the concurrent cases start
    // their 12-second watchdogs. No case shares this runner, schema or clock.
    [Before(Class)]
    public static async Task WarmAdmissionAsync()
    {
        await using var fixture = await DispatcherAdmissionFixture.CreateAsync();
        await fixture.FreeSeatAsync();
        await using var scope = fixture.Provider.CreateAsyncScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>();
        (await dispatcher.DispatchQueuedAsync(default)).Dispatched.ShouldBe(1);
    }

    [Test]
    public async Task Locked_oldest_row_is_skipped_and_retried_while_the_next_task_launches_in_the_same_pass()
    {
        await using var fixture = await DispatcherAdmissionFixture.CreateAsync(new ClaimTimeout());
        var oldest = await SeedOldestAsync(fixture);
        await using var holder = fixture.Read();
        await using var transaction = await holder.Database.BeginTransactionAsync();
        await LockAsync(holder, oldest);

        var result = await RunPassAsync(fixture);

        result.Dispatched.ShouldBe(1);
        result.Failures.ShouldBe(0);
        fixture.Logger.Messages.ShouldContain(message => message.Contains("claim-unavailable=1"));
        await fixture.AssertOutcomeAsync(dispatched: true);
        (await StatusAsync(fixture, oldest)).ShouldBe(AgentTaskStatus.Queued);
        await transaction.RollbackAsync();
        (await RunPassAsync(fixture)).Dispatched.ShouldBe(1);
    }

    [Test]
    public async Task Claim_database_error_does_not_write_the_locked_row_and_the_next_task_launches()
    {
        var oldest = Guid.NewGuid();
        var timeout = new ClaimTimeout(oldest);
        await using var fixture = await DispatcherAdmissionFixture.CreateAsync(timeout);
        await SeedOldestAsync(fixture, oldest);
        await using var holder = fixture.Read();
        await using var transaction = await holder.Database.BeginTransactionAsync();
        await LockAsync(holder, oldest);

        var result = await RunPassAsync(fixture);

        timeout.Executed.ShouldBeTrue("PostgreSQL must execute the competing locking command");
        timeout.WritesToTarget.ShouldBe(0, "an admission failure must never write against the locked row");
        result.Failures.ShouldBe(1);
        await fixture.AssertOutcomeAsync(dispatched: true);
        (await StatusAsync(fixture, oldest)).ShouldBe(AgentTaskStatus.Queued);
        fixture.Logger.Messages.ShouldContain(message => message.Contains("database failure"));
    }

    [Test]
    public async Task Repeated_real_lock_timeouts_back_off_and_fail_after_the_lock_is_released()
    {
        var oldest = Guid.NewGuid();
        var timeout = new ClaimTimeout(oldest);
        await using var fixture = await DispatcherAdmissionFixture.CreateAsync(timeout);
        await SeedOldestAsync(fixture, oldest);
        await using var holder = fixture.Read();
        await using var transaction = await holder.Database.BeginTransactionAsync();
        await LockAsync(holder, oldest);

        (await RunPassAsync(fixture)).Dispatched.ShouldBe(1);
        (await RunPassAsync(fixture)).Failures.ShouldBe(0);
        timeout.Attempts.ShouldBe(1, "an immediate pass must honor the database retry backoff");
        fixture.Clock.Advance(TimeSpan.FromSeconds(5));
        (await RunPassAsync(fixture)).Failures.ShouldBe(1);
        timeout.WritesToTarget.ShouldBe(0, "the first two failures only record backoff");
        fixture.Clock.Advance(TimeSpan.FromSeconds(10));
        (await RunPassAsync(fixture)).Failures.ShouldBe(1);
        timeout.Attempts.ShouldBe(3);
        timeout.RowsWrittenToTarget.ShouldBe(0, "the terminal update must skip the row while its owner holds the lock");

        await using var db = fixture.Read();
        (await StatusAsync(fixture, oldest)).ShouldBe(AgentTaskStatus.Queued);
        (await db.AgentTaskEvents.AnyAsync(e => e.AgentTaskId == oldest && e.Type == AgentTaskEventType.Failed))
            .ShouldBeFalse();
        var attention = new AttentionService(new AttentionStore(db), fixture.Host.Local, Options.Create(new SupervisionSettings()),
            Options.Create(new DelegationSettings()), fixture.Clock, NullLogger<AttentionService>.Instance);
        (await attention.GetAsync(default, includeProgressProbe: false)).Items
            .ShouldContain(item => item.Kind == AttentionKind.DispatchHeld && item.TaskId == oldest);

        await transaction.RollbackAsync();
        await RunPassAsync(fixture);
        var failed = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == oldest);
        failed.Status.ShouldBe(AgentTaskStatus.Failed);
        failed.FailureReason.ShouldNotBeNull().ShouldContain("55P03");
        failed.FailureReason.ShouldContain("3 attempts");
        (await attention.GetAsync(default, includeProgressProbe: false)).Items
            .ShouldContain(item => item.Kind == AttentionKind.RecentFailure && item.TaskId == oldest);
        timeout.Attempts.ShouldBe(3, "terminalizing the original revision must not try to launch it again");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Failure_cannot_overwrite_a_revision_that_wins_before_the_failure_write(bool cancel)
    {
        var oldest = Guid.NewGuid();
        var race = new CompeteWithFailure(oldest, cancel);
        await using var fixture = await DispatcherAdmissionFixture.CreateAsync(race);
        race.Open = fixture.Read;
        await SeedOldestAsync(fixture, oldest);
        await using (var seed = fixture.Read())
        {
            await seed.AgentTasks.Where(t => t.Id == oldest).ExecuteUpdateAsync(s => s
                .SetProperty(t => t.ReplyTo, AgentTaskReplyTo.Session)
                .SetProperty(t => t.ParentSessionId, fixture.Occupant));
        }

        var result = await RunPassAsync(fixture);

        race.Updated.ShouldBe(1);
        result.Dispatched.ShouldBe(1);
        await using var db = fixture.Read();
        var task = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == oldest);
        task.Status.ShouldBe(cancel ? AgentTaskStatus.Canceled : AgentTaskStatus.Queued);
        task.ConcurrencyToken.ShouldBe(race.NewRevision);
        task.FailureReason.ShouldBeNull();
        (await db.AgentTaskEvents.AnyAsync(e => e.AgentTaskId == oldest && e.Type == AgentTaskEventType.Failed))
            .ShouldBeFalse();
        (await db.AgentTaskLandNotifications.AnyAsync(n => n.TaskId == oldest)).ShouldBeFalse();
    }

    [Test]
    public async Task Failed_claim_keeps_an_unrelated_pending_task_edit_in_the_same_pass()
    {
        var oldest = Guid.NewGuid();
        var fault = new CompeteWithFailure(oldest, cancel: false);
        await using var fixture = await DispatcherAdmissionFixture.CreateAsync(fault);
        await SeedOldestAsync(fixture, oldest);
        await using (var seed = fixture.Read())
        {
            await seed.AgentTasks.Where(t => t.Id == oldest).ExecuteUpdateAsync(s => s
                .SetProperty(t => t.ReplyTo, AgentTaskReplyTo.Session)
                .SetProperty(t => t.ParentSessionId, fixture.Occupant));
            await seed.AgentTasks.Where(t => t.Id == fixture.Candidate)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, AgentTaskStatus.Blocked));
        }
        const string newTitle = "an unrelated task edit already tracked by the pass";
        fixture.AfterSnapshot = async (db, ct) =>
        {
            var other = await db.AgentTasks.SingleAsync(t => t.Id == fixture.Candidate, ct);
            other.Title = newTitle;
        };

        await using var passScope = fixture.Provider.CreateAsyncScope();
        var dispatcher = passScope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>();
        (await dispatcher.DispatchQueuedAsync(default)).Failures.ShouldBe(1);
        var passDb = passScope.ServiceProvider.GetRequiredService<AppDbContext>();
        passDb.AgentTasks.Local.ShouldContain(t => t.Id == fixture.Candidate && t.Title == newTitle);
        await passDb.SaveChangesAsync();
        await using var verify = fixture.Read();
        (await verify.AgentTasks.SingleAsync(t => t.Id == fixture.Candidate)).Title.ShouldBe(newTitle);
        (await verify.AgentTasks.SingleAsync(t => t.Id == oldest)).Status.ShouldBe(AgentTaskStatus.Failed);
        var failure = await verify.AgentTaskEvents.SingleAsync(e =>
            e.AgentTaskId == oldest && e.Type == AgentTaskEventType.Failed);
        var notice = await verify.AgentTaskLandNotifications.SingleAsync(n => n.TaskId == oldest);
        notice.SourceEventId.ShouldBe(failure.Id);
        notice.ParentSessionId.ShouldBe(fixture.Occupant);
    }

    [Test]
    public async Task Old_queued_task_with_free_capacity_raises_one_alert_while_its_row_is_locked()
    {
        await using var fixture = await DispatcherAdmissionFixture.CreateAsync(new ClaimTimeout());
        var oldest = await SeedOldestAsync(fixture, age: TimeSpan.FromMinutes(30));
        await using var holder = fixture.Read();
        await using var transaction = await holder.Database.BeginTransactionAsync();
        await LockAsync(holder, oldest);

        await RunPassAsync(fixture);
        await RunPassAsync(fixture);

        await using var db = fixture.Read();
        var alerts = await db.Alerts.AsNoTracking().Where(a => a.Source == "dispatcher-admission").ToListAsync();
        alerts.Count.ShouldBe(1);
        alerts[0].Detail.ShouldContain(oldest.ToString());
        (await StatusAsync(fixture, oldest)).ShouldBe(AgentTaskStatus.Queued);
    }

    [Test]
    public async Task Consecutive_failed_full_passes_raise_an_alert_and_success_resets_the_streak()
        => await AssertFailedPassAlertAsync(false);

    [Test]
    public async Task Failed_threshold_alert_is_retried_until_its_row_commits()
        => await AssertFailedPassAlertAsync(true);

    private static async Task AssertFailedPassAlertAsync(bool failFirstWrite)
    {
        await using var fixture = await DispatcherAdmissionFixture.CreateAsync();
        await fixture.Service.StartAsync(default);
        var interval = TimeSpan.FromSeconds(5);
        await DispatcherAdmissionFixture.WaitUntilAsync(
            () => Task.FromResult(fixture.Clock.TimersDueIn(interval) == 2), "admission and maintenance polls armed");

        async Task PollAsync(Exception? fault)
        {
            var full = fixture.Logger.FullStarts;
            fixture.AdmissionFault = fault;
            fixture.Clock.Advance(interval);
            // The short alert deadline can also arm a timer before the host finishes the pass.
            // Only the exact poll interval confirms that the admission loop returned.
            await DispatcherAdmissionFixture.WaitUntilAsync(
                () => Task.FromResult(fixture.Logger.FullStarts > full && fixture.Logger.Active == 0
                    && fixture.Clock.TimersDueIn(interval) == 2), "full pass ended and both polls rearmed");
        }

        var failure = new TimeoutException("admission snapshot fault");
        await PollAsync(failure);
        await PollAsync(failure);
        await PollAsync(null);
        await PollAsync(failure);
        await PollAsync(failure);
        await using var db = fixture.Read();
        (await db.Alerts.AnyAsync(a => a.Source == "dispatcher-admission")).ShouldBeFalse();
        if (failFirstWrite)
        {
            await db.Database.ExecuteSqlRawAsync("""
                ALTER TABLE "Alerts" ADD CONSTRAINT "CK_test_alert_write"
                CHECK ("Source" <> 'dispatcher-admission')
                """);
            await PollAsync(failure);
            (await db.Alerts.AnyAsync(a => a.Source == "dispatcher-admission")).ShouldBeFalse();
            await db.Database.ExecuteSqlRawAsync("""
                ALTER TABLE "Alerts" DROP CONSTRAINT "CK_test_alert_write"
                """);
        }
        await PollAsync(failure);
        (await db.Alerts.CountAsync(a => a.Source == "dispatcher-admission")).ShouldBe(1);
        await PollAsync(failure);
        (await db.Alerts.CountAsync(a => a.Source == "dispatcher-admission")).ShouldBe(1);
    }

    [Test]
    public async Task Aged_task_ineligible_for_its_runner_does_not_raise_a_starvation_alert()
    {
        await using var fixture = await DispatcherAdmissionFixture.CreateAsync(runnerPlatform: "linux");
        var oldest = await SeedOldestAsync(fixture, age: TimeSpan.FromMinutes(30));
        await using var db = fixture.Read();
        await db.AgentTasks.Where(t => t.Id == fixture.Candidate)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, AgentTaskStatus.Canceled));
        await db.AgentTasks.Where(t => t.Id == oldest).ExecuteUpdateAsync(s =>
            s.SetProperty(t => t.RunnerId, fixture.Host.AllowedRunnerId));

        // A later writer changes the required platform. The pass loses the stale revision at
        // claim, then must use the latest task and the Linux runner for the diagnostic.
        fixture.AfterSnapshot = async (_, ct) =>
        {
            await using var edit = fixture.Read();
            (await edit.AgentTasks.Where(t => t.Id == oldest).ExecuteUpdateAsync(s => s
                .SetProperty(t => t.RequiredPlatform, RequiredPlatform.Windows)
                .SetProperty(t => t.ConcurrencyToken, Guid.NewGuid()), ct)).ShouldBe(1);
        };
        (await RunPassAsync(fixture)).Failures.ShouldBe(0);

        (await db.Alerts.AnyAsync(a => a.Source == "dispatcher-admission")).ShouldBeFalse();
        (await StatusAsync(fixture, oldest)).ShouldBe(AgentTaskStatus.Queued);
    }

    [Test]
    public async Task A_stalled_platform_probe_does_not_hide_a_later_aged_candidate()
    {
        await using var fixture = await DispatcherAdmissionFixture.CreateAsync();
        var slow = await SeedOldestAsync(fixture, age: TimeSpan.FromHours(2));
        var later = await SeedOldestAsync(fixture, age: TimeSpan.FromHours(1));
        await using var db = fixture.Read();
        await db.AgentTasks.Where(t => t.Id == fixture.Candidate)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, AgentTaskStatus.Canceled));
        await db.AgentTasks.Where(t => t.Id == slow)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.RequiredPlatform, RequiredPlatform.Linux));
        var stalledScans = 0;
        fixture.Host.Local.ReadCapabilitiesAsync = async ct =>
        {
            var budget = TimeSpan.FromSeconds(2);
            if (fixture.Clock.HasTimer(budget))
            {
                stalledScans++;
                fixture.Clock.Advance(budget);
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            return null;
        };
        await using var holder = fixture.Read();
        await using var transaction = await holder.Database.BeginTransactionAsync();
        await LockAsync(holder, later);

        await RunPassAsync(fixture);
        stalledScans.ShouldBe(1);
        (await db.Alerts.AnyAsync(a => a.Source == "dispatcher-admission")).ShouldBeFalse();

        await RunPassAsync(fixture);

        var alert = await db.Alerts.SingleOrDefaultAsync(a => a.Source == "dispatcher-admission");
        alert.ShouldNotBeNull().Detail.ShouldNotBeNull().ShouldContain(later.ToString("D"));
        (await db.AgentTaskAdmissionAlerts.SingleAsync()).TaskId.ShouldBe(later);
    }

    [Test]
    public async Task Aged_scan_reaches_an_eligible_task_while_due_membership_changes()
    {
        await using var fixture = await DispatcherAdmissionFixture.CreateAsync();
        var slow1 = await SeedOldestAsync(fixture, age: TimeSpan.FromHours(4));
        var slow2 = await SeedOldestAsync(fixture, age: TimeSpan.FromHours(3));
        var eligible = await SeedOldestAsync(fixture, age: TimeSpan.FromHours(2));
        var slow3 = await SeedOldestAsync(fixture, age: TimeSpan.FromHours(1));
        var slow = new[] { slow1, slow2, slow3 };
        await using var db = fixture.Read();
        await db.AgentTasks.Where(t => t.Id == fixture.Candidate)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, AgentTaskStatus.Canceled));
        await db.AgentTasks.Where(t => slow.Contains(t.Id))
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.RequiredPlatform, RequiredPlatform.Linux));
        var stalledScans = 0;
        fixture.Host.Local.ReadCapabilitiesAsync = async ct =>
        {
            var budget = TimeSpan.FromSeconds(2);
            if (fixture.Clock.HasTimer(budget))
            {
                stalledScans++;
                fixture.Clock.Advance(budget);
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            return null;
        };
        await using var holder = fixture.Read();
        await using var transaction = await holder.Database.BeginTransactionAsync();
        await LockAsync(holder, eligible);

        // A count-based rotation visits only slow probes in this repeating six-pass schedule.
        var future = fixture.Clock.GetUtcNow().UtcDateTime.AddDays(1);
        for (var pass = 0; pass < 6; pass++)
        {
            DateTime? slow2DueAt = pass is 1 or 3 ? null : future;
            DateTime? slow3DueAt = pass == 5 ? null : future;
            await db.AgentTasks.Where(t => t.Id == slow2 || t.Id == slow3).ExecuteUpdateAsync(s => s
                .SetProperty(t => t.DispatchNotBeforeAt, t => t.Id == slow2 ? slow2DueAt : slow3DueAt));
            await RunPassAsync(fixture);
        }

        stalledScans.ShouldBe(6);
        var marker = await db.AgentTaskAdmissionAlerts.SingleOrDefaultAsync();
        marker.ShouldNotBeNull("the continuously eligible task must be reached within six passes");
        marker.TaskId.ShouldBe(eligible);
    }

    [Test]
    public async Task Overlapping_passes_raise_one_aged_queue_alert()
    {
        var writes = new ConcurrentMarkerWrites();
        await using var fixture = await DispatcherAdmissionFixture.CreateAsync(writes);
        var oldest = await SeedOldestAsync(fixture, age: TimeSpan.FromMinutes(30));
        await using var db = fixture.Read();
        await db.AgentTasks.Where(t => t.Id == fixture.Candidate)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, AgentTaskStatus.Canceled));
        await using var holder = fixture.Read();
        await using var transaction = await holder.Database.BeginTransactionAsync();
        await LockAsync(holder, oldest);

        await Task.WhenAll(RunPassAsync(fixture), RunPassAsync(fixture));

        writes.Arrivals.ShouldBe(2);
        (await db.AgentTaskAdmissionAlerts.CountAsync()).ShouldBe(1);
        (await db.Alerts.CountAsync(a => a.Source == "dispatcher-admission")).ShouldBe(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [Timeout(30_000)]
    public async Task Closing_an_entry_does_not_let_a_stale_publisher_repeat_its_alert(bool prune, CancellationToken ct)
    {
        await using var fixture = await DispatcherAdmissionFixture.CreateAsync();
        var taskId = await SeedOldestAsync(fixture, age: TimeSpan.FromMinutes(30));
        await using var coordinator = fixture.Provider.CreateAsyncScope();
        var db = coordinator.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.AgentTasks.Where(t => t.Id == fixture.Candidate)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, AgentTaskStatus.Canceled), ct);
        await using (var holder = fixture.Read())
        await using (var transaction = await holder.Database.BeginTransactionAsync(ct))
        {
            await LockAsync(holder, taskId);
            await RunPassAsync(fixture);
        }

        var marker = await db.AgentTaskAdmissionAlerts.AsNoTracking().SingleAsync(ct);
        marker.TaskId.ShouldBe(taskId);
        var revision = await db.AgentTasks.Where(t => t.Id == taskId).Select(t => t.ConcurrencyToken).SingleAsync(ct);
        (await db.Alerts.CountAsync(a => a.Source == AgentTaskDispatcher.AdmissionAlertSource, ct)).ShouldBe(1);
        // PostgreSQL runs the trigger after SELECT read the queued revision and before it
        // resolves the unique marker key. Both competing operations use real transactions.
        await db.Database.ExecuteSqlRawAsync("""
            CREATE FUNCTION pause_marker_insert() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                PERFORM pg_advisory_xact_lock(hashtextextended(NEW."EntryId"::text, 0));
                RETURN NEW;
            END;
            $$;
            CREATE TRIGGER pause_marker_insert BEFORE INSERT ON "AgentTaskAdmissionAlerts"
            FOR EACH ROW EXECUTE FUNCTION pause_marker_insert();
            """, ct);
        await db.Database.OpenConnectionAsync(ct);
        var pid = ((NpgsqlConnection)db.Database.GetDbConnection()).ProcessID;
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_lock(hashtextextended({marker.EntryId.ToString("D")}, 0))", ct);
        await using var producer = fixture.Provider.CreateAsyncScope();
        var alerts = (AlertService)producer.ServiceProvider.GetRequiredService<IAlertService>();
        var publish = alerts.TryRaiseAdmissionAsync(
            new AlertRaise(AlertSeverity.Warning, AgentTaskDispatcher.AdmissionAlertSource, "stale publisher"),
            Guid.NewGuid(), new AdmissionQueueEntry(taskId, revision, marker.Kind, marker.EntryId, marker.EnteredAt, marker.Attempt), ct);
        try
        {
            await DispatcherAdmissionFixture.WaitUntilAsync(() => db.Database.SqlQuery<bool>($"""
                SELECT EXISTS (SELECT 1 FROM pg_locks WHERE locktype = 'advisory' AND NOT granted
                    AND {pid} = ANY(pg_blocking_pids(pid))) AS "Value"
                """).SingleAsync(ct), "the publisher is paused after reading the queued revision");
            (await db.AgentTasks.Where(t => t.Id == taskId).ExecuteUpdateAsync(s => s
                .SetProperty(t => t.Status, AgentTaskStatus.Canceled)
                .SetProperty(t => t.ConcurrencyToken, Guid.NewGuid()), ct)).ShouldBe(1);
            if (prune)
                await coordinator.ServiceProvider.GetRequiredService<AgentTaskDispatcher>().DispatchQueuedAsync(ct);
            (await db.AgentTaskAdmissionAlerts.AnyAsync(ct)).ShouldBe(!prune);
        }
        finally
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT pg_advisory_unlock(hashtextextended({marker.EntryId.ToString("D")}, 0))", CancellationToken.None);
            await publish;
        }

        (await db.Alerts.CountAsync(a => a.Source == AgentTaskDispatcher.AdmissionAlertSource, ct))
            .ShouldBe(1, "the stale publisher must not duplicate the closed entry's alert");
        (await db.AgentTaskAdmissionAlerts.AnyAsync(ct)).ShouldBe(!prune);
    }

    [Test]
    public async Task Pruned_queue_alert_stays_deduplicated_until_a_new_queue_entry()
    {
        await using var fixture = await DispatcherAdmissionFixture.CreateAsync();
        var oldest = await SeedOldestAsync(fixture, age: TimeSpan.FromMinutes(30));
        await using var db = fixture.Read();
        await db.AgentTasks.Where(t => t.Id == fixture.Candidate)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, AgentTaskStatus.Canceled));
        await using (var holder = fixture.Read())
        await using (var transaction = await holder.Database.BeginTransactionAsync())
        {
            await LockAsync(holder, oldest);
            await RunPassAsync(fixture);
            (await db.Alerts.Where(a => a.Source == "dispatcher-admission").ExecuteDeleteAsync()).ShouldBe(1);
            await RunPassAsync(fixture);
            (await db.Alerts.CountAsync(a => a.Source == "dispatcher-admission")).ShouldBe(0);
        }

        await db.AgentTasks.Where(t => t.Id == oldest)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, AgentTaskStatus.Canceled));
        await RunPassAsync(fixture);
        (await db.AgentTaskAdmissionAlerts.AnyAsync(a => a.TaskId == oldest)).ShouldBeFalse();
        await db.AgentTasks.Where(t => t.Id == oldest).ExecuteUpdateAsync(s => s
            .SetProperty(t => t.Status, AgentTaskStatus.Queued)
            .SetProperty(t => t.Attempt, t => t.Attempt + 1)
            .SetProperty(t => t.ConcurrencyToken, Guid.NewGuid()));
        db.AgentTaskEvents.Add(new AgentTaskEvent
        {
            Id = Guid.NewGuid(), AgentTaskId = oldest, Type = AgentTaskEventType.Retried,
            At = fixture.Clock.GetUtcNow().UtcDateTime, Detail = "new queue entry",
        });
        await db.SaveChangesAsync();
        fixture.Clock.Advance(TimeSpan.FromMinutes(30));
        await using var second = fixture.Read();
        await using var secondEntry = await second.Database.BeginTransactionAsync();
        await LockAsync(second, oldest);
        await RunPassAsync(fixture);
        (await db.Alerts.CountAsync(a => a.Source == "dispatcher-admission")).ShouldBe(1);
        await secondEntry.RollbackAsync();
        (await RunPassAsync(fixture)).Dispatched.ShouldBe(1);
        (await db.AgentTaskAdmissionAlerts.AnyAsync(a => a.TaskId == oldest)).ShouldBeFalse();
    }

    [Test]
    public async Task Admission_deadline_cancels_a_stalled_pass_and_logs_the_outcome()
    {
        await using var fixture = await DispatcherAdmissionFixture.CreateAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.HoldAdmission = release;
        var pass = RunPassAsync(fixture);
        try
        {
            await fixture.AdmissionEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            fixture.Clock.Advance(TimeSpan.FromMinutes(3));
            await pass.WaitAsync(TimeSpan.FromSeconds(5));
            fixture.Logger.Messages.ShouldContain(message =>
                message.Contains("admission") && message.Contains("budget-exhausted"));
        }
        finally
        {
            release.TrySetResult();
            await pass;
        }
    }

    private static async Task<AgentTaskDispatcher.TickResult> RunPassAsync(DispatcherAdmissionFixture fixture)
    {
        await using var scope = fixture.Provider.CreateAsyncScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>();
        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        return await dispatcher.DispatchQueuedAsync(watchdog.Token);
    }

    private static async Task<Guid> SeedOldestAsync(
        DispatcherAdmissionFixture fixture, Guid? id = null, TimeSpan? age = null)
    {
        await fixture.FreeSeatAsync();
        await using var db = fixture.Read();
        var next = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == fixture.Candidate);
        var oldest = id ?? Guid.NewGuid();
        db.AgentTasks.Add(new AgentTask
        {
            Id = oldest, RootTaskId = oldest, Title = "oldest queued", Goal = "work",
            Kind = AgentTaskKind.Worker, Role = AgentTaskRole.Custom, AgentKind = AgentKind.ClaudeCode,
            ModelLevel = AgentModelLevel.Frontier, Workspace = WorkspaceMode.ReadOnly,
            WorkingDirectory = next.WorkingDirectory, Status = AgentTaskStatus.Queued,
            ReplyTo = AgentTaskReplyTo.None, CreatedAt = next.CreatedAt - (age ?? TimeSpan.FromMinutes(1)),
            ConcurrencyToken = Guid.NewGuid(),
        });
        await db.SaveChangesAsync();
        return oldest;
    }

    private static Task LockAsync(AppDbContext db, Guid id) =>
        db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM \"AgentTasks\" WHERE \"Id\" = {id} FOR UPDATE");

    private static async Task<AgentTaskStatus> StatusAsync(DispatcherAdmissionFixture fixture, Guid id)
    {
        await using var db = fixture.Read();
        return await db.AgentTasks.Where(t => t.Id == id).Select(t => t.Status).SingleAsync();
    }

    private sealed class ClaimTimeout(Guid? taskId = null) : DbCommandInterceptor
    {
        public bool Executed => Attempts > 0;
        public int Attempts { get; private set; }
        public int WritesToTarget { get; private set; }
        public int RowsWrittenToTarget { get; private set; }

        private bool TargetsOldest(DbCommand command) =>
            taskId is Guid id && command.Parameters.Cast<DbParameter>().Any(p => Equals(p.Value, id));

        private void ObserveWrite(DbCommand command)
        {
            if (TargetsOldest(command) && (command.CommandText.Contains("UPDATE \"AgentTasks\"")
                || command.CommandText.Contains("INSERT INTO \"AgentTaskEvents\"")))
                WritesToTarget++;
        }

        public override ValueTask<int> NonQueryExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            if (TargetsOldest(command) && command.CommandText.Contains("UPDATE \"AgentTasks\""))
                RowsWrittenToTarget += Math.Max(0, result);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            ObserveWrite(command);
            return ValueTask.FromResult(result);
        }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            ObserveWrite(command);
            if (taskId is not Guid id || !TargetsOldest(command)
                || command.Transaction is null || !command.CommandText.Contains("FOR UPDATE")
                || !command.CommandText.Contains("\"ConcurrencyToken\"")
                || !command.CommandText.Contains("\"Status\""))
                return result;

            await using var competing = command.Connection!.CreateCommand();
            competing.Transaction = command.Transaction;
            competing.CommandText = "SET LOCAL lock_timeout = '100ms'; SELECT 1 FROM \"AgentTasks\" WHERE \"Id\" = @id FOR UPDATE";
            var key = competing.CreateParameter();
            key.ParameterName = "id";
            key.Value = id;
            competing.Parameters.Add(key);
            Attempts++;
            await competing.ExecuteNonQueryAsync(cancellationToken);
            return result;
        }
    }

    private sealed class CompeteWithFailure(Guid id, bool cancel) : DbCommandInterceptor
    {
        private bool _claimFailed;
        public Func<AppDbContext>? Open { get; set; }
        public Guid NewRevision { get; } = Guid.NewGuid();
        public int Updated { get; private set; }

        private async Task CancelBeforeFailureAsync(DbCommand command, CancellationToken ct)
        {
            if (Open is null || Updated != 0 || !command.CommandText.Contains("UPDATE \"AgentTasks\"")
                || !command.Parameters.Cast<DbParameter>().Any(p => Equals(p.Value, id))
                || !command.Parameters.Cast<DbParameter>().Any(p =>
                    p.Value is string reason && reason.StartsWith("Dispatch failed before a session existed")))
                return;

            await using var competitor = Open();
            Updated = await competitor.AgentTasks.Where(t => t.Id == id && t.Status == AgentTaskStatus.Queued)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(t => t.Status, cancel ? AgentTaskStatus.Canceled : AgentTaskStatus.Queued)
                    .SetProperty(t => t.ConcurrencyToken, NewRevision), ct);
        }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (!_claimFailed && command.Transaction is not null && command.CommandText.Contains("FOR UPDATE")
                && command.Parameters.Cast<DbParameter>().Any(p => Equals(p.Value, id)))
            {
                _claimFailed = true;
                throw new InvalidOperationException("force the pre-dispatch failure path");
            }
            await CancelBeforeFailureAsync(command, cancellationToken);
            return result;
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            await CancelBeforeFailureAsync(command, cancellationToken);
            return result;
        }
    }

    private sealed class ConcurrentMarkerWrites : DbCommandInterceptor
    {
        private readonly TaskCompletionSource _bothArrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrivals;
        public int Arrivals => Volatile.Read(ref _arrivals);

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("INSERT INTO \"AgentTaskAdmissionAlerts\""))
            {
                if (Interlocked.Increment(ref _arrivals) == 2)
                    _bothArrived.TrySetResult();
                await _bothArrived.Task.WaitAsync(cancellationToken);
            }
            return result;
        }
    }
}
