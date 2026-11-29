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

    private static async Task<AgentTaskStatus> StatusAsync(DispatcherAdmissionFixture fixture, Guid id)
    {
        await using var db = fixture.Read();
        return await db.AgentTasks.Where(t => t.Id == id).Select(t => t.Status).SingleAsync();
    }

    private sealed class ClaimTimeout(Guid? taskId = null) : DbCommandInterceptor
    {
        public bool Executed { get; private set; }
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
                || command.Transaction is null || !command.CommandText.Contains("FOR UPDATE"))
                return result;

            await using var competing = command.Connection!.CreateCommand();
            competing.Transaction = command.Transaction;
            competing.CommandText = "SET LOCAL lock_timeout = '100ms'; SELECT 1 FROM \"AgentTasks\" WHERE \"Id\" = @id FOR UPDATE";
            var key = competing.CreateParameter();
            key.ParameterName = "id";
            key.Value = id;
            competing.Parameters.Add(key);
            Executed = true;
            await competing.ExecuteNonQueryAsync(cancellationToken);
            return result;
        }
    }
}
