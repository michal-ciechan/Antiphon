using System.Reflection;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata;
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
        new(Options(connectionString, interceptors).ShareMigrationModels());

    // The same context with EF's own migrations assembly, for the comparison with the shared models.
    internal static AppDbContext OpenUnshared(string connectionString) => new(Options(connectionString));

    private static DbContextOptions<AppDbContext> Options(string connectionString, params IInterceptor[] interceptors) =>
        new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(connectionString, options => options.MigrationsAssembly(AppDbContext.MigrationsAssembly).SetPostgresVersion(16, 0))
            .AddInterceptors(interceptors)
            .Options;

    // Seeds rows with plain INSERTs that name only the columns the database has now. A predecessor
    // schema lacks the columns that later migrations add, so seeding it through the current model
    // breaks as soon as one of its tables grows. Generated values left unset (keys, defaults) are the
    // database's, as SaveChanges would leave them. Rows go in the order given.
    internal static async Task InsertAsync(AppDbContext db, CancellationToken ct, params object[] rows)
    {
        await db.Database.OpenConnectionAsync(ct);
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        var present = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var table = (db.Model.FindEntityType(row.GetType())
                ?? throw new ArgumentException($"{row.GetType().Name} is not in the model.", nameof(rows)))
                .GetTableMappings().Single();
            if (!present.TryGetValue(table.Table.Name, out var columns))
                present[table.Table.Name] = columns = await ColumnsAsync(connection, table.Table.Name, ct);
            await using var insert = connection.CreateCommand();
            List<string> names = [], values = [];
            foreach (var mapping in table.ColumnMappings)
            {
                var property = mapping.Property;
                if (property.IsShadowProperty() || !columns.Contains(mapping.Column.Name))
                    continue;
                var value = property.PropertyInfo is { } info ? info.GetValue(row) : property.FieldInfo!.GetValue(row);
                if (property.ValueGenerated != ValueGenerated.Never && Equals(value, property.Sentinel))
                    continue;
                var parameter = $"p{names.Count}";
                insert.Parameters.Add(new NpgsqlParameter(parameter,
                    (mapping.TypeMapping.Converter is { } converter ? converter.ConvertToProvider(value) : value) ?? DBNull.Value));
                names.Add($"\"{mapping.Column.Name}\"");
                values.Add($"CAST(@{parameter} AS {mapping.Column.StoreType})");
            }
            insert.CommandText = $"INSERT INTO \"{table.Table.Name}\" ({string.Join(", ", names)}) VALUES ({string.Join(", ", values)})";
            await insert.ExecuteNonQueryAsync(ct);
        }
    }

    private static async Task<HashSet<string>> ColumnsAsync(NpgsqlConnection connection, string table, CancellationToken ct)
    {
        await using var query = new NpgsqlCommand(
            "SELECT column_name FROM information_schema.columns WHERE table_schema = current_schema() AND table_name = @table",
            connection);
        query.Parameters.AddWithValue("table", table);
        var columns = new HashSet<string>(StringComparer.Ordinal);
        await using var reader = await query.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            columns.Add(reader.GetString(0));
        return columns.Count > 0 ? columns : throw new InvalidOperationException($"Table {table} does not exist yet.");
    }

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
