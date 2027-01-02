using System.Data.Common;
using System.Text.Json;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Migrations;
using Antiphon.Tests.Infrastructure;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

/// <summary>
/// CARD-2012. The warm-pool alias-history check is an existence probe on
/// <see cref="PoolDelegateReleaseQueries.WithRequestedAlias"/> by agent, and a heap of tasks that
/// never requested an alias must not be scanned. CARD-2941: the index holds every assigned task,
/// so the pool sweep, which reads the tasks of its agents in every tick, seeks as well.
/// </summary>
[Category("Integration")]
public sealed class RequestedModelAliasAgentIndexTests
{
    private const string IndexName = HotProbeIndexes.TaskAgentName;
    private static readonly DateTime At = new(2026, 12, 26, 0, 0, 0, DateTimeKind.Utc);

    [Test]
    [Timeout(120_000)]
    public async Task Alias_history_check_uses_the_agent_index()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        (await db.Database.GetAppliedMigrationsAsync())
            .ShouldContain(id => id.EndsWith("_IndexTaskAgentAndParent", StringComparison.Ordinal));

        var definition = await db.Database.SqlQueryRaw<string>("""
            SELECT indexdef AS "Value" FROM pg_indexes
            WHERE schemaname = current_schema() AND indexname = {0}
            """, IndexName).SingleAsync();
        definition.ShouldContain("(\"AgentId\")");
        definition.ShouldContain(HotProbeIndexes.TaskAgentFilter);
        (await db.Database.SqlQueryRaw<int>("""
            SELECT count(*)::int AS "Value" FROM pg_indexes
            WHERE schemaname = current_schema() AND indexname = 'IX_AgentTasks_AgentId'
            """).SingleAsync()).ShouldBe(0, "the index on every assigned task replaces the one on tasks with an alias");

        var aliased = Guid.NewGuid();
        var clean = Guid.NewGuid();
        var filler = Guid.NewGuid();
        var rows = new List<AgentTask>(2501);
        var hit = Phase9Rows.Task(At);
        hit.AgentId = aliased;
        hit.RequestedModelAlias = "opus";
        rows.Add(hit);
        for (var i = 0; i < 2500; i++)
        {
            var row = Phase9Rows.Task(At);
            row.AgentId = i % 2 == 0 ? filler : clean;
            rows.Add(row);
        }

        db.AgentTasks.AddRange(rows);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await db.Database.ExecuteSqlRawAsync("""ANALYZE "AgentTasks";""");

        (await PoolDelegateReleaseQueries.WithRequestedAlias(db).AnyAsync(t => t.AgentId == aliased)).ShouldBeTrue();
        (await PoolDelegateReleaseQueries.WithRequestedAlias(db).AnyAsync(t => t.AgentId == clean)).ShouldBeFalse();

        var query = PoolDelegateReleaseQueries.WithRequestedAlias(db).Where(t => t.AgentId == aliased);
        await using var command = query.CreateDbCommand();
        command.CommandText = "EXPLAIN " + command.CommandText;
        if (command.Connection!.State != System.Data.ConnectionState.Open)
            await command.Connection.OpenAsync();
        var plan = new List<string>();
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
                plan.Add(reader.GetString(0));
        }

        string.Join('\n', plan).ShouldContain(IndexName);
    }

    [Test]
    [Timeout(120_000)]
    public async Task Tasks_of_an_agent_and_of_a_parent_session_are_read_without_scanning_every_task()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var agent = Guid.NewGuid();
        var parent = Guid.NewGuid();
        var mine = Phase9Rows.Task(At);
        mine.AgentId = agent;
        mine.ParentSessionId = parent;
        db.AgentTasks.Add(mine);
        for (var i = 0; i < 5000; i++)
        {
            var row = Phase9Rows.Task(At);
            row.AgentId = Guid.NewGuid();
            row.ParentSessionId = Guid.NewGuid();
            db.AgentTasks.Add(row);
        }

        await db.SaveChangesAsync();
        // An index the operator built before the upgrade passes the same identity check.
        await db.Database.ExecuteSqlRawAsync(HotProbeIndexes.EnsureTaskOwnerSql);
        await db.Database.ExecuteSqlRawAsync("""VACUUM ANALYZE "AgentTasks";""");

        var pages = new PagesInterceptor();
        await using var reader = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>(options)
            .AddInterceptors(pages).Options);
        var dispatcher = new AgentTaskDispatcherStore(reader, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!);
        Guid[] agents = [agent, Guid.NewGuid()];
        (await dispatcher.ListPoolReleaseTasksAsync(agents, default)).ShouldHaveSingleItem().Id.ShouldBe(mine.Id);
        (await dispatcher.ListWarmPoolRunnerTasksNewestFirstAsync(agents, default)).ShouldBeEmpty();
        (await new OrchestratorInvestigationSweepStore(reader).ListDispatchTimesAsync(parent, default)).ShouldBe([At]);

        pages.Read.Count.ShouldBe(3);
        pages.Read.ShouldAllBe(read => read < 20);
    }

    /// <summary>
    /// An operator may build the new index before the upgrade, and the check before the build takes it under any name, also
    /// the old one's. mutation: drop the old name without looking. red: no index on AgentId is left.
    /// </summary>
    [Test]
    [Timeout(120_000)]
    [Arguments("\"RequestedModelAlias\" IS NOT NULL", HotProbeIndexes.TaskAgentName)]
    [Arguments("\"AgentId\" IS NOT NULL", "IX_AgentTasks_AgentId")]
    public async Task The_upgrade_always_leaves_one_index_on_every_assigned_task(string filterBefore, string nameAfter)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        await db.Database.ExecuteSqlRawAsync($"""
            DROP INDEX "{HotProbeIndexes.TaskAgentName}";
            CREATE INDEX "IX_AgentTasks_AgentId" ON "AgentTasks" ("AgentId") WHERE {filterBefore};
            """);

        foreach (var command in new IndexTaskAgentAndParent().UpOperations.Cast<SqlOperation>())
            await db.Database.ExecuteSqlRawAsync(command.Sql);

        var left = await db.Database.SqlQueryRaw<string>("""
            SELECT indexname || ': ' || indexdef AS "Value" FROM pg_indexes
            WHERE schemaname = current_schema() AND tablename = 'AgentTasks' AND indexdef LIKE '%("AgentId")%'
            """).ToListAsync();
        left.ShouldHaveSingleItem().ShouldStartWith(nameAfter + ": ");
        left[0].ShouldEndWith(HotProbeIndexes.TaskAgentFilter);
    }

    private sealed class PagesInterceptor : DbCommandInterceptor
    {
        public List<int> Read { get; } = [];

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            await using var explain = ((NpgsqlCommand)command).Clone();
            explain.CommandText = "EXPLAIN (ANALYZE, BUFFERS, TIMING OFF, FORMAT JSON) " + command.CommandText;
            using var plan = JsonDocument.Parse((string)(await explain.ExecuteScalarAsync(cancellationToken))!);
            var root = plan.RootElement[0].GetProperty("Plan");
            Read.Add(root.GetProperty("Shared Hit Blocks").GetInt32() + root.GetProperty("Shared Read Blocks").GetInt32());
            return result;
        }
    }
}
