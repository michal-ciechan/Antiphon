using System.Net.Sockets;
using System.Reflection;
using Antiphon.Postgres;
using Antiphon.Resilience;
using Antiphon.Server.Infrastructure.Resilience;
using Antiphon.Tests.TestHelpers;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
[Category("Slow")]
public sealed class PostgresIdleTransactionTests
{
    [Test]
    [Timeout(45_000)]
    public async Task default_lock_wait_survives_the_old_limit_and_an_opt_in_still_raises_55P03(CancellationToken ct)
    {
        await using var database = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var locker = new NpgsqlConnection(database.ConnectionString);
        await using var defaultSession = PostgresConnection.Create("default", database.ConnectionString).CreateConnection();
        await using var limitedSession = PostgresConnection.Create("limited", database.ConnectionString,
            new PostgresConnectionSettings { LockTimeoutSeconds = 2 }).CreateConnection();
        await locker.OpenAsync(ct);
        await defaultSession.OpenAsync(ct);
        await limitedSession.OpenAsync(ct);
        await using (var create = new NpgsqlCommand("CREATE TABLE lock_policy_witness (id integer); INSERT INTO lock_policy_witness VALUES (1)", locker))
            await create.ExecuteNonQueryAsync(ct);

        await using var transaction = await locker.BeginTransactionAsync(ct);
        const string claim = "SELECT id FROM lock_policy_witness WHERE id = 1 FOR UPDATE";
        await using (var takeLock = new NpgsqlCommand(claim, locker, transaction))
            await takeLock.ExecuteScalarAsync(ct);

        await using var wait = new NpgsqlCommand(claim, defaultSession);
        await using var limited = new NpgsqlCommand(claim, limitedSession);
        var pending = wait.ExecuteScalarAsync(ct);
        try
        {
            var failure = await Should.ThrowAsync<PostgresException>(() => limited.ExecuteScalarAsync(ct));
            failure.SqlState.ShouldBe("55P03");
            await using var blocked = new NpgsqlCommand("SELECT $1 = ANY(pg_blocking_pids($2))", locker, transaction);
            blocked.Parameters.AddWithValue(locker.ProcessID);
            blocked.Parameters.AddWithValue(defaultSession.ProcessID);
            (await blocked.ExecuteScalarAsync(ct)).ShouldBe(true);
            // The opt-in has already waited for two seconds. Keep the default claim blocked
            // beyond the former 20-second limit and within the 30-second command timeout.
            await Task.Delay(TimeSpan.FromSeconds(20), ct);
        }
        finally
        {
            await transaction.RollbackAsync(CancellationToken.None);
            (await pending).ShouldBe(1);
        }
    }

    [Test]
    [Timeout(10_000)]
    public async Task tcp_fallback_after_a_unix_endpoint_uses_client_keepalive(CancellationToken ct)
    {
        var tcp = new NpgsqlConnectionStringBuilder(TestDbFixture.ConnectionString);
        var mixed = new NpgsqlConnectionStringBuilder(tcp.ConnectionString)
        {
            Host = $"/tmp/c2118-{Guid.NewGuid():N},{tcp.Host}",
            LoadBalanceHosts = false
        };
        await using var connection = PostgresConnection.Create("mixed hosts", mixed.ConnectionString).CreateConnection();
        await connection.OpenAsync(ct);

        var connector = typeof(NpgsqlConnection).GetProperty("Connector", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.GetValue(connection) ?? throw new InvalidOperationException("Npgsql connector missing");
        var socket = connector.GetType().GetField("_socket", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.GetValue(connector).ShouldBeOfType<Socket>() ?? throw new InvalidOperationException("Npgsql socket missing");
        socket.RemoteEndPoint.ShouldBeOfType<System.Net.IPEndPoint>();
        ((int)socket.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive)!).ShouldNotBe(0); // on: Linux and Windows answer 1, macOS the flag SO_KEEPALIVE (8)
    }

    [Test]
    [Timeout(20_000)]
    public async Task postgres_terminates_an_idle_transaction_and_the_failure_is_retryable(CancellationToken ct)
    {
        var raw = TestDbFixture.ConnectionString;
        var source = PostgresConnection.Create("idle transaction witness", raw,
            new PostgresConnectionSettings { IdleInTransactionTimeoutSeconds = 2 });
        await using var session = source.CreateConnection();
        await using var observer = new NpgsqlConnection(raw);
        await session.OpenAsync(ct);
        await observer.OpenAsync(ct);

        await using var transaction = await session.BeginTransactionAsync(ct);
        await using var activity = new NpgsqlCommand("SELECT 1", session, transaction);
        await activity.ExecuteScalarAsync(ct);

        var idleBackendPid = session.ProcessID;
        await using var stillConnected = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE pid = $1)", observer);
        stillConnected.Parameters.AddWithValue(idleBackendPid);
        using var expiry = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while ((bool)(await stillConnected.ExecuteScalarAsync(ct))! && !expiry.IsCancellationRequested)
            await Task.Delay(TimeSpan.FromMilliseconds(100), ct);
        expiry.IsCancellationRequested.ShouldBeFalse("PostgreSQL did not terminate the idle session");

        var error = await Should.ThrowAsync<NpgsqlException>(() => activity.ExecuteScalarAsync(ct));
        PostgresException? serverError = null;
        var transportFailure = false;
        for (Exception? cause = error; cause is not null; cause = cause.InnerException)
        {
            if (cause is PostgresException postgres)
            {
                serverError = postgres;
                break;
            }
            transportFailure |= cause is IOException or SocketException;
        }

        // The socket can close before Npgsql reads the server's termination error.
        if (serverError is not null)
            serverError.SqlState.ShouldBeOneOf("25P03", "57P01");
        else
            transportFailure.ShouldBeTrue($"Expected an I/O or socket failure after backend termination. {error}");
        NpgsqlTransientFailureClassifier.IsRetryable(error, new ResilienceSettings(), ct)
            .ShouldBeTrue($"Expected a retryable failure after backend termination. {error}");

        await using var retrySession = source.CreateConnection();
        await retrySession.OpenAsync(ct);
        retrySession.ProcessID.ShouldNotBe(idleBackendPid);
        await using var retryActivity = new NpgsqlCommand(activity.CommandText, retrySession);
        (await retryActivity.ExecuteScalarAsync(ct)).ShouldBe(1);
    }
}
