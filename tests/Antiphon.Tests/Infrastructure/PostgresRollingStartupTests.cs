extern alias server;

using System.Diagnostics;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Data.Seeding;
using Antiphon.Tests.TestHelpers;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class PostgresRollingStartupTests
{
    [Test]
    [Timeout(120_000)]
    public async Task two_server_processes_serialize_a_pending_migration_and_both_serve_healthy(CancellationToken ct)
    {
        await using var database = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using (var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(database.ConnectionString)))
            await DatabaseSeeder.SeedAsync(db, new LlmSettings(), ct);

        // Re-stage one transactional migration in this disposable clone. Pre-seeding matches
        // a rolling start on an existing installation and isolates migration contention.
        await using var holder = new NpgsqlConnection(database.ConnectionString);
        await holder.OpenAsync(ct);
        await ExecuteAsync(holder, """
            DROP TABLE "HostLoadRetentionStates";
            DROP INDEX "IX_HostLoadSamples_DerivedAge";
            DROP INDEX "IX_HostLoadHourlyRollups_Age";
            DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261107104114_HostLoadRetentionCatchup';
            CREATE FUNCTION pause_rolling_history_insert() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                PERFORM pg_advisory_xact_lock(558002);
                RETURN NEW;
            END;
            $$;
            CREATE TRIGGER pause_rolling_history_insert BEFORE INSERT ON "__EFMigrationsHistory"
              FOR EACH ROW WHEN (NEW."MigrationId" = '20261107104114_HostLoadRetentionCatchup')
              EXECUTE FUNCTION pause_rolling_history_insert();
            SELECT pg_advisory_lock(558002);
            """, ct);

        await using var first = new StartupProcess(database.ConnectionString, "card2118-first");
        var firstBackend = await FindBlockedBackendAsync(holder, first, holder.ProcessID, historyOnly: false, ct);
        await using (var history = new NpgsqlCommand("""
            SELECT EXISTS (SELECT 1 FROM pg_locks
                WHERE pid = $1 AND relation = '"__EFMigrationsHistory"'::regclass
                  AND mode = 'AccessExclusiveLock' AND granted)
            """, holder))
        {
            history.Parameters.AddWithValue(firstBackend);
            (await history.ExecuteScalarAsync(ct)).ShouldBe(true,
                "the first server must hold the migration-history lock while applying the pending migration");
        }

        await using var second = new StartupProcess(database.ConnectionString, "card2118-second");
        var secondBackend = await FindBlockedBackendAsync(holder, second, firstBackend, historyOnly: true, ct);
        secondBackend.ShouldNotBe(firstBackend);

        await ExecuteAsync(holder, "SELECT pg_advisory_unlock(558002)", ct);
        using var client = new HttpClient();
        await Task.WhenAll(first.AssertHealthyAsync(client, ct), second.AssertHealthyAsync(client, ct));
        await using var count = new NpgsqlCommand("""
            SELECT count(*) FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261107104114_HostLoadRetentionCatchup'
            """, holder);
        (await count.ExecuteScalarAsync(ct)).ShouldBe(1L);
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task<int> FindBlockedBackendAsync(
        NpgsqlConnection observer, StartupProcess child, int blocker, bool historyOnly, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            SELECT activity.pid FROM pg_stat_activity activity
            WHERE activity.datname = current_database() AND activity.application_name = $1
              AND $2 = ANY(pg_blocking_pids(activity.pid))
              AND (NOT $3 OR EXISTS (SELECT 1 FROM pg_locks locks
                  WHERE locks.pid = activity.pid AND NOT locks.granted
                    AND locks.relation = '"__EFMigrationsHistory"'::regclass))
            """, observer);
        command.Parameters.AddWithValue(child.ApplicationName);
        command.Parameters.AddWithValue(blocker);
        command.Parameters.AddWithValue(historyOnly);
        using var observation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        observation.CancelAfter(TimeSpan.FromSeconds(45));
        while (true)
        {
            child.AssertRunning();
            if (await command.ExecuteScalarAsync(observation.Token) is int pid)
                return pid;
            await Task.Delay(50, observation.Token);
        }
    }

    private sealed class StartupProcess : IAsyncDisposable
    {
        private readonly string _workspace = OwnedTempRoot.CreateOwned();
        private readonly Process _process;
        private readonly Task _stdout;
        private readonly Task _stderr;
        private readonly TaskCompletionSource<Uri> _address = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public StartupProcess(string connectionString, string applicationName)
        {
            ApplicationName = applicationName;
            var start = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = _workspace,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            start.ArgumentList.Add(typeof(server::Program).Assembly.Location);
            start.ArgumentList.Add("--contentRoot");
            start.ArgumentList.Add(Path.Combine(DockerStackDocuments.RepoRoot, "server"));
            start.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
            start.Environment["DOTNET_ENVIRONMENT"] = "Production";
            start.Environment["ASPNETCORE_URLS"] = "http://127.0.0.1:0";
            start.Environment["ConnectionStrings__DefaultConnection"] =
                new NpgsqlConnectionStringBuilder(connectionString) { ApplicationName = applicationName }.ConnectionString;
            start.Environment["Git__WorkspacePath"] = _workspace;
            start.Environment["Git__WorktreeBasePath"] = Path.Combine(_workspace, "worktrees");
            start.Environment["AgentTui__KeyRingPath"] = Path.Combine(_workspace, "keys");
            start.Environment["AgentTui__ImportProfilesOnStartup"] = "false";
            start.Environment["Serilog__LogPath"] = Path.Combine(_workspace, "logs");
            start.Environment["Serilog__ConsoleMinimumLevel"] = "Information";
            start.Environment["Operator__TokenPath"] = Path.Combine(_workspace, "operator-token");
            start.Environment["GitHub__Enabled"] = "false";
            start.Environment["SessionRunner__Enabled"] = "false";
            start.Environment[ProductionRunnerGuard.BaseUrlEnvVar] = ProductionRunnerGuard.DeadRunnerBaseUrl;
            start.Environment[ProductionRunnerGuard.CheckInterpreterEnvVar] = "false";
            start.Environment[ProductionRunnerGuard.DiagnoseEnvVar] = "false";
            start.Environment[ProductionRunnerGuard.OutputDistillerEnvVar] = "false";
            start.Environment[ProductionRunnerGuard.HangfireServerEnabledEnvVar] = "false";
            start.Environment[ProductionRunnerGuard.ZombieCensusEnabledEnvVar] = "false";
            start.Environment["Hangfire__Storage"] = "InMemory";
            start.Environment["AntiphonMessaging__BootstrapServers"] = "";
            _process = Process.Start(start) ?? throw new InvalidOperationException("could not start the rolling server");
            _stdout = ReadAddressAsync(_process.StandardOutput);
            _stderr = _process.StandardError.ReadToEndAsync();
        }

        public string ApplicationName { get; }

        public void AssertRunning()
        {
            if (_process.HasExited)
                throw new InvalidOperationException($"{ApplicationName} exited with code {_process.ExitCode}");
        }

        public async Task AssertHealthyAsync(HttpClient client, CancellationToken ct)
        {
            var address = await _address.Task.WaitAsync(TimeSpan.FromSeconds(45), ct);
            using var response = await client.GetAsync(new Uri(address, "/health"), ct);
            response.IsSuccessStatusCode.ShouldBeTrue($"{ApplicationName} health status was {response.StatusCode}");
            AssertRunning();
        }

        private async Task ReadAddressAsync(StreamReader output)
        {
            const string marker = "Now listening on: ";
            while (await output.ReadLineAsync() is { } line)
            {
                var offset = line.IndexOf(marker, StringComparison.Ordinal);
                if (offset >= 0)
                {
                    var value = line[(offset + marker.Length)..].Split(' ', 2)[0];
                    if (Uri.TryCreate(value, UriKind.Absolute, out var address))
                        _address.TrySetResult(address);
                }
            }
            _address.TrySetException(new InvalidOperationException($"{ApplicationName} exited before listening"));
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (!_process.HasExited)
                    _process.Kill(entireProcessTree: true);
                await _process.WaitForExitAsync();
                await Task.WhenAll(_stdout, _stderr);
            }
            finally
            {
                _process.Dispose();
                OwnedTempRoot.Release(_workspace);
            }
        }
    }
}
