#pragma warning disable EF1001 // MigrationsAssembly is EF's own implementation; this type only reuses what it returns.
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Internal;
using TypeInfo = System.Reflection.TypeInfo;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// One set of migration objects per process for the tests that migrate a database up or down. EF creates every
/// <see cref="Migration"/> anew for each context, and with it the migration's target model (60 ms for each of the few
/// designers that keep their model copy, docs/database-migrations.md), although the model is the same read-only
/// description each time. Here the first context builds them
/// (in parallel) and the others reuse them. The operations, the SQL generator, the commands and the database stay EF's
/// own: <c>WholeMigrationHistoryTests</c> compares the generated scripts with those of an unchanged context.
/// </summary>
internal static class SharedMigrationModels
{
    public static DbContextOptions<TContext> ShareMigrationModels<TContext>(this DbContextOptions<TContext> options)
        where TContext : DbContext =>
        new DbContextOptionsBuilder<TContext>(options).ReplaceService<IMigrationsAssembly, SharedAssembly>().Options;

    /// <summary>Models hold services of EF's internal provider, so each provider keeps its own set.</summary>
    private static readonly ConditionalWeakTable<IModelRuntimeInitializer, Set> Sets = new();

    private sealed class Set
    {
        private readonly ConcurrentDictionary<(TypeInfo, string), Lazy<Migration>> _migrations = new();
        private int _warming;

        public Lazy<ModelSnapshot?>? Snapshot;

        public Migration Get(TypeInfo type, string provider, Func<TypeInfo, Migration> create, IEnumerable<TypeInfo> all)
        {
            if (Interlocked.Exchange(ref _warming, 1) == 0)
                // Half the processors: the container start and the other tests share this thread pool.
                _ = Task.Run(() => Parallel.ForEach(all,
                    new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) },
                    item => _ = Entry(item).Value));
            return Entry(type).Value;

            Lazy<Migration> Entry(TypeInfo item) => _migrations.GetOrAdd((item, provider), _ => new Lazy<Migration>(() => create(item)));
        }
    }

    private sealed class SharedAssembly(ICurrentDbContext currentContext, IDbContextOptions options, IMigrationsIdGenerator ids,
        IDiagnosticsLogger<DbLoggerCategory.Migrations> logger, IModelRuntimeInitializer initializer)
        : MigrationsAssembly(currentContext, options, ids, logger)
    {
        private readonly Set _set = Sets.GetOrCreateValue(initializer);

        public override ModelSnapshot? ModelSnapshot =>
            LazyInitializer.EnsureInitialized(ref _set.Snapshot, () => new Lazy<ModelSnapshot?>(() => base.ModelSnapshot)).Value;

        public override Migration CreateMigration(TypeInfo migrationClass, string activeProvider) =>
            _set.Get(migrationClass, activeProvider, type =>
            {
                var migration = base.CreateMigration(type, activeProvider);
                initializer.Initialize(migration.TargetModel);
                return migration;
            }, Migrations.Values);
    }
}
