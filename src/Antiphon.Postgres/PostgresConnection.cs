using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure;

namespace Antiphon.Postgres;

/// <summary>One PostgreSQL connection configuration shared by pool and direct-connection consumers.</summary>
public sealed class PostgresConnection
{
    public const int MigrationCommandTimeoutSeconds = 120;
    public const int FallbackCommandTimeoutSeconds = MigrationCommandTimeoutSeconds;
    public const int ServerKeepaliveIdleSeconds = 30;
    public const int ServerKeepaliveIntervalSeconds = 10;
    public const int ServerKeepaliveProbeCount = 3;

    private const int ClientKeepaliveIntervalSeconds = 5;
    private const int MaximumTimeoutSeconds = int.MaxValue / 1000;

    private static readonly string[] TimeoutNames = ["idle_in_transaction_session_timeout", "lock_timeout"];
    private static readonly string[] TcpOptionNames =
        [.. TimeoutNames, "tcp_keepalives_idle", "tcp_keepalives_interval", "tcp_keepalives_count"];

    private readonly bool _tcp;
    private readonly bool _explicitClientTimers;
    private readonly int _idleTimeoutSeconds;
    private readonly int _lockTimeoutSeconds;
    private readonly bool _usedCommandTimeoutFallback;

    private PostgresConnection(string name, string? connectionString, bool tcp, bool explicitClientTimers,
        int idleTimeoutSeconds, int lockTimeoutSeconds, bool usedCommandTimeoutFallback = false)
    {
        Name = name;
        ConnectionString = connectionString;
        _tcp = tcp;
        _explicitClientTimers = explicitClientTimers;
        _idleTimeoutSeconds = idleTimeoutSeconds;
        _lockTimeoutSeconds = lockTimeoutSeconds;
        _usedCommandTimeoutFallback = usedCommandTimeoutFallback;
    }

    public string Name { get; }
    public string? ConnectionString { get; }

    public static PostgresConnection Create(string name, string? connectionString,
        PostgresConnectionSettings? settings = null, Action<NpgsqlConnectionStringBuilder>? configure = null)
    {
        settings ??= new PostgresConnectionSettings();
        var idle = settings.IdleInTransactionTimeoutSeconds;
        var lockTimeout = settings.LockTimeoutSeconds;
        ValidateTimeout(idle, nameof(settings.IdleInTransactionTimeoutSeconds));
        ValidateTimeout(lockTimeout, nameof(settings.LockTimeoutSeconds), minimum: 0);
        if (string.IsNullOrWhiteSpace(connectionString))
            return new PostgresConnection(name, connectionString, false, false, idle, lockTimeout);

        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        builder.Options ??= Environment.GetEnvironmentVariable("PGOPTIONS");
        configure?.Invoke(builder);
        var useCommandTimeoutFallback = lockTimeout == 0 && builder.CommandTimeout == 0;
        if (useCommandTimeoutFallback)
            builder.CommandTimeout = FallbackCommandTimeoutSeconds;

        var hosts = (builder.Host ?? "").Split(',', StringSplitOptions.TrimEntries);
        var tcpHosts = hosts.Count(host => !Path.IsPathRooted(host) && !host.StartsWith('@'));
        var hasTcp = tcpHosts > 0;
        // Npgsql 9 sets client TCP timers even on Unix sockets, where those options fail.
        // Mixed lists enable keepalive on TCP peers using the client OS timers. PostgreSQL
        // applies its configured timers to those TCP peers independently.
        var explicitClientTimers = tcpHosts == hosts.Length;
        // A protocol ping can restart PostgreSQL's idle-in-transaction timer.
        builder.KeepAlive = 0;
        builder.TcpKeepAlive = hasTcp;
        builder.TcpKeepAliveTime = explicitClientTimers ? ServerKeepaliveIdleSeconds : 0;
        builder.TcpKeepAliveInterval = explicitClientTimers ? ClientKeepaliveIntervalSeconds : 0;

        var policy = FormattableString.Invariant(
            $"-c idle_in_transaction_session_timeout={idle}s -c lock_timeout={lockTimeout}s");
        if (hasTcp)
        {
            policy += FormattableString.Invariant(
                $" -c tcp_keepalives_idle={ServerKeepaliveIdleSeconds} -c tcp_keepalives_interval={ServerKeepaliveIntervalSeconds} -c tcp_keepalives_count={ServerKeepaliveProbeCount}");
        }
        if (!PostgresStartupOptions.TryAppend(builder.Options, policy,
                hasTcp ? TcpOptionNames : TimeoutNames, out var applied))
        {
            throw new ArgumentException($"PostgreSQL source {name} has malformed Options that conflict with the connection policy.");
        }

        builder.Options = applied;
        return new PostgresConnection(name, builder.ConnectionString, hasTcp, explicitClientTimers, idle, lockTimeout,
            useCommandTimeoutFallback);
    }

    public NpgsqlConnection CreateConnection() => new(ConnectionString);

    public static async Task ConfigureMigrationsAsync(DatabaseFacade database, string name,
        PostgresConnectionSettings settings, ILogger logger,
        Action<NpgsqlConnectionStringBuilder>? configure = null, CancellationToken cancellationToken = default)
    {
        var effective = (NpgsqlConnection)database.GetDbConnection();
        var source = Create(name, database.GetConnectionString(), settings.ForMigrations(), connection =>
        {
            configure?.Invoke(connection);
            connection.CommandTimeout = MigrationCommandTimeoutSeconds;
            connection.Pooling = false;
            connection.Multiplexing = false;
        });
        if (string.IsNullOrWhiteSpace(source.ConnectionString))
            throw new InvalidOperationException($"PostgreSQL source {name} has no effective migration connection.");

        // Cloning preserves the resolved target and the connection's authentication details.
        var migration = await effective.CloneWithAsync(source.ConnectionString, cancellationToken);
        database.SetDbConnection(migration, contextOwnsConnection: true);
        database.SetCommandTimeout(MigrationCommandTimeoutSeconds);
        source.LogSettings(logger);
    }

    public void LogSettings(ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(ConnectionString))
            return;

        logger.LogInformation(
            "PostgreSQL source {Source} uses Npgsql TCP keepalive {TcpKeepalive}, idle {TcpKeepaliveIdleSeconds}s, interval {TcpKeepaliveIntervalSeconds}s (zero uses OS timers when enabled). Configured PostgreSQL TCP keepalive idle {ServerKeepaliveIdleSeconds}s, interval {ServerKeepaliveIntervalSeconds}s, count {ServerKeepaliveProbeCount}. Windows PostgreSQL reports tcp_keepalives_count as zero. Session idle-in-transaction timeout {IdleInTransactionTimeoutSeconds}s, lock timeout {LockTimeoutSeconds}s",
            Name, _tcp, _explicitClientTimers ? ServerKeepaliveIdleSeconds : 0,
            _explicitClientTimers ? ClientKeepaliveIntervalSeconds : 0,
            _tcp ? ServerKeepaliveIdleSeconds : 0, _tcp ? ServerKeepaliveIntervalSeconds : 0,
            _tcp ? ServerKeepaliveProbeCount : 0, _idleTimeoutSeconds, _lockTimeoutSeconds);
    }

    public static bool LogConfiguredSources(IEnumerable<PostgresConnection> sources, ILogger logger)
    {
        var usedFallback = false;
        foreach (var source in sources)
        {
            source.LogSettings(logger);
            usedFallback |= source._usedCommandTimeoutFallback;
        }
        if (usedFallback)
            LogCommandTimeoutFallback(logger);
        return usedFallback;
    }

    public static void LogCommandTimeoutFallback(ILogger logger) =>
        logger.LogWarning(
            "PostgreSQL replaced an unbounded command timeout with a {CommandTimeoutSeconds}-second budget",
            FallbackCommandTimeoutSeconds);

    private static void ValidateTimeout(int seconds, string name, int minimum = 1)
    {
        if (seconds < minimum || seconds > MaximumTimeoutSeconds)
            throw new ArgumentOutOfRangeException(name, $"Postgres:{name} must be between {minimum} and {MaximumTimeoutSeconds} seconds.");
    }
}

public static class PostgresConnectionRegistration
{
    public static PostgresConnection AddPostgresConnection(this IServiceCollection services, string name,
        string? connectionString, PostgresConnectionSettings settings,
        Action<NpgsqlConnectionStringBuilder>? configure = null)
    {
        var source = PostgresConnection.Create(name, connectionString, settings, configure);
        services.AddSingleton(source);
        return source;
    }

    public static DbContextOptionsBuilder UseAntiphonPostgres(this DbContextOptionsBuilder options,
        PostgresConnection source, Action<NpgsqlDbContextOptionsBuilder>? configure = null) =>
        options.UseNpgsql(source.ConnectionString, configure);

    public static DbContextOptionsBuilder UseAntiphonPostgresForDesignTimeMigrations(this DbContextOptionsBuilder options,
        string name, string defaultConnectionString, PostgresConnectionSettings settings, Action<PostgresConnection> logSettings)
    {
        var policy = settings.ForMigrations();
        var source = PostgresConnection.Create(name, defaultConnectionString, policy);
        logSettings(source);
        return options.UseAntiphonPostgres(source, npgsql => npgsql.CommandTimeout(PostgresConnection.MigrationCommandTimeoutSeconds))
            .AddInterceptors(new DesignTimeMigrationConnectionPolicy(name, policy, logSettings));
    }

    private sealed class DesignTimeMigrationConnectionPolicy(
        string name, PostgresConnectionSettings policy, Action<PostgresConnection> logSettings) : DbConnectionInterceptor
    {
        public override InterceptionResult ConnectionOpening(DbConnection connection, ConnectionEventData eventData,
            InterceptionResult result)
        {
            ApplyPolicy(connection, eventData);
            return result;
        }

        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection,
            ConnectionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            ApplyPolicy(connection, eventData);
            return ValueTask.FromResult(result);
        }

        private void ApplyPolicy(DbConnection connection, ConnectionEventData eventData)
        {
            // EF's database update --connection replaces the factory string after context creation.
            // Keep the relational string in sync so Npgsql's existence and admin probes inherit the policy.
            var database = eventData.Context?.Database;
            if (database is not null && ReferenceEquals(database.GetDbConnection(), connection))
            {
                var current = database.GetConnectionString();
                var source = PostgresConnection.Create(name, current, policy);
                if (source.ConnectionString != current)
                {
                    database.SetConnectionString(source.ConnectionString);
                    logSettings(source);
                }
            }
        }
    }
}
