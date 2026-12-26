using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.Infrastructure;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

/// <summary>
/// CARD-2012. The warm-pool alias-history check is an existence probe on
/// <see cref="PoolDelegateReleaseQueries.WithRequestedAlias"/> by agent. The partial index
/// covers that predicate; a heap of tasks that never requested an alias must not be scanned.
/// </summary>
[Category("Integration")]
public sealed class RequestedModelAliasAgentIndexTests
{
    private const string IndexName = "IX_AgentTasks_AgentId";
    private static readonly DateTime At = new(2026, 12, 26, 0, 0, 0, DateTimeKind.Utc);

    [Test]
    [Timeout(120_000)]
    public async Task Alias_history_check_uses_the_partial_agent_index()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        (await db.Database.GetAppliedMigrationsAsync())
            .ShouldContain(id => id.EndsWith("_AddAgentTaskAliasHistoryIndex", StringComparison.Ordinal));

        var definition = await db.Database.SqlQueryRaw<string>("""
            SELECT indexdef AS "Value" FROM pg_indexes
            WHERE schemaname = current_schema() AND indexname = {0}
            """, IndexName).SingleAsync();
        definition.ShouldContain("(\"AgentId\")");
        definition.ShouldContain("\"RequestedModelAlias\" IS NOT NULL");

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
}
