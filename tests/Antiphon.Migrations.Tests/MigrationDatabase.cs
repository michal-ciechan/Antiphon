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

    internal static Task<IsolatedTestSchema> CloneTipAsync() => Lifecycle.CreateIsolatedSchemaAsync();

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

        var clone = $"test_{Guid.NewGuid():N}";
        using var phase = TestTiming.BeginPhase(TestPhaseKind.DbCreate, "migration predecessor clone");
        await using var maintenance = new NpgsqlConnection(ready.MaintenanceConnectionString);
        await maintenance.OpenAsync(ct);
        ct.ThrowIfCancellationRequested();
        await CopyAsync(maintenance, clone, template);
        var connection = new NpgsqlConnectionStringBuilder(ready.SharedConnectionString) { Database = clone };
        return new IsolatedTestSchema(clone, connection.ConnectionString, Lifecycle);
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
            using var phase = TestTiming.BeginFixturePhase("db-assembly", TestPhaseKind.DbMigrate, "empty to tip");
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
            foreach (var (id, index) in ids.Select((id, index) => (id, index)))
            {
                if (!targets.Contains(id))
                    continue;

                var predecessor = index == 0 ? "0" : ids[index - 1];
                if (index > 0)
                    await db.Database.MigrateAsync(predecessor);

                var template = $"test_{Guid.NewGuid():N}";
                await CopyAsync(admin, template, TestDbFixture.SharedDatabaseName);
                Templates.Add(id, template);
            }

            await db.Database.MigrateAsync();
        }
    }
}
