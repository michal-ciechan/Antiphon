using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Shouldly;
using TUnit.Core;
using Antiphon.Tests.TestHelpers;

namespace Antiphon.Migrations.Tests;

[Category("Integration")]
[MigrationTarget(RequestedModelAliasSchema.MigrationId, needsPredecessor: true)]
public sealed class RequestedModelAliasHistoricalSeedTests
{
    [Test]
    public async Task Historical_seed_can_write_an_alias_before_the_migration(CancellationToken ct)
    {
        const string predecessor = "20261119045705_AddLandVerificationFailure";
        await using var historical = await MigrationDatabase.ClonePredecessorAsync(RequestedModelAliasSchema.MigrationId, ct);
        var options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(historical.ConnectionString).Options;
        await using var unmodified = new AppDbContext(options);
        var before = (await unmodified.Database.GetAppliedMigrationsAsync(ct)).ToArray();
        before.Last().ShouldBe(predecessor);
        (await unmodified.Database.SqlQueryRaw<bool>("""
            SELECT EXISTS (
                SELECT 1 FROM information_schema.columns
                WHERE table_schema = current_schema() AND table_name = 'AgentTasks'
                  AND column_name = 'RequestedModelAlias') AS "Value"
            """).SingleAsync(ct)).ShouldBeFalse();

        var fixtureOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(historical.ConnectionString)
            .AddInterceptors(RequestedModelAliasSchema.Interceptor)
            .Options;
        // Seed the predecessor schema with its own columns plus the alias. The current entity also
        // maps later additive columns (the caller report receipt), which this schema does not have.
        var id = Guid.NewGuid();
        await using (var fixture = new AppDbContext(fixtureOptions))
        {
            await fixture.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "AgentTasks" ("Id", "RootTaskId", "Depth", "Title", "Goal", "Kind", "Role", "ModelLevel",
                    "Attempt", "MaxAttempts", "Workspace", "WorkingDirectory", "Ephemeral", "Status", "ReplyTo",
                    "ConcurrencyToken", "CreatedAt", "TokensIn", "TokensOut", "CostUsd", "RequestedModelAlias")
                VALUES ({id}, {id}, {0}, {"alias"}, {"preserve"}, {0}, {0}, {0}, {1}, {2}, {1},
                    {"/tmp/requested-model-alias"}, {false}, {0}, {0}, {Guid.NewGuid()}, {DateTime.UtcNow}, {0L}, {0L}, {0m},
                    {"gpt-6.2-astra"})
                """, ct);
        }

        (await unmodified.AgentTasks.Where(task => task.Id == id).Select(task => task.RequestedModelAlias).SingleAsync(ct))
            .ShouldBe("gpt-6.2-astra");
        (await unmodified.Database.GetAppliedMigrationsAsync(ct)).ShouldBe(before);
    }

}
