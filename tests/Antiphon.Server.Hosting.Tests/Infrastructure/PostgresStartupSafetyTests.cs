using System.Globalization;
using Antiphon.Postgres;
using Antiphon.Tests.TestHelpers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
[Category("Slow")]
[NotInParallel("PostgresStartupSafety")]
public sealed class PostgresStartupSafetyTests
{
    [Test]
    public void unbounded_commands_get_a_finite_budget_when_session_lock_timeout_is_disabled()
    {
        const string unbounded = "Host=localhost;Command Timeout=0";
        var fallback = PostgresConnection.Create("fallback", unbounded);
        var defaults = PostgresConnection.Create("default", "Host=localhost");
        var lockBounded = PostgresConnection.Create("lock bounded", unbounded,
            new PostgresConnectionSettings { LockTimeoutSeconds = 2 });

        new NpgsqlConnectionStringBuilder(fallback.ConnectionString).CommandTimeout.ShouldBe(120);
        new NpgsqlConnectionStringBuilder(defaults.ConnectionString).CommandTimeout.ShouldBe(30);
        new NpgsqlConnectionStringBuilder(lockBounded.ConnectionString).CommandTimeout.ShouldBe(0);
    }

    [Test]
    [Timeout(120_000)]
    public async Task startup_migrates_the_resolved_database_and_leaves_the_early_database_empty(CancellationToken ct)
    {
        await using var decoy = await CreateEmptyDatabaseAsync(ct);
        await using var target = await CreateEmptyDatabaseAsync(ct);
        await using var factory = new StartupFactory(decoy.ConnectionString, target.ConnectionString);

        HttpClient? client = null;
        Exception? failure = null;
        try
        {
            client = factory.CreateClient();
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        using (client)
        {
            (await HasMigrationHistoryAsync(decoy, ct)).ShouldBeFalse("startup migrated the early-configured decoy database");
            (await HasMigrationHistoryAsync(target, ct)).ShouldBeTrue("startup did not migrate the resolved database");
            failure.ShouldBeNull("the host could not start against its migrated database");
            using var health = await client!.GetAsync("/health", ct);
            health.IsSuccessStatusCode.ShouldBeTrue();
        }
    }

    [Test]
    [Timeout(120_000)]
    public async Task startup_reports_an_expired_seed_lock_budget_while_the_lock_is_still_held(CancellationToken ct)
    {
        await using var database = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var holder = new NpgsqlConnection(database.ConnectionString);
        await holder.OpenAsync(ct);
        await using var transaction = await holder.BeginTransactionAsync(ct);
        await using (var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock(558001)", holder, transaction))
            await command.ExecuteNonQueryAsync(ct);

        var raw = new NpgsqlConnectionStringBuilder(database.ConnectionString) { CommandTimeout = 0 }.ConnectionString;
        await using var factory = new StartupFactory(raw, raw, seedLockTimeoutSeconds: 3);
        var startup = Task.Run<Exception?>(() =>
        {
            try
            {
                using var client = factory.CreateClient();
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        });
        try
        {
            await WaitForSeedLockWaiterAsync(database.ConnectionString, holder.ProcessID, startup, ct);
            var completed = await Task.WhenAny(startup, Task.Delay(TimeSpan.FromSeconds(12), ct));
            completed.ShouldBeSameAs(startup, "startup kept waiting on the seeder advisory lock past its configured budget");
            var failure = await startup;
            failure.ShouldNotBeNull("startup reported success while the seeder advisory lock was still held");
            failure.ToString().ShouldContain("Timed out after 3 seconds waiting for the startup pipeline seed lock");
        }
        finally
        {
            // Release before joining so the unfixed host and the positive control always terminate.
            await transaction.RollbackAsync(CancellationToken.None);
            await startup;
        }
    }

    private static async Task WaitForSeedLockWaiterAsync(
        string connectionString, int holderPid, Task startup, CancellationToken ct)
    {
        await using var observer = new NpgsqlConnection(connectionString);
        await observer.OpenAsync(ct);
        await using var waiting = new NpgsqlCommand("""
            SELECT EXISTS (
                SELECT 1 FROM pg_stat_activity
                WHERE datname = current_database()
                  AND query = 'SELECT pg_advisory_xact_lock(558001)'
                  AND $1 = ANY(pg_blocking_pids(pid)))
            """, observer);
        waiting.Parameters.AddWithValue(holderPid);
        using var observation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        observation.CancelAfter(TimeSpan.FromSeconds(45));
        while (!(bool)(await waiting.ExecuteScalarAsync(observation.Token))!)
        {
            startup.IsCompleted.ShouldBeFalse("the host exited before waiting for the seeder advisory lock");
            await Task.Delay(50, observation.Token);
        }
    }

    private static async Task<IsolatedTestSchema> CreateEmptyDatabaseAsync(CancellationToken ct)
    {
        await TestDbFixture.Lifecycle.EnsureReadyAsync();
        var name = $"test_{Guid.NewGuid():N}";
        var maintenance = TestDbFixture.MaintenanceConnectionString;
        var target = new NpgsqlConnectionStringBuilder(maintenance) { Database = name };
        await using var connection = new NpgsqlConnection(maintenance);
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand($"CREATE DATABASE {name}", connection);
        await command.ExecuteNonQueryAsync(ct);
        return new IsolatedTestSchema(name, target.ConnectionString, TestDbFixture.Lifecycle);
    }

    private static async Task<bool> HasMigrationHistoryAsync(IsolatedTestSchema database, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand(
            """SELECT to_regclass('public."__EFMigrationsHistory"') IS NOT NULL""", connection);
        return (bool)(await command.ExecuteScalarAsync(ct))!;
    }

    private sealed class StartupFactory(
        string earlyConnection, string finalConnection, int? seedLockTimeoutSeconds = null) : AntiphonWebAppFactory
    {
        protected override string ConnectionString => finalConnection;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            // UseSetting reaches CreateBuilder first. The base factory replaces the application
            // configuration and EF registration later, when the host is built.
            builder.UseSetting("ConnectionStrings:DefaultConnection", earlyConnection);
            builder.UseSetting("Hangfire:Storage", "InMemory");
            builder.UseSetting("ChannelBridge:Enabled", "false");
            builder.UseSetting("AntiphonMessaging:BootstrapServers", "127.0.0.1:1");
            base.ConfigureWebHost(builder);
            if (seedLockTimeoutSeconds is { } seconds)
            {
                builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                    new Dictionary<string, string?>
                    {
                        ["Postgres:SeedLockTimeoutSeconds"] = seconds.ToString(CultureInfo.InvariantCulture),
                    }));
            }
        }
    }
}
