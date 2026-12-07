using System.Data.Common;
using System.Threading.Channels;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

public partial class ScheduleCardActionTests
{
    [Test]
    public async Task scheduled_admission_retries_the_same_one_shot_after_a_real_lock_timeout()
    {
        var clock = new AdmissionRetryClock();
        var probe = new AdmissionLockProbe();
        await using var world = await World.CreateAsync(realDelegates: true, interceptor: probe, clock: clock);
        var schedule = await world.CreateDueOneShotDelegateAsync(clock);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        await using var blocker = new NpgsqlConnection(world.ConnectionString);
        await blocker.OpenAsync(ct);
        await using var held = await blocker.BeginTransactionAsync(ct);
        await using var command = new NpgsqlCommand("LOCK TABLE \"RoutingPins\" IN ROW EXCLUSIVE MODE", blocker, held);
        await command.ExecuteNonQueryAsync(ct);

        var firing = world.RunDueOneShotDelegateAsync(schedule.Id, ct);
        try
        {
            var delay = await clock.RetryDelayAsync(firing, ct);
            (await world.TasksAsync()).ShouldBeEmpty();
            probe.LockTimeouts.ShouldBe(1);
            if (delay is { } retry)
            {
                var claimed = (await world.FiresAsync(schedule.Id)).ShouldHaveSingleItem();
                claimed.Outcome.ShouldBe(ScheduleFireOutcome.Claimed, claimed.Detail);
                claimed.CreatedTaskId.ShouldBeNull();
                claimed.CompletedAt.ShouldBeNull();
                retry.ShouldBe(TimeSpan.FromSeconds(2));
                await held.RollbackAsync(ct);
                clock.Advance(retry);
            }

            await firing;
            await world.AssertOneShotDelegatedAsync(schedule.Id);
            probe.Attempts.ShouldBe(2);
        }
        finally
        {
            await deadline.CancelAsync();
            await firing;
        }
    }

    [Test]
    public async Task scheduled_admission_exhausts_retries_and_surfaces_admission_busy()
    {
        var clock = new AdmissionRetryClock();
        var probe = new AdmissionLockProbe();
        await using var world = await World.CreateAsync(realDelegates: true, interceptor: probe, clock: clock);
        var schedule = await world.CreateDueOneShotDelegateAsync(clock);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        await using var blocker = new NpgsqlConnection(world.ConnectionString);
        await blocker.OpenAsync(ct);
        await using var held = await blocker.BeginTransactionAsync(ct);
        await using var command = new NpgsqlCommand("LOCK TABLE \"RoutingPins\" IN ROW EXCLUSIVE MODE", blocker, held);
        await command.ExecuteNonQueryAsync(ct);

        var firing = world.RunDueOneShotDelegateAsync(schedule.Id, ct);
        try
        {
            foreach (var seconds in new[] { 2, 10, 30 })
            {
                if (await clock.RetryDelayAsync(firing, ct) is not { } delay)
                    break;

                delay.ShouldBe(TimeSpan.FromSeconds(seconds));
                clock.Advance(delay);
            }

            await firing;
            var failed = (await world.FiresAsync(schedule.Id)).ShouldHaveSingleItem();
            failed.FireNumber.ShouldBe(1);
            failed.Outcome.ShouldBe(ScheduleFireOutcome.Failed);
            failed.Detail!.ShouldStartWith("admission_busy:");
            failed.CompletedAt.ShouldNotBeNull();
            failed.CreatedTaskId.ShouldBeNull();
            (await world.TasksAsync()).ShouldBeEmpty();
            var item = await world.MisfireAsync(schedule.Name, ct);
            item.Evidence.ShouldBe(failed.Detail);

            clock.Advance(TimeSpan.FromMinutes(1));
            (await world.Schedules.ClaimDueAsync(ct)).ShouldBe(0);
            world.Queue.TryDequeue(out _).ShouldBeFalse();
            probe.Attempts.ShouldBe(4);
            probe.LockTimeouts.ShouldBe(4);
        }
        finally
        {
            await deadline.CancelAsync();
            await firing;
        }
    }

    [Test]
    public async Task scheduled_admission_rechecks_routing_pins_after_a_failed_attempt()
    {
        var clock = new AdmissionRetryClock();
        var probe = new AdmissionLockProbe();
        await using var world = await World.CreateAsync(realDelegates: true, interceptor: probe, clock: clock);
        var schedule = await world.CreateDueOneShotDelegateAsync(clock);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        await using var blocker = new NpgsqlConnection(world.ConnectionString);
        await blocker.OpenAsync(ct);
        await using var held = await blocker.BeginTransactionAsync(ct);
        await using var command = new NpgsqlCommand("LOCK TABLE \"RoutingPins\" IN ROW EXCLUSIVE MODE", blocker, held);
        await command.ExecuteNonQueryAsync(ct);

        var firing = world.RunDueOneShotDelegateAsync(schedule.Id, ct);
        try
        {
            if (await clock.RetryDelayAsync(firing, ct) is { } delay)
            {
                await held.RollbackAsync(ct);
                await world.SeedRoutingPinAsync(new PutRoutingPinRequest(AgentTaskRole.Plan,
                    Provenance: RoutingPinProvenance.Human, ForbiddenAliases: ["opus"], Reason: "New Plan prohibition"));
                clock.Advance(delay);
            }

            await firing;
            var refused = (await world.FiresAsync(schedule.Id)).ShouldHaveSingleItem();
            refused.FireNumber.ShouldBe(1);
            refused.Outcome.ShouldBe(ScheduleFireOutcome.Refused, refused.Detail);
            refused.Detail!.ShouldStartWith("routing_pin_applies:");
            refused.CreatedTaskId.ShouldBeNull();
            (await world.TasksAsync()).ShouldBeEmpty();
            probe.LockTimeouts.ShouldBe(1);
        }
        finally
        {
            await deadline.CancelAsync();
            await firing;
        }
    }

    [Test]
    public async Task scheduled_admission_retries_postgres_deadlock_after_rollback()
    {
        var clock = new AdmissionRetryClock();
        var probe = new AdmissionLockProbe(injectDeadlock: true);
        await using var world = await World.CreateAsync(realDelegates: true, interceptor: probe, clock: clock);
        var schedule = await world.CreateDueOneShotDelegateAsync(clock);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;

        var firing = world.RunDueOneShotDelegateAsync(schedule.Id, ct);
        try
        {
            if (await clock.RetryDelayAsync(firing, ct) is { } delay)
            {
                (await world.TasksAsync()).ShouldBeEmpty();
                clock.Advance(delay);
            }

            await firing;
            await world.AssertOneShotDelegatedAsync(schedule.Id);
            probe.Deadlocks.ShouldBe(1);
            probe.Attempts.ShouldBe(2);
        }
        finally
        {
            await deadline.CancelAsync();
            await firing;
        }
    }

    [Test]
    public async Task scheduled_admission_does_not_retry_a_lost_commit_ack()
    {
        var probe = new AdmissionLockProbe(loseCommitAck: true);
        await using var world = await World.CreateAsync(realDelegates: true, interceptor: probe);
        var schedule = await world.Schedules.CreateAsync(DelegateSchedule(acceptSpend: true), CancellationToken.None);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await world.FireNowAndRunAsync(schedule.Id, deadline.Token);

        probe.LostCommitAcks.ShouldBe(1);
        probe.Attempts.ShouldBe(1);
        var failed = (await world.FiresAsync(schedule.Id)).ShouldHaveSingleItem();
        failed.Outcome.ShouldBe(ScheduleFireOutcome.Failed);
        failed.Detail!.ShouldContain("injected lost task commit acknowledgment");
        failed.CompletedAt.ShouldNotBeNull();
        failed.CreatedTaskId.ShouldBeNull();
        (await world.TasksAsync()).ShouldHaveSingleItem();
        world.Queue.TryDequeue(out _).ShouldBeFalse();
    }

    private sealed class AdmissionRetryClock : FakeTimeProvider
    {
        private readonly Channel<TimeSpan> _timers = Channel.CreateUnbounded<TimeSpan>();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            _timers.Writer.TryWrite(dueTime);
            return timer;
        }

        public async Task<TimeSpan?> RetryDelayAsync(Task firing, CancellationToken ct)
        {
            var next = _timers.Reader.ReadAsync(ct).AsTask();
            if (await Task.WhenAny(firing, next) == firing)
            {
                await firing;
                return null;
            }

            return await next;
        }
    }

    private sealed class AdmissionLockProbe(bool injectDeadlock = false, bool loseCommitAck = false)
        : DbCommandInterceptor, IDbTransactionInterceptor
    {
        private const string PinShare = "LOCK TABLE \"RoutingPins\" IN SHARE MODE";

        public int Attempts { get; private set; }
        public int LockTimeouts { get; private set; }
        public int Deadlocks { get; private set; }
        public int LostCommitAcks { get; private set; }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText != PinShare)
                return result;

            Attempts++;
            await using var setup = command.Connection!.CreateCommand();
            setup.Transaction = command.Transaction;
            setup.CommandText = "SET LOCAL lock_timeout = '100ms'";
            await setup.ExecuteNonQueryAsync(cancellationToken);
            if (injectDeadlock && Attempts == 1)
            {
                setup.CommandText = "DO $$ BEGIN RAISE EXCEPTION 'injected admission deadlock' USING ERRCODE = '40P01'; END $$";
                await setup.ExecuteNonQueryAsync(cancellationToken);
            }

            return result;
        }

        public override Task CommandFailedAsync(DbCommand command, CommandErrorEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText == PinShare && eventData.Exception is PostgresException postgres)
            {
                if (postgres.SqlState == PostgresErrorCodes.LockNotAvailable)
                    LockTimeouts++;
                if (postgres.SqlState == PostgresErrorCodes.DeadlockDetected)
                    Deadlocks++;
            }

            return Task.CompletedTask;
        }

        public Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (loseCommitAck && LostCommitAcks == 0 && eventData.Context!.ChangeTracker.Entries<AgentTask>().Any())
            {
                LostCommitAcks++;
                throw new NpgsqlException("injected lost task commit acknowledgment", new IOException("connection lost"));
            }

            return Task.CompletedTask;
        }
    }

    private sealed partial class World
    {
        public string ConnectionString => _schema.ConnectionString;

        public async Task<ScheduleDto> CreateDueOneShotDelegateAsync(AdmissionRetryClock clock)
        {
            var fireAt = clock.GetUtcNow().AddMinutes(1);
            var request = new CreateScheduleRequest("One-shot Plan admission", Kind: ScheduleKind.Delegate,
                FireAt: fireAt.UtcDateTime, AcceptSpend: true,
                Delegate: new CreateAgentTaskRequest("Plan the one-shot occurrence", Role: AgentTaskRole.Plan,
                    Workspace: WorkspaceMode.Shared, WorkingDirectory: DelegateScriptRunner.RepoRoot));
            var schedule = await Schedules.CreateAsync(request, CancellationToken.None);
            clock.Advance(TimeSpan.FromMinutes(1));
            return schedule;
        }

        public async Task RunDueOneShotDelegateAsync(Guid scheduleId, CancellationToken ct)
        {
            (await Schedules.ClaimDueAsync(ct)).ShouldBe(1);
            Queue.TryDequeue(out var claim).ShouldBeTrue();
            claim.ScheduleId.ShouldBe(scheduleId);
            claim.FireNumber.ShouldBe(1);
            claim.Manual.ShouldBeFalse();
            await using var scope = _provider.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<ScheduleService>().FireAsync(claim, ct);
        }

        public async Task AssertOneShotDelegatedAsync(Guid scheduleId)
        {
            var fire = (await FiresAsync(scheduleId)).ShouldHaveSingleItem();
            fire.FireNumber.ShouldBe(1);
            fire.Manual.ShouldBeFalse();
            fire.Outcome.ShouldBe(ScheduleFireOutcome.Delegated, fire.Detail);
            fire.CompletedAt.ShouldNotBeNull();
            var task = (await TasksAsync()).ShouldHaveSingleItem();
            fire.CreatedTaskId.ShouldBe(task.Id);
            var schedule = await ReloadScheduleAsync(scheduleId);
            schedule.FireCount.ShouldBe(1);
            schedule.NextFireAt.ShouldBeNull();
        }

        public async Task<AttentionItemDto> MisfireAsync(string scheduleName, CancellationToken ct)
        {
            await using var scope = _provider.CreateAsyncScope();
            var provider = scope.ServiceProvider;
            var attention = new AttentionService(provider.GetRequiredService<AppDbContext>(),
                new AttentionServiceTests.FakeRunnerClient(), provider.GetRequiredService<IOptions<SupervisionSettings>>(),
                provider.GetRequiredService<IOptions<DelegationSettings>>(), provider.GetRequiredService<TimeProvider>(),
                NullLogger<AttentionService>.Instance, schedules: provider.GetRequiredService<IOptions<ScheduleSettings>>());
            var feed = await attention.GetAsync(ct, includeProgressProbe: false);
            return feed.Items.Where(item => item.Kind == AttentionKind.ScheduleMisfired && item.Title == scheduleName).ShouldHaveSingleItem();
        }
    }
}
