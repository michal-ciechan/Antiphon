using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure;

namespace Antiphon.Postgres;

/// <summary>One PostgreSQL connection configuration shared by pool and direct-connection consumers.</summary>
public sealed class PostgresConnection
{
    public const int ServerKeepaliveIdleSeconds = 30;
    public const int ServerKeepaliveIntervalSeconds = 10;
    public const int ServerKeepaliveProbeCount = 3;

    private const int ClientKeepaliveIntervalSeconds = 5;
    private const int MaximumTimeoutSeconds = int.MaxValue / 1000;

    private static readonly string[] TimeoutNames = ["idle_in_transaction_session_timeout", "lock_timeout"];
    private static readonly string[] TcpOptionNames =
        [.. TimeoutNames, "tcp_keepalives_idle", "tcp_keepalives_interval", "tcp_keepalives_count"];

    private readonly bool _clientTcp;
    private readonly bool _serverTcp;
    private readonly int _idleTimeoutSeconds;
    private readonly int _lockTimeoutSeconds;

    private PostgresConnection(string name, string? connectionString, bool clientTcp, bool serverTcp,
        int idleTimeoutSeconds, int lockTimeoutSeconds)
    {
        Name = name;
        ConnectionString = connectionString;
        _clientTcp = clientTcp;
        _serverTcp = serverTcp;
        _idleTimeoutSeconds = idleTimeoutSeconds;
        _lockTimeoutSeconds = lockTimeoutSeconds;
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

        var hosts = (builder.Host ?? "").Split(',', StringSplitOptions.TrimEntries);
        var tcpHosts = hosts.Count(host => !Path.IsPathRooted(host) && !host.StartsWith('@'));
        // Npgsql applies the same socket options to every endpoint. A source with a Unix socket
        // cannot set client TCP options. Backend options still apply to its TCP peers.
        var clientTcp = tcpHosts == hosts.Length;
        var serverTcp = tcpHosts > 0;
        // A protocol ping can restart PostgreSQL's idle-in-transaction timer.
        builder.KeepAlive = 0;
        builder.TcpKeepAlive = clientTcp;
        builder.TcpKeepAliveTime = clientTcp ? ServerKeepaliveIdleSeconds : 0;
        builder.TcpKeepAliveInterval = clientTcp ? ClientKeepaliveIntervalSeconds : 0;

        var policy = FormattableString.Invariant(
            $"-c idle_in_transaction_session_timeout={idle}s -c lock_timeout={lockTimeout}s");
        if (serverTcp)
        {
            policy += FormattableString.Invariant(
                $" -c tcp_keepalives_idle={ServerKeepaliveIdleSeconds} -c tcp_keepalives_interval={ServerKeepaliveIntervalSeconds} -c tcp_keepalives_count={ServerKeepaliveProbeCount}");
        }
        if (!PostgresStartupOptions.TryAppend(builder.Options, policy,
                serverTcp ? TcpOptionNames : TimeoutNames, out var applied))
        {
            throw new ArgumentException($"PostgreSQL source {name} has malformed Options that conflict with the connection policy.");
        }

        builder.Options = applied;
        return new PostgresConnection(name, builder.ConnectionString, clientTcp, serverTcp, idle, lockTimeout);
    }

    public NpgsqlConnection CreateConnection() => new(ConnectionString);

    public void LogSettings(ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(ConnectionString))
            return;

        logger.LogInformation(
            "PostgreSQL source {Source} uses Npgsql TCP keepalive {TcpKeepalive}, idle {TcpKeepaliveIdleSeconds}s, interval {TcpKeepaliveIntervalSeconds}s. PostgreSQL TCP keepalive idle {ServerKeepaliveIdleSeconds}s, interval {ServerKeepaliveIntervalSeconds}s, count {ServerKeepaliveProbeCount}. Session idle-in-transaction timeout {IdleInTransactionTimeoutSeconds}s, lock timeout {LockTimeoutSeconds}s",
            Name, _clientTcp, _clientTcp ? ServerKeepaliveIdleSeconds : 0,
            _clientTcp ? ClientKeepaliveIntervalSeconds : 0,
            _serverTcp ? ServerKeepaliveIdleSeconds : 0, _serverTcp ? ServerKeepaliveIntervalSeconds : 0,
            _serverTcp ? ServerKeepaliveProbeCount : 0, _idleTimeoutSeconds, _lockTimeoutSeconds);
    }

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
}
