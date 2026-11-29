using Antiphon.Resilience;
using Antiphon.Server.Infrastructure.Resilience;
using Antiphon.Tests.TestHelpers;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class PostgresIdleTransactionTests
{
    [Test]
    [Timeout(20_000)]
    public async Task postgres_terminates_an_idle_transaction_and_the_failure_is_retryable(CancellationToken ct)
    {
        var raw = TestDbFixture.ConnectionString;
        var protectedConnection = new NpgsqlConnectionStringBuilder(raw)
        {
            Options = "-c idle_in_transaction_session_timeout=2s"
        }.ConnectionString;
        await using var session = new NpgsqlConnection(protectedConnection);
        await using var observer = new NpgsqlConnection(raw);
        await session.OpenAsync(ct);
        await observer.OpenAsync(ct);

        await using var transaction = await session.BeginTransactionAsync(ct);
        await using var activity = new NpgsqlCommand("SELECT 1", session, transaction);
        await activity.ExecuteScalarAsync(ct);

        await using var stillConnected = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE pid = $1)", observer);
        stillConnected.Parameters.AddWithValue(session.ProcessID);
        using var expiry = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while ((bool)(await stillConnected.ExecuteScalarAsync(ct))! && !expiry.IsCancellationRequested)
            await Task.Delay(TimeSpan.FromMilliseconds(100), ct);
        expiry.IsCancellationRequested.ShouldBeFalse("PostgreSQL did not terminate the idle session");

        var error = await Should.ThrowAsync<PostgresException>(() => activity.ExecuteScalarAsync(ct));
        error.SqlState.ShouldBe(PostgresErrorCodes.IdleInTransactionSessionTimeout);
        NpgsqlTransientFailureClassifier.IsRetryable(error, new ResilienceSettings(), ct).ShouldBeTrue();
    }
}
