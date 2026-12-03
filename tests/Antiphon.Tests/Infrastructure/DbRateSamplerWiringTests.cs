using System.Data;
using System.Data.Common;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Supervision;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// GitHub #83 (CARD-2197): the real <see cref="DbRateSampler"/> over a database that is never reached. Interceptors
/// suppress the connection open and answer each command, so the sampler's own wiring is what is tested: a probe
/// that says the extension is missing warns once, marks the window unavailable and sends no counters command on
/// later ticks; a 55000 (not preloaded) counters failure turns sampling off like a missing extension.
/// </summary>
[Category("Unit")]
public class DbRateSamplerWiringTests
{
    [Test]
    public async Task A_missing_extension_warns_once_marks_the_window_unavailable_and_skips_later_ticks()
    {
        var database = new FakeDatabase(probe: false, counters: null);
        var (window, logger) = await RunAsync(database);

        logger.Entries.Count(e => e.Level == LogLevel.Warning).ShouldBe(1, "one warning, not one a tick");
        logger.Entries.ShouldContain(e => e.Level == LogLevel.Warning && e.Message.Contains("pg_stat_statements is not installed"));
        window.Report(60, DateTimeOffset.UtcNow).Unavailable.ShouldBe(DbRateWindow.GapExtension);
        database.Commands.Count.ShouldBe(1, "only the first tick probes; the later ticks wait for the recheck: "
            + string.Join(" | ", database.Commands));
        database.Commands.ShouldAllBe(c => c.Contains("to_regclass"), "no counters command is sent");
    }

    [Test]
    [Arguments("55000", true)]
    [Arguments("XX000", false)]
    public async Task A_counters_failure_turns_sampling_off_only_for_an_extension_state(string sqlState, bool off)
    {
        var database = new FakeDatabase(probe: true, counters: new PostgresException("counters failed", "ERROR", "ERROR", sqlState));
        var (window, logger) = await RunAsync(database);

        var report = window.Report(60, DateTimeOffset.UtcNow);
        if (off)
        {
            report.Unavailable.ShouldBe(DbRateWindow.GapExtension, "55000 (created but not preloaded) means the extension is missing");
            logger.Entries.Count(e => e.Level == LogLevel.Warning).ShouldBe(1);
            database.Commands.Count.ShouldBe(2, "the probe and one counters command, then the ticks wait for the recheck: "
                + string.Join(" | ", database.Commands));
        }
        else
        {
            report.Unavailable.ShouldBeNull("any other failure is a gap, not a missing extension");
            report.Gaps.ShouldNotBeEmpty();
            report.Gaps.ShouldAllBe(g => g.Reason == DbRateWindow.GapUnavailable);
            logger.Entries.ShouldNotContain(e => e.Level == LogLevel.Warning);
        }
    }

    [Test]
    public async Task A_created_but_not_preloaded_extension_fails_the_probe_and_sends_no_counters_command()
    {
        // CARD-2197: the Baseline migration creates the extension, so a managed Postgres without the preload is
        // "created, not preloaded". The probe must say so instead of letting the counters query fail (and EF log it).
        var database = new FakeDatabase(probe: true, counters: new PostgresException("not preloaded", "ERROR", "ERROR", "55000"), preloaded: false);
        var (window, logger) = await RunAsync(database);

        logger.Entries.Count(e => e.Level == LogLevel.Warning).ShouldBe(1);
        window.Report(60, DateTimeOffset.UtcNow).Unavailable.ShouldBe(DbRateWindow.GapExtension);
        database.Commands.ShouldAllBe(c => c.Contains("to_regclass"), "no counters command is sent: " + string.Join(" | ", database.Commands));
    }

    [Test]
    public async Task A_recheck_whose_counters_still_fail_logs_no_resumed_line_and_does_not_warn_again()
    {
        // CARD-2197: the probe passes but the counters query still answers 55000 at the hourly recheck.
        var database = new FakeDatabase(probe: true, counters: new PostgresException("not preloaded", "ERROR", "ERROR", "55000"));
        var clock = new ShiftedClock();
        var (window, logger) = await RunAsync(database, clock);

        database.Commands.Count(c => c.Contains("to_regclass")).ShouldBe(2, "the first tick and the recheck probe: " + string.Join(" | ", database.Commands));
        logger.Entries.ShouldNotContain(e => e.Message.Contains("resumed"), "sampling never resumed");
        logger.Entries.Count(e => e.Level == LogLevel.Warning).ShouldBe(1, "one warning, not one an hour");
        window.Report(60, DateTimeOffset.UtcNow).Unavailable.ShouldBe(DbRateWindow.GapExtension);
    }

    [Test]
    public async Task Live_token_cancellation_records_a_gap_and_samples_again()
    {
        var watchdog = TimeSpan.FromSeconds(5);
        var clock = new SamplerClock();
        var nextRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var deadline = new CancellationTokenSource();
        deadline.Cancel();
        var countersReads = 0;
        var database = new FakeDatabase(probe: true,
            counters: new TaskCanceledException("private counters deadline detail", null, deadline.Token),
            onCountersRead: () =>
            {
                if (Interlocked.Increment(ref countersReads) == 2)
                    nextRead.TrySetResult();
            });
        await using var provider = CreateProvider(database);
        // Initialize EF metadata before timing the worker's response to the intercepted deadline.
        await using (var scope = provider.CreateAsyncScope())
            _ = scope.ServiceProvider.GetRequiredService<AppDbContext>().Model;
        var window = new DbRateWindow();
        var logger = new RecordingLogger<DbRateSampler>();
        using var sampler = CreateSampler(provider, window, logger, clock);

        await sampler.StartAsync(CancellationToken.None);
        var execution = sampler.ExecuteTask!;
        try
        {
            var first = await Task.WhenAny(execution, clock.TimerArmed.Task).WaitAsync(watchdog);
            first.ShouldBeSameAs(clock.TimerArmed.Task,
                $"the sampler should arm its next tick after the counters deadline; worker status was {execution.Status}");

            var report = window.Report(60, DateTimeOffset.UtcNow);
            report.Unavailable.ShouldBeNull();
            report.Gaps.ShouldHaveSingleItem().Reason.ShouldBe(DbRateWindow.GapUnavailable);
            logger.Entries.ShouldHaveSingleItem().Message.ShouldBe($"Database rate sample gap ({DbRateWindow.GapUnavailable})");
            Volatile.Read(ref countersReads).ShouldBe(1, "recovery waits for the next scheduled tick");

            clock.Advance(TimeSpan.FromSeconds(1));
            var second = await Task.WhenAny(execution, nextRead.Task).WaitAsync(watchdog);
            second.ShouldBeSameAs(nextRead.Task, "the next tick should read counters again");
            execution.IsCompleted.ShouldBeFalse("sampling should stay active until the host stops it");
        }
        finally
        {
            using var stopDeadline = new CancellationTokenSource(watchdog);
            await sampler.StopAsync(stopDeadline.Token);
            execution.IsCompleted.ShouldBeTrue("the sampler should join on stop");
        }
        execution.IsCompletedSuccessfully.ShouldBeTrue("owning-token cancellation should stop normally");
    }

    /// <summary>
    /// Starts the sampler on a one-second interval, waits for its first decision and two more ticks, then stops it.
    /// With a clock, it then moves the clock past the recheck and waits for two more ticks.
    /// </summary>
    private static async Task<(DbRateWindow Window, RecordingLogger<DbRateSampler> Logger)> RunAsync(FakeDatabase database, ShiftedClock? clock = null)
    {
        await using var provider = CreateProvider(database);
        var window = new DbRateWindow();
        var logger = new RecordingLogger<DbRateSampler>();
        using var sampler = CreateSampler(provider, window, logger, clock);

        await sampler.StartAsync(CancellationToken.None);
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (DateTime.UtcNow < deadline && !Decided())
                await Task.Delay(50);
            Decided().ShouldBeTrue("the first tick decided within 30 s");
            await Task.Delay(TimeSpan.FromSeconds(2.5));
            if (clock is not null)
            {
                clock.Offset = TimeSpan.FromMinutes(61);
                await Task.Delay(TimeSpan.FromSeconds(2.5));
            }
        }
        finally
        {
            await sampler.StopAsync(CancellationToken.None);
        }

        return (window, logger);

        bool Decided()
        {
            lock (logger.Entries)
                return logger.Entries.Count > 0;
        }
    }

    private static ServiceProvider CreateProvider(FakeDatabase database)
    {
        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(o => o
            .UseNpgsql("Host=127.0.0.1;Port=1;Database=never-reached", npgsql => npgsql.SetPostgresVersion(16, 0))
            .AddInterceptors(database.Connections, database));
        return services.BuildServiceProvider();
    }

    private static DbRateSampler CreateSampler(ServiceProvider provider, DbRateWindow window,
        RecordingLogger<DbRateSampler> logger, TimeProvider? clock) =>
        new(provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new DbRateSettings { IntervalSeconds = 1, UnavailableRecheckMinutes = 60 }),
            window, new DbCommandMetrics(), new DbCallSiteMetrics(), logger, clock);

    private sealed class SamplerClock : FakeTimeProvider
    {
        public TaskCompletionSource TimerArmed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            TimerArmed.TrySetResult();
            return timer;
        }
    }

    private sealed class ShiftedClock : TimeProvider
    {
        private long _offsetTicks;

        public TimeSpan Offset
        {
            get => TimeSpan.FromTicks(Interlocked.Read(ref _offsetTicks));
            set => Interlocked.Exchange(ref _offsetTicks, value.Ticks);
        }

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Offset;
    }

    /// <summary>
    /// Answers the probe with one bool and fails the counters command; the connection is never opened. A probe that
    /// asks whether the library is preloaded (<c>pg_stat_statements.max</c> is defined) also needs <paramref name="preloaded"/>.
    /// </summary>
    private sealed class FakeDatabase(bool probe, Exception? counters, bool preloaded = true, Action? onCountersRead = null)
        : DbCommandInterceptor
    {
        private readonly List<string> _commands = [];

        public SuppressOpen Connections { get; } = new();

        public IReadOnlyList<string> Commands
        {
            get { lock (_commands) return _commands.ToList(); }
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            lock (_commands)
                _commands.Add(command.CommandText);
            if (command.CommandText.Contains("to_regclass", StringComparison.Ordinal))
            {
                var table = new DataTable();
                table.Columns.Add("Value", typeof(bool));
                table.Rows.Add(probe && (preloaded || !command.CommandText.Contains("pg_stat_statements.max", StringComparison.Ordinal)));
                return ValueTask.FromResult(InterceptionResult<DbDataReader>.SuppressWithResult(table.CreateDataReader()));
            }

            onCountersRead?.Invoke();
            throw counters ?? new InvalidOperationException("only the probe is expected: " + command.CommandText);
        }
    }

    private sealed class SuppressOpen : DbConnectionInterceptor
    {
        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection, ConnectionEventData eventData,
            InterceptionResult result, CancellationToken cancellationToken = default) => ValueTask.FromResult(InterceptionResult.Suppress());
    }
}
