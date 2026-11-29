using System.Data.Common;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
[Category("Slow")]
public sealed class DispatcherLockedQueueTests
{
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
        fixture.Clock.Advance(TimeSpan.FromSeconds(10));
        (await RunPassAsync(fixture)).Failures.ShouldBe(1);
        timeout.Attempts.ShouldBe(3);
        timeout.WritesToTarget.ShouldBe(0);

        await transaction.RollbackAsync();
        await RunPassAsync(fixture);
        await using var db = fixture.Read();
        var failed = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == oldest);
        failed.Status.ShouldBe(AgentTaskStatus.Failed);
        failed.FailureReason.ShouldNotBeNull().ShouldContain("55P03");
        failed.FailureReason.ShouldContain("3 attempts");
        (await db.Alerts.AsNoTracking().AnyAsync(a => a.Detail != null && a.Detail.Contains(oldest.ToString())))
            .ShouldBeTrue("exhausting the retry budget must raise Attention");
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
        await SeedSlugCollisionAsync(fixture, oldest);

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
        await PollAsync(failure);
        (await db.Alerts.CountAsync(a => a.Source == "dispatcher-admission")).ShouldBe(1);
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
        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        return await scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>().DispatchQueuedAsync(watchdog.Token);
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

    private static async Task SeedSlugCollisionAsync(DispatcherAdmissionFixture fixture, Guid id)
    {
        await using var db = fixture.Read();
        var now = fixture.Clock.GetUtcNow().UtcDateTime;
        db.Agents.Add(new Agent
        {
            Id = Guid.NewGuid(), Name = "slug witness", Slug = "task-" + DelegationReportFormatter.Short(id),
            Kind = AgentKind.ClaudeCode, ModelLevel = AgentModelLevel.Frontier,
            WorkingDirectory = Path.GetTempPath(), Status = AgentStatus.Idle, CreatedAt = now, UpdatedAt = now,
        });
        await db.SaveChangesAsync();
    }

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

        private bool TargetsOldest(DbCommand command) =>
            taskId is Guid id && command.Parameters.Cast<DbParameter>().Any(p => Equals(p.Value, id));

        private void ObserveWrite(DbCommand command)
        {
            if (TargetsOldest(command) && (command.CommandText.Contains("UPDATE \"AgentTasks\"")
                || command.CommandText.Contains("INSERT INTO \"AgentTaskEvents\"")))
                WritesToTarget++;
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
        public Func<AppDbContext> Open { get; set; } = null!;
        public Guid NewRevision { get; } = Guid.NewGuid();
        public int Updated { get; private set; }

        private async Task CancelBeforeFailureAsync(DbCommand command, CancellationToken ct)
        {
            if (Updated != 0 || !command.CommandText.Contains("UPDATE \"AgentTasks\"")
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
}
