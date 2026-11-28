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
    private static readonly SemaphoreSlim TemplateLock = new(1);
    private static readonly SortedDictionary<string, IsolatedTestSchema> Templates = new(StringComparer.Ordinal);

    internal static Task<IsolatedTestSchema> CloneTipAsync() => Lifecycle.CreateIsolatedSchemaAsync();

    // Use the production migration pipeline without the main suite's historical seed interceptor.
    internal static AppDbContext Open(string connectionString, params IInterceptor[] interceptors) =>
        new(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(connectionString, options => options.SetPostgresVersion(16, 0))
            .AddInterceptors(interceptors)
            .Options);

    internal static async Task<IsolatedTestSchema> ClonePredecessorAsync(string target, CancellationToken ct)
    {
        using var metadata = Open("Host=localhost;Database=metadata_only");
        var ids = metadata.Database.GetMigrations().ToArray();
        var index = Array.IndexOf(ids, target);
        if (index < 0)
            throw new ArgumentException($"Unknown migration {target}.", nameof(target));
        var predecessor = index == 0 ? "0" : ids[index - 1];

        var ready = await Lifecycle.EnsureReadyAsync();
        await TemplateLock.WaitAsync(ct);
        try
        {
            if (!Templates.TryGetValue(predecessor, out var template))
            {
                var source = Templates.LastOrDefault(pair =>
                    string.CompareOrdinal(pair.Key, predecessor) < 0).Value;
                template = await CopyAsync(ready, source, ct);
                try
                {
                    using var phase = TestTiming.BeginPhase(TestPhaseKind.DbMigrate, predecessor);
                    await using var db = Open(template.ConnectionString);
                    await db.Database.MigrateAsync(predecessor, ct);
                    Templates.Add(predecessor, template);
                }
                catch
                {
                    await template.DisposeAsync();
                    throw;
                }
            }
            return await CopyAsync(ready, template, ct);
        }
        finally
        {
            TemplateLock.Release();
        }
    }

    private static async Task<IsolatedTestSchema> CopyAsync(
        TestDbReadyState ready, IsolatedTestSchema? source, CancellationToken ct)
    {
        var name = $"test_{Guid.NewGuid():N}";
        var template = source is null ? "template0" : new NpgsqlConnectionStringBuilder(source.ConnectionString).Database!;
        TestDbFixtureLifecycle.ValidateDatabaseName(name);
        var connection = new NpgsqlConnectionStringBuilder(ready.SharedConnectionString)
        {
            Database = name,
            Pooling = false,
        };
        using var phase = TestTiming.BeginPhase(TestPhaseKind.DbCreate, "migration predecessor clone");
        await using var maintenance = new NpgsqlConnection(ready.MaintenanceConnectionString);
        await maintenance.OpenAsync(ct);
        await using var create = new NpgsqlCommand(
            $"CREATE DATABASE {name} TEMPLATE {template} STRATEGY FILE_COPY", maintenance);
        // Once PostgreSQL starts the copy, obtain a definitive result before transferring ownership.
        ct.ThrowIfCancellationRequested();
        await create.ExecuteNonQueryAsync();
        return new IsolatedTestSchema(name, connection.ConnectionString, Lifecycle);
    }

    [After(Assembly)]
    public static async Task DisposeAsync()
    {
        try
        {
            foreach (var template in Templates.Values)
                await template.DisposeAsync();
        }
        finally
        {
            await Lifecycle.DisposeAsync();
        }
    }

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
            await using var db = Open(connectionString);
            await db.Database.MigrateAsync();
        }
    }
}
