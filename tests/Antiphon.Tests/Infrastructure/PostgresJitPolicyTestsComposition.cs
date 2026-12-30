extern alias server;

using ServerProgram = server::Program;
using System.Globalization;
using System.Reflection;
using System.Text.Json.Nodes;
using Antiphon.Postgres;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Agents;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Security;
using Antiphon.Tests.TestHelpers;
using Hangfire;
using Hangfire.PostgreSql;
using Hangfire.PostgreSql.Factories;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

// CARD-1886. Boots Program's own EF, health-check, and Hangfire registration.
// This host must not clear health checks or replace DbContext options: those
// replacements are what hid the wiring from the earlier factory-shaped test.
[Category("Integration")]
[Category("Slow")]
[NotInParallel("PostgresJitComposition")]
public sealed class PostgresJitPolicyTestsComposition
{
    [Test]
    [Timeout(120_000)]
    public async Task server_startup_waits_for_migration_history_despite_runtime_lock_timeout(CancellationToken ct)
    {
        await using var database = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var locker = new NpgsqlConnection(database.ConnectionString);
        await using var observer = new NpgsqlConnection(database.ConnectionString);
        await locker.OpenAsync(ct);
        await observer.OpenAsync(ct);
        await using var transaction = await locker.BeginTransactionAsync(ct);
        await using (var takeLock = new NpgsqlCommand("""
            LOCK TABLE "__EFMigrationsHistory" IN SHARE MODE
            """, locker, transaction))
            await takeLock.ExecuteNonQueryAsync(ct);

        var workspace = OwnedTempRoot.CreateOwned();
        try
        {
            await using var factory = new JitCompositionFactory(database.ConnectionString, workspace, "enabled",
                lockTimeoutSeconds: 2);
            var startup = Task.Run(() => factory.CreateClient(), ct);
            try
            {
                // Other hosts may boot first (CreateHost). The 30 seconds below are for this one.
                await Task.WhenAny(factory.Building, startup).WaitAsync(ct);
                await using var blocked = new NpgsqlCommand("""
                    SELECT EXISTS (
                        SELECT 1 FROM pg_stat_activity
                        WHERE datname = current_database()
                          AND query LIKE '%"__EFMigrationsHistory"%'
                          AND $1 = ANY(pg_blocking_pids(pid)))
                    """, observer);
                blocked.Parameters.AddWithValue(locker.ProcessID);
                using var observation = CancellationTokenSource.CreateLinkedTokenSource(ct);
                observation.CancelAfter(TimeSpan.FromSeconds(30));
                while (!(bool)(await blocked.ExecuteScalarAsync(observation.Token))!)
                    await Task.Delay(50, observation.Token);

                // The runtime opt-in is two seconds. Startup must still be waiting after it.
                await Task.Delay(TimeSpan.FromSeconds(3), ct);
            }
            finally
            {
                await transaction.RollbackAsync(CancellationToken.None);
                using var client = await startup;
            }

            await using var scope = factory.Services.CreateAsyncScope();
            var runtime = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (new NpgsqlConnectionStringBuilder(runtime.Database.GetConnectionString()).Options ?? "")
                .ShouldContain("-c lock_timeout=2s");
        }
        finally
        {
            OwnedTempRoot.Release(workspace);
        }
    }

    [Test]
    [Timeout(120_000)]
    public async Task registered_connections_have_keepalive_and_session_timeouts(CancellationToken ct)
    {
        await using var database = await TestDbFixture.CreateIsolatedSchemaAsync();
        var workspace = OwnedTempRoot.CreateOwned();
        try
        {
            await using var factory = new JitCompositionFactory(database.ConnectionString, workspace, "enabled");
            using var client = factory.CreateClient();
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

            var sources = factory.Services.GetServices<PostgresConnection>().ToArray();
            sources.ShouldNotBeEmpty();
            sources.Select(source => source.Name).Distinct(StringComparer.Ordinal).Count().ShouldBe(sources.Length);
            foreach (var source in sources)
                await AssertProtectionAsync(source.Name, source.ConnectionString, ct);

            // Check the actual provider wiring as well as the source inventory. Compare booleans so
            // assertion messages cannot print either connection string.
            IsRegistered(db.Database.GetConnectionString()).ShouldBeTrue("EF uses a registered PostgreSQL source");
            IsRegistered(HealthConnection(factory.Services)).ShouldBeTrue("health check uses a registered PostgreSQL source");
            IsRegistered(HangfireConnection(factory.Services)).ShouldBeTrue("Hangfire uses a registered PostgreSQL source");

            // Register the optional worker profile without starting a worker in the test host.
            var workerServices = new ServiceCollection();
            var worker = HangfireConfiguration.RegisterPostgresConnections(workerServices, new HangfireSettings
            {
                Storage = HangfireSettings.PostgreSqlStorageName,
                ServerEnabled = true
            }, database.ConnectionString, new PostgresConnectionSettings());
            (worker?.WorkerLease).ShouldNotBeNull();
            await using var workerProvider = workerServices.BuildServiceProvider();
            foreach (var source in workerProvider.GetServices<PostgresConnection>())
                await AssertProtectionAsync(source.Name, source.ConnectionString, ct);

            bool IsRegistered(string? connectionString) =>
                sources.Any(source => string.Equals(source.ConnectionString, connectionString, StringComparison.Ordinal));
        }
        finally
        {
            OwnedTempRoot.Release(workspace);
        }
    }

    private static async Task AssertProtectionAsync(string name, string? connectionString, CancellationToken ct)
    {
        connectionString.ShouldNotBeNullOrWhiteSpace(name);
        var settings = new NpgsqlConnectionStringBuilder(connectionString);
        settings.TcpKeepAlive.ShouldBeTrue(name);
        settings.TcpKeepAliveTime.ShouldBe(30, name);
        settings.TcpKeepAliveInterval.ShouldBe(5, name);
        settings.KeepAlive.ShouldBe(0, name);
        // The startup administrative profile targets `postgres`. Only read session settings.
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand("""
            SELECT current_setting('idle_in_transaction_session_timeout')::interval = interval '10 minutes',
                   current_setting('lock_timeout')::interval = interval '0',
                   current_setting('tcp_keepalives_idle')::integer = 30,
                   current_setting('tcp_keepalives_interval')::integer = 10,
                   current_setting('tcp_keepalives_count')::integer = 3
            """, connection);
        await using var reader = await command.ExecuteReaderAsync(ct);
        (await reader.ReadAsync(ct)).ShouldBeTrue(name);
        for (var index = 0; index < reader.FieldCount; index++)
            reader.GetBoolean(index).ShouldBeTrue($"{name} session setting {index + 1}");
    }

    [Test]
    [Timeout(300_000)]
    public async Task program_composition_suppresses_application_connections_and_leaves_administration_raw(
        CancellationToken cancellationToken)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var database = new NpgsqlConnectionStringBuilder(schema.ConnectionString).Database
            ?? throw new InvalidOperationException("clone database missing");
        var raw = new NpgsqlConnectionStringBuilder(TestDbFixture.MaintenanceConnectionString)
        {
            Database = database,
            Pooling = false,
            Options = null
        }.ConnectionString;

        await AssertModeAsync(raw, "absent", expectSuppressed: true, cancellationToken);
        await AssertModeAsync(raw, "enabled", expectSuppressed: true, cancellationToken);
        await AssertModeAsync(raw, "disabled", expectSuppressed: false, cancellationToken);
    }

    private static async Task AssertModeAsync(
        string raw, string mode, bool expectSuppressed, CancellationToken cancellationToken)
    {
        var workspace = Path.Combine(Path.GetTempPath(), "antiphon-jit-composition", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workspace);
        await using var factory = new JitCompositionFactory(raw, workspace, mode);
        using var client = factory.CreateClient();

        var configuration = factory.Services.GetRequiredService<IConfiguration>();
        var configured = configuration.GetConnectionString("DefaultConnection");
        if (!string.Equals(configured, raw, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "mode " + mode + " configuration length=" + (configured?.Length ?? -1).ToString(CultureInfo.InvariantCulture));
        }

        var bound = configuration["Postgres:DisableJit"];
        if (mode == "absent")
        {
            if (bound is not null)
                throw new InvalidOperationException("mode absent still published Postgres:DisableJit");
        }
        else if (!string.Equals(bound, expectSuppressed ? "true" : "false", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("mode " + mode + " published DisableJit length=" + (bound?.Length ?? -1).ToString(CultureInfo.InvariantCulture));
        }

        var settings = factory.Services.GetRequiredService<IOptions<PostgresSettings>>().Value;
        if (settings.DisableJit != expectSuppressed)
            throw new InvalidOperationException("mode " + mode + " DisableJit=" + settings.DisableJit);

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await AssertApplicationAsync(mode, "ef", db.Database.GetConnectionString(), expectSuppressed, cancellationToken);

        var options = db.GetService<IDbContextOptions>() as DbContextOptions<AppDbContext>
            ?? throw new InvalidOperationException("mode " + mode + " context options were not AppDbContext options");
        await using var clone = new AppDbContext(options);
        await AssertApplicationAsync(mode, "clone", clone.Database.GetConnectionString(), expectSuppressed, cancellationToken);

        await AssertApplicationAsync(mode, "health", HealthConnection(factory.Services), expectSuppressed, cancellationToken);
        await AssertAdministrationAsync(mode, "hangfire", HangfireConnection(factory.Services), raw, databaseIsPostgres: false, cancellationToken);

        var administrator = new NpgsqlConnectionStringBuilder(configured) { Database = "postgres" }.ConnectionString;
        await AssertAdministrationAsync(mode, "create-database", administrator, raw, databaseIsPostgres: true, cancellationToken);
    }

    private static async Task AssertApplicationAsync(
        string mode, string label, string? connectionString, bool expectSuppressed, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(connectionString))
            throw new InvalidOperationException("mode " + mode + " " + label + " connection missing");

        var options = new NpgsqlConnectionStringBuilder(connectionString).Options ?? "";
        var suppressed = options.Contains(ApplicationPostgresConnection.JitOffOption, StringComparison.Ordinal);
        if (suppressed != expectSuppressed)
        {
            throw new InvalidOperationException(
                "mode " + mode + " " + label + " suppressed=" + suppressed
                + " optionsLength=" + options.Length.ToString(CultureInfo.InvariantCulture));
        }

        await AssertJitAsync(mode, label, connectionString, expectSuppressed ? "off" : "on", cancellationToken);
    }

    private static async Task AssertAdministrationAsync(
        string mode,
        string label,
        string connectionString,
        string raw,
        bool databaseIsPostgres,
        CancellationToken cancellationToken)
    {
        var actual = new NpgsqlConnectionStringBuilder(connectionString);
        var expected = new NpgsqlConnectionStringBuilder(raw);
        if (!string.Equals(actual.Host, expected.Host, StringComparison.Ordinal))
            throw new InvalidOperationException("mode " + mode + " " + label + " host diverged");
        if (actual.Port != expected.Port)
            throw new InvalidOperationException("mode " + mode + " " + label + " port diverged");
        var expectedDatabase = databaseIsPostgres ? "postgres" : expected.Database;
        if (!string.Equals(actual.Database, expectedDatabase, StringComparison.Ordinal))
            throw new InvalidOperationException("mode " + mode + " " + label + " database diverged");
        if (!string.Equals(actual.Username, expected.Username, StringComparison.Ordinal))
            throw new InvalidOperationException("mode " + mode + " " + label + " username diverged");
        if (!string.Equals(actual.Password, expected.Password, StringComparison.Ordinal))
            throw new InvalidOperationException("mode " + mode + " " + label + " password diverged");

        var options = actual.Options ?? "";
        if (options.Contains(ApplicationPostgresConnection.JitOffOption, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "mode " + mode + " " + label + " received the application JIT setting");
        }

        await AssertJitAsync(mode, label, connectionString, "on", cancellationToken);
    }

    private static async Task AssertJitAsync(
        string mode, string label, string connectionString, string expected, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand("SHOW jit", connection);
        var shown = await command.ExecuteScalarAsync(cancellationToken) as string ?? "";
        if (!string.Equals(shown, expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("mode " + mode + " " + label + " jit=" + shown);
    }

    private static string HealthConnection(IServiceProvider services)
    {
        var registration = services.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations
            .SingleOrDefault(candidate => string.Equals(candidate.Name, "postgresql", StringComparison.Ordinal))
            ?? throw new InvalidOperationException("postgresql health check was not registered");
        var check = registration.Factory(services);
        var field = check.GetType().GetField("_options", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("health check options field missing");
        var options = field.GetValue(check)
            ?? throw new InvalidOperationException("health check options missing");
        var connection = options.GetType().GetProperty("ConnectionString")?.GetValue(options) as string;
        if (string.IsNullOrEmpty(connection))
            throw new InvalidOperationException("health check connection missing");
        return connection;
    }

    private static string HangfireConnection(IServiceProvider services)
    {
        var storage = services.GetRequiredService<JobStorage>();
        if (storage is not PostgreSqlStorage)
            throw new InvalidOperationException("hangfire storage was " + storage.GetType().Name);

        var factory = storage.GetType()
            .GetField("_connectionFactory", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.GetValue(storage);
        if (factory is not NpgsqlConnectionFactory npgsql)
            throw new InvalidOperationException("hangfire factory was " + (factory?.GetType().Name ?? "null"));

        return npgsql.ConnectionString.ConnectionString;
    }

    private sealed class JitCompositionFactory : WebApplicationFactory<ServerProgram>
    {
        private readonly string _raw;
        private readonly string _workspace;
        private readonly string _mode;
        private readonly int? _lockTimeoutSeconds;
        private readonly TaskCompletionSource _building = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Done when the build of this host begins.</summary>
        public Task Building => _building.Task;

        public JitCompositionFactory(string raw, string workspace, string mode, int? lockTimeoutSeconds = null)
        {
            _raw = raw;
            _workspace = workspace;
            _mode = mode;
            _lockTimeoutSeconds = lockTimeoutSeconds;
        }

        // Hangfire resolves JobStorage from JobStorage.Current, one static of the process that every booting host sets. Hosts boot
        // one at a time under the lock of WithHostDataPaths, and Program resolves the storage while it boots, for the dashboard.
        // Outside that lock HangfireConnection could read the in-memory storage of another host.
        protected override IHost CreateHost(IHostBuilder builder) =>
            ProductionRunnerGuard.WithHostDataPaths(ProductionRunnerGuard.For(_workspace), () =>
            {
                _building.TrySetResult();
                return base.CreateHost(builder);
            });

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            // Program reads the connection string, Postgres:DisableJit, and Hangfire
            // storage before Build. ConfigureAppConfiguration is applied during Build,
            // so those reads never see it. Host settings become the command-line args
            // CreateBuilder loads. A content root whose appsettings omits DisableJit
            // is what makes the absent mode actually absent: command line cannot delete a key.
            var contentRoot = WriteContentRoot(_raw, _mode, _workspace);
            builder.UseContentRoot(contentRoot);

            var values = EarlySettings();
            foreach (var pair in values)
            {
                if (pair.Value is not null)
                    builder.UseSetting(pair.Key, pair.Value);
            }

            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(values);
            });

            builder.ConfigureServices(services =>
            {
                services.RemoveAll<ISessionRunnerClient>();
                services.AddSingleton<ISessionRunnerClient>(new RefusingSessionRunnerClient());
                services.RemoveAll<IZombieProcessCensus>();
                services.AddSingleton<IZombieProcessCensus>(new RefusingZombieProcessCensus());
            });
        }

        private Dictionary<string, string?> EarlySettings()
        {
            var values = new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = _raw,
                ["Git:WorkspacePath"] = _workspace,
                ["Git:WorktreeBasePath"] = Path.Combine(_workspace, "worktrees"),
                ["DataProtection:KeyRingPath"] = Path.Combine(_workspace, "data-protection-keys"),
                ["Store:Root"] = Path.Combine(_workspace, "store"),
                ["TeamHome:Push:KeyPath"] = Path.Combine(_workspace, "web-push-vapid.json"),
                ["AgentTui:ImportProfilesOnStartup"] = "false",
                ["GitHub:Enabled"] = "false",
                ["Agents:DefaultDefinition"] = "test-raw",
                ["Agents:Definitions:test-raw:Kind"] = "Raw",
                ["Agents:Definitions:test-raw:Exe"] = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                ["SessionRunner:BaseUrl"] = ProductionRunnerGuard.DeadRunnerBaseUrl,
                ["SessionRunner:Enabled"] = "false",
                ["Delegation:CheckInterpreterEnabled"] = "false",
                ["Delegation:CheckInterpreterWorkingDirectory"] = Path.Combine(_workspace, "check-interpreter"),
                ["Delegation:DiagnoseEnabled"] = "false",
                ["Delegation:DiagnoseWorkingDirectory"] = Path.Combine(_workspace, "diagnose"),
                ["Delegation:OutputDistillerEnabled"] = "false",
                ["Delegation:OutputDistillerWorkingDirectory"] = Path.Combine(_workspace, "output-distiller"),
                ["Hangfire:Storage"] = HangfireSettings.PostgreSqlStorageName,
                ["Hangfire:ServerEnabled"] = "false",
                [OperatorTokenFile.PathKey] = Path.Combine(_workspace, "operator-token"),
                ["Delegation:OrchestratorInstructions:Path"] = Path.Combine(
                    _workspace, "orchestrator", AntiphonDataPaths.OrchestratorInstructionsFileName),
            };
            if (_mode == "enabled")
                values["Postgres:DisableJit"] = "true";
            else if (_mode == "disabled")
                values["Postgres:DisableJit"] = "false";
            if (_lockTimeoutSeconds is { } lockTimeout)
                values["Postgres:LockTimeoutSeconds"] = lockTimeout.ToString(CultureInfo.InvariantCulture);
            return values;
        }

        private static string WriteContentRoot(string raw, string mode, string workspace)
        {
            var root = Path.Combine(workspace, "content");
            Directory.CreateDirectory(root);
            var node = JsonNode.Parse(DockerStackDocuments.Read("server/appsettings.json"))?.AsObject()
                ?? throw new InvalidOperationException("server appsettings could not be parsed");
            var connections = node["ConnectionStrings"]?.AsObject()
                ?? throw new InvalidOperationException("server appsettings has no ConnectionStrings");
            connections["DefaultConnection"] = raw;
            var postgres = node["Postgres"]?.AsObject()
                ?? throw new InvalidOperationException("server appsettings has no Postgres");
            if (mode == "absent")
                postgres.Remove("DisableJit");
            else
                postgres["DisableJit"] = mode == "enabled";
            var hangfire = node["Hangfire"]?.AsObject()
                ?? throw new InvalidOperationException("server appsettings has no Hangfire");
            hangfire["ServerEnabled"] = false;
            hangfire["Storage"] = HangfireSettings.PostgreSqlStorageName;
            File.WriteAllText(Path.Combine(root, "appsettings.json"), node.ToJsonString());
            return root;
        }
    }
}
