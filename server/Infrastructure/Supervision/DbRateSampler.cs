using Antiphon.Server.Application.Core;
using System.Text;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Antiphon.Server.Infrastructure.Supervision;

/// <summary>
/// One <c>pg_stat_statements</c> sample a minute, in memory only. A failed tick records a gap and
/// does not retry. A missing extension turns sampling off, with one warning, until an hourly recheck
/// (<see cref="DbRateAvailability"/>, GitHub #83). The exception text is not logged: it can carry a connection string.
/// </summary>
public sealed class DbRateSampler : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly DbRateSettings _settings;
    private readonly DbRateWindow _window;
    private readonly DbCommandMetrics _commands;
    private readonly DbCallSiteMetrics _sites;
    private readonly ILogger<DbRateSampler> _logger;
    private readonly string _countersSql;
    private readonly string _textSql;
    private readonly DbRateAvailability _availability;
    private readonly TimeProvider _clock;

    public DbRateSampler(
        IServiceScopeFactory scopes,
        IOptions<DbRateSettings> settings,
        DbRateWindow window,
        DbCommandMetrics commands,
        DbCallSiteMetrics sites,
        ILogger<DbRateSampler> logger,
        TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        _scopes = scopes;
        _settings = settings.Value;
        _window = window;
        _commands = commands;
        _sites = sites;
        _logger = logger;
        var (counters, text) = PgStatStatementsSql.Split(PgStatStatementsSql.Load());
        _countersSql = "-- rt.diag.pgss\n" + counters;
        _textSql = "-- rt.diag.pgss\n" + text;
        _availability = new DbRateAvailability(_settings.UnavailableRecheckOrDefault);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_settings.Enabled) return;
        try
        {
            await SampleAsync(stoppingToken);
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(_settings.IntervalSecondsOrDefault), _clock);
            while (await timer.WaitForNextTickAsync(stoppingToken))
                await SampleAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private async Task SampleAsync(CancellationToken ct)
    {
        var now = _clock.GetUtcNow();
        var tick = _availability.Next(now);
        if (tick == DbRateTick.Skip)
            return;
        try
        {
            await using var scope = _scopes.CreateAsyncScope();
            using var passCost = BackgroundCosts.Start(scope.ServiceProvider, nameof(DbRateSampler));
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Database.SetCommandTimeout(5);
            if (tick == DbRateTick.Probe)
            {
                // A query that cannot fail, so a missing or not preloaded extension costs no logged command error
                // (CARD-2197: the Baseline migration creates the extension, so "created but not preloaded" is common).
                var installed = await db.Database.SqlQueryRaw<bool>(ProbeSql).ToListAsync(ct);
                if (installed is not [true])
                {
                    TurnOff(now);
                    return;
                }
            }

            var rows = await db.Database.SqlQueryRaw<PgssCounterRow>(_countersSql).ToListAsync(ct);
            // On only once the counters answer, so a probe that passes over a counters query that still
            // fails (55000) neither logs a false "resumed" line nor warns again (CARD-2197).
            if (tick == DbRateTick.Probe && _availability.TurnOn())
            {
                _window.SetUnavailable(null);
                _logger.LogInformation("pg_stat_statements is available; database rate sampling resumed");
            }
            if (rows.Count == 0)
            {
                Gap(DbRateWindow.GapExtension);
                return;
            }
            var snapshot = PgStatStatementsSql.ToSnapshot(rows);
            var missing = new List<long>();
            foreach (var row in snapshot.Rows)
                if (!_window.KnowsLabel(row.QueryId)) missing.Add(row.QueryId);
            IReadOnlyDictionary<long, string>? texts = null;
            if (missing.Count > 0)
            {
                try { texts = await ReadTextsAsync(db, missing, ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) { _logger.LogInformation("Database rate text read skipped ({Reason})", Reason(ex)); }
            }
            _window.Observe(DateTimeOffset.UtcNow, snapshot, texts, Process());
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            var reason = Reason(ex);
            if (reason == DbRateWindow.GapExtension)
                TurnOff(now);
            else
                Gap(reason);
        }
    }

    /// <summary>
    /// Created and preloaded: <c>pg_stat_statements.max</c> is defined only when the library was loaded through
    /// <c>shared_preload_libraries</c>, so a created but not preloaded extension (55000) answers false here
    /// instead of failing the counters query (CARD-2197). Readable without superuser, unlike the preload list.
    /// </summary>
    private const string ProbeSql = "-- rt.diag.pgss\nSELECT (to_regclass('pg_stat_statements_info') IS NOT NULL AND to_regprocedure('pg_stat_statements(boolean)') IS NOT NULL AND current_setting('pg_stat_statements.max', true) IS NOT NULL) AS \"Value\"";

    /// <summary>Stops sampling until the next recheck, with one warning when it was running (GitHub #83).</summary>
    private void TurnOff(DateTimeOffset now)
    {
        if (!_availability.TurnOff(now))
            return;
        _window.SetUnavailable(DbRateWindow.GapExtension);
        _logger.LogWarning(
            "pg_stat_statements is not installed; database rate sampling is off and is rechecked every {Minutes} minutes. It needs shared_preload_libraries = pg_stat_statements and CREATE EXTENSION pg_stat_statements",
            _settings.UnavailableRecheckOrDefault.TotalMinutes);
    }

    private async Task<Dictionary<long, string>> ReadTextsAsync(AppDbContext db, List<long> ids, CancellationToken ct)
    {
        var sql = PgStatStatementsSql.WithIds(_textSql, ids);
        var rows = await db.Database.SqlQueryRaw<PgssTextRow>(sql).ToListAsync(ct);
        var texts = new Dictionary<long, string>(rows.Count);
        foreach (var row in rows)
        {
            if (string.IsNullOrEmpty(row.QueryId) || string.IsNullOrEmpty(row.QueryB64)) continue;
            if (!long.TryParse(row.QueryId, out var id)) continue;
            try
            {
                texts[id] = Encoding.UTF8.GetString(Convert.FromBase64String(row.QueryB64));
            }
            catch (FormatException) { }
        }
        return texts;
    }

    private ProcessSample Process()
    {
        var commands = _commands.Read();
        var sites = _sites.Read();
        return new ProcessSample(commands.Total, commands.Untagged,
            sites.Begin, sites.Commit, sites.Rollback, sites.Savepoint, sites.Release,
            sites.Unknown, sites.Overflow, sites.Sites);
    }

    private void Gap(string reason)
    {
        _window.RecordGap(DateTimeOffset.UtcNow, reason);
        _logger.LogInformation("Database rate sample gap ({Reason})", reason);
    }

    private static string Reason(Exception ex)
    {
        for (var cursor = ex; cursor is not null; cursor = cursor.InnerException)
            if (cursor is PostgresException pg && pg.SqlState is "42883" or "42P01" or "55000")
                return DbRateWindow.GapExtension;
        return DbRateWindow.GapUnavailable;
    }
}

/// <summary>What the sampler does on a tick: sample, check that the extension is there first, or nothing.</summary>
public enum DbRateTick
{
    Sample,
    Probe,
    Skip,
}

/// <summary>
/// Whether <c>pg_stat_statements</c> is there to sample (GitHub #83). The first tick checks; a missing
/// extension turns sampling off until a recheck after <paramref name="recheck"/>, instead of a failed
/// query and a gap every minute.
/// </summary>
public sealed class DbRateAvailability(TimeSpan recheck)
{
    private DateTimeOffset? _offUntil;
    private bool _checked;

    public bool IsOff => _offUntil is not null;

    public DbRateTick Next(DateTimeOffset now) => _offUntil is { } until
        ? now < until ? DbRateTick.Skip : DbRateTick.Probe
        : _checked ? DbRateTick.Sample : DbRateTick.Probe;

    /// <summary>Off until the next recheck; true when sampling was on (the caller warns once).</summary>
    public bool TurnOff(DateTimeOffset now)
    {
        var wasOn = _offUntil is null;
        _offUntil = now + recheck;
        _checked = true;
        return wasOn;
    }

    /// <summary>On; true when sampling was off (the caller notes it resumed).</summary>
    public bool TurnOn()
    {
        var wasOff = _offUntil is not null;
        _offUntil = null;
        _checked = true;
        return wasOff;
    }
}
