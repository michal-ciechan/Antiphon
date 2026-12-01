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

    /// <summary>Starts the sampler on a one-second interval, waits for its first decision and two more ticks, then stops it.</summary>
    private static async Task<(DbRateWindow Window, RecordingLogger<DbRateSampler> Logger)> RunAsync(FakeDatabase database)
    {
        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(o => o
            .UseNpgsql("Host=127.0.0.1;Port=1;Database=never-reached", npgsql => npgsql.SetPostgresVersion(16, 0))
            .AddInterceptors(database.Connections, database));
        await using var provider = services.BuildServiceProvider();
        var window = new DbRateWindow();
        var logger = new RecordingLogger<DbRateSampler>();
        using var sampler = new DbRateSampler(provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new DbRateSettings { IntervalSeconds = 1, UnavailableRecheckMinutes = 60 }),
            window, new DbCommandMetrics(), new DbCallSiteMetrics(), logger);

        await sampler.StartAsync(CancellationToken.None);
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (DateTime.UtcNow < deadline && !Decided())
                await Task.Delay(50);
            Decided().ShouldBeTrue("the first tick decided within 30 s");
            await Task.Delay(TimeSpan.FromSeconds(2.5));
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

    /// <summary>Answers the probe with one bool and fails the counters command; the connection is never opened.</summary>
    private sealed class FakeDatabase(bool probe, Exception? counters) : DbCommandInterceptor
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
                table.Rows.Add(probe);
                return ValueTask.FromResult(InterceptionResult<DbDataReader>.SuppressWithResult(table.CreateDataReader()));
            }

            throw counters ?? new InvalidOperationException("only the probe is expected: " + command.CommandText);
        }
    }

    private sealed class SuppressOpen : DbConnectionInterceptor
    {
        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection, ConnectionEventData eventData,
            InterceptionResult result, CancellationToken cancellationToken = default) => ValueTask.FromResult(InterceptionResult.Suppress());
    }
}
