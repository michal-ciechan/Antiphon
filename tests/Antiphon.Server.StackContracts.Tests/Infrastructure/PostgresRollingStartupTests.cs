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
[Category("Slow")]
[ParallelLimiter<ProcessSpawnLimit>]
[Timeout(120_000)]
public sealed class PostgresRollingStartupTests
{
    [Test]
    public async Task two_server_processes_serialize_on_migration_history_and_both_serve_healthy(CancellationToken ct)
    {
        await using var database = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using (var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(database.ConnectionString)))
            await DatabaseSeeder.SeedAsync(db, new LlmSettings(), ct);

        // Queue both server startups at the history table of an existing installation.
        // ACCESS SHARE allows history reads and the legacy baseline precheck but blocks
        // the provider's exclusive migration lock, even when the schema is up to date.
        await using var holder = new NpgsqlConnection(database.ConnectionString);
        await using var observer = new NpgsqlConnection(database.ConnectionString);
        await holder.OpenAsync(ct);
        await observer.OpenAsync(ct);
        await using var holdHistory = await holder.BeginTransactionAsync(ct);
        await using (var hold = new NpgsqlCommand(
            """LOCK TABLE "__EFMigrationsHistory" IN ACCESS SHARE MODE""", holder, holdHistory))
            await hold.ExecuteNonQueryAsync(ct);

        await using var first = new StartupProcess(database.ConnectionString, "card2118-first");
        var firstBackend = await FindBlockedBackendAsync(observer, first, holder.ProcessID, requireExclusive: true, ct);
        await using var second = new StartupProcess(database.ConnectionString, "card2118-second");
        // PostgreSQL also reports a conflicting waiter ahead of this backend as a blocker.
        var secondBackend = await FindBlockedBackendAsync(observer, second, firstBackend, requireExclusive: false, ct);
        secondBackend.ShouldNotBe(firstBackend);

        await holdHistory.RollbackAsync(ct);
        using var client = new HttpClient();
        await Task.WhenAll(first.AssertHealthyAsync(client, ct), second.AssertHealthyAsync(client, ct));
    }

    private static async Task<int> FindBlockedBackendAsync(
        NpgsqlConnection observer, StartupProcess child, int blocker, bool requireExclusive, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            SELECT activity.pid FROM pg_stat_activity activity
            WHERE activity.datname = current_database() AND activity.application_name = $1
              AND $2 = ANY(pg_blocking_pids(activity.pid))
              AND EXISTS (SELECT 1 FROM pg_locks locks
                  WHERE locks.pid = activity.pid AND NOT locks.granted
                    AND locks.relation = '"__EFMigrationsHistory"'::regclass
                    AND (NOT $3 OR locks.mode = 'AccessExclusiveLock'))
            """, observer);
        command.Parameters.AddWithValue(child.ApplicationName);
        command.Parameters.AddWithValue(blocker);
        command.Parameters.AddWithValue(requireExclusive);
        using var observation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        observation.CancelAfter(TimeSpan.FromSeconds(45));
        while (true)
        {
            child.AssertRunning();
            child.AssertWaitingForMigration();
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
            start.Environment["DataProtection__KeyRingPath"] = Path.Combine(_workspace, "keys");
            start.Environment[ProductionRunnerGuard.StoreRootEnvVar] = Path.Combine(_workspace, "store");
            start.Environment[ProductionRunnerGuard.PushKeyPathEnvVar] = Path.Combine(_workspace, "web-push-vapid.json");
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
            start.Environment[ProductionRunnerGuard.OrchestratorInstructionsPathEnvVar] = Path.Combine(
                _workspace, "orchestrator", ProductionRunnerGuard.OrchestratorInstructionsFileName);
            start.Environment["Hangfire__Storage"] = "InMemory";
            start.Environment["ChannelBridge__Enabled"] = "false";
            start.Environment["AntiphonMessaging__BootstrapServers"] = "127.0.0.1:1";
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

        public void AssertWaitingForMigration() =>
            _address.Task.IsCompletedSuccessfully.ShouldBeFalse(
                $"{ApplicationName} started serving before waiting on the migration-history lock");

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
