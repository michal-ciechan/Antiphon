using System.Reflection;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using TUnit.Core;

namespace Antiphon.Migrations.Tests;

internal static class MigrationDatabase
{
    private static readonly TestDbFixtureLifecycle Lifecycle = new(new EmptyDatabaseOperations());
    private static readonly Dictionary<string, string> Templates = new(StringComparer.Ordinal);
    private static string _baselineTemplate = null!;

    internal static Task<IsolatedTestSchema> CloneTipAsync() => Lifecycle.CreateIsolatedSchemaAsync();

    internal static async Task<IsolatedTestSchema> CloneBaselineAsync(CancellationToken ct)
    {
        var ready = await Lifecycle.EnsureReadyAsync();
        return await CloneTemplateAsync(_baselineTemplate, ready.MaintenanceConnectionString,
            ready.SharedConnectionString, ct);
    }

    // Use the production migration pipeline without the main suite's historical seed interceptor.
    internal static AppDbContext Open(string connectionString, params IInterceptor[] interceptors) =>
        new(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(connectionString, options => options.SetPostgresVersion(16, 0))
            .AddInterceptors(interceptors)
            .Options);

    internal static async Task<IsolatedTestSchema> ClonePredecessorAsync(string target, CancellationToken ct)
    {
        var ready = await Lifecycle.EnsureReadyAsync();
        if (!Templates.TryGetValue(target, out var template))
            throw new ArgumentException($"Declare {target} with MigrationTarget(needsPredecessor: true).", nameof(target));
        return await CloneTemplateAsync(template, ready.MaintenanceConnectionString,
            ready.SharedConnectionString, ct);
    }

    private static async Task<IsolatedTestSchema> CloneTemplateAsync(
        string template, string maintenanceConnectionString, string sharedConnectionString, CancellationToken ct)
    {
        var clone = $"test_{Guid.NewGuid():N}";
        using var phase = TestTiming.BeginPhase(TestPhaseKind.DbCreate, "clone");
        await using var maintenance = new NpgsqlConnection(maintenanceConnectionString);
        await maintenance.OpenAsync(ct);
        ct.ThrowIfCancellationRequested();
        await CopyAsync(maintenance, clone, template);
        var connection = new NpgsqlConnectionStringBuilder(sharedConnectionString) { Database = clone };
        return new IsolatedTestSchema(clone, connection.ConnectionString, Lifecycle);
    }

    internal static async Task<IsolatedTestSchema> CreateEmptyAsync(CancellationToken ct)
    {
        var ready = await Lifecycle.EnsureReadyAsync();
        var name = $"test_{Guid.NewGuid():N}";
        await using var maintenance = new NpgsqlConnection(ready.MaintenanceConnectionString);
        await maintenance.OpenAsync(ct);
        ct.ThrowIfCancellationRequested();
        await CopyAsync(maintenance, name, "template0");
        var connection = new NpgsqlConnectionStringBuilder(ready.SharedConnectionString) { Database = name };
        return new IsolatedTestSchema(name, connection.ConnectionString, Lifecycle);
    }

    internal static async Task ApplySqlFixtureAsync(IsolatedTestSchema database, string fixture, CancellationToken ct) =>
        await ApplySqlFixtureAsync(database, await File.ReadAllBytesAsync(fixture, ct), ct);

    internal static async Task ApplySqlFixtureAsync(IsolatedTestSchema database, byte[] sql, CancellationToken ct)
    {
        var container = (await Lifecycle.EnsureReadyAsync()).Container.Real!;
        var path = $"/tmp/legacy-chain-{Guid.NewGuid():N}.sql";
        try
        {
            await container.CopyAsync(sql, path, ct: ct);
            await RunInContainerAsync(database,
                ["psql", "-X", "--quiet", "--set=ON_ERROR_STOP=1", "--file", path], ct);
        }
        finally
        {
            var result = await container.ExecAsync(["rm", "-f", path]);
            if (result.ExitCode != 0)
                throw new InvalidOperationException($"Could not remove SQL fixture from the test container: {result.Stderr}");
        }
    }

    internal static Task<string> DumpSchemaAsync(IsolatedTestSchema database, CancellationToken ct) =>
        RunInContainerAsync(database, ["pg_dump", "--schema-only"], ct);

    private static async Task<string> RunInContainerAsync(
        IsolatedTestSchema database, string[] command, CancellationToken ct)
    {
        var ready = await Lifecycle.EnsureReadyAsync();
        var connection = new NpgsqlConnectionStringBuilder(database.ConnectionString);
        var result = await ready.Container.Real!.ExecAsync(
            [.. command, "--username", connection.Username!, "--dbname", connection.Database!], ct);
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"{command[0]} exited {result.ExitCode}: {result.Stderr}");
        return result.Stdout;
    }

    private static Task CopyAsync(NpgsqlConnection maintenance, string name, string source)
    {
        TestDbFixtureLifecycle.ValidateDatabaseName(name);
        return TestDbFixtureLifecycle.ExecuteNonQueryAsync(maintenance,
            $"CREATE DATABASE {name} TEMPLATE {source} STRATEGY FILE_COPY");
    }

    // The dedicated container owns all predecessor templates and is disposed after the clones.
    [After(HookType.Assembly)]
    public static Task DisposeAsync() => Lifecycle.DisposeAsync();

    private sealed class EmptyDatabaseOperations : TestDbOperations
    {
        public override Task SweepOrphanedContainersAsync() => Task.CompletedTask;

        public override async Task MigrateAsync(string connectionString)
        {
            await using (var maintenance = new NpgsqlConnection(TestDbFixtureLifecycle.DeriveMaintenance(connectionString)))
            {
                await maintenance.OpenAsync();
                await TestDbFixtureLifecycle.TerminateBackendsAsync(maintenance, TestDbFixture.SharedDatabaseName);
                await TestDbFixtureLifecycle.ExecuteNonQueryAsync(maintenance,
                    $"DROP DATABASE {TestDbFixture.SharedDatabaseName}");
                await TestDbFixtureLifecycle.ExecuteNonQueryAsync(maintenance,
                    $"CREATE DATABASE {TestDbFixture.SharedDatabaseName} TEMPLATE template0");
            }
            using var phase = TestTiming.BeginFixturePhase("db-assembly", TestPhaseKind.DbMigrate, "migrate");
            // Advance one pristine database. Snapshot the requested starting points before
            // advancing again, so even the common prefix of migration history runs only once.
            var unpooled = new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false };
            await using var db = Open(unpooled.ConnectionString);
            var ids = db.Database.GetMigrations().ToArray();
            var targets = MigrationWindowGuardTests.MigrationTestClasses
                .SelectMany(type => type.GetCustomAttributes<MigrationTargetAttribute>())
                .Where(target => target.NeedsPredecessor)
                .Select(target => target.Id)
                .ToHashSet(StringComparer.Ordinal);
            await using var admin = new NpgsqlConnection(TestDbFixtureLifecycle.DeriveMaintenance(connectionString));
            await admin.OpenAsync();
            // The frozen legacy fixture can only be compared to the baseline. Keep its
            // template before the same database advances through the current migrations.
            await db.Database.MigrateAsync(ids[0]);
            _baselineTemplate = await SnapshotAsync();
            foreach (var (id, index) in ids.Select((id, index) => (id, index)))
            {
                if (index == 0 || !targets.Contains(id))
                    continue;

                if (index == 1)
                {
                    Templates.Add(id, _baselineTemplate);
                    continue;
                }
                await db.Database.MigrateAsync(ids[index - 1]);
                Templates.Add(id, await SnapshotAsync());
            }

            await db.Database.MigrateAsync();

            async Task<string> SnapshotAsync()
            {
                var template = $"test_{Guid.NewGuid():N}";
                await CopyAsync(admin, template, TestDbFixture.SharedDatabaseName);
                return template;
            }
        }
    }
}
