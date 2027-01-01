using System.Data.Common;
using System.Text.Json;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class CompletionHoldIndexTests
{
    private const string Explain = "EXPLAIN (ANALYZE, BUFFERS, WAL, TIMING OFF, FORMAT JSON) ";

    [Test]
    public async Task Next_deadline_seeks_past_expired_holds_in_a_busy_session()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var now = new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, now);
        db.AgentSessions.Add(session);
        for (var i = 1; i <= 2500; i++)
            db.SessionQueuedMessages.Add(new SessionQueuedMessage
            {
                Id = Guid.NewGuid(), AgentSessionId = session.Id, Body = "note", Sequence = i, CreatedAt = now,
                SourceTaskId = Guid.NewGuid(), ContentDigest = "digest", Origin = QueuedMessageOrigin.Delegation,
                HoldUntil = i <= 2000 ? now.AddSeconds(-i) : null,
            });
        await db.SaveChangesAsync();
        // An index already built by the operator must pass the same identity check on upgrade.
        await db.Database.ExecuteSqlRawAsync(HotProbeIndexes.EnsureCompletionHoldSql);
        await db.Database.OpenConnectionAsync();
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();

        // Measure the cost of adding 500 holds as well as retrieving the next one.
        await using var command = new NpgsqlCommand(Explain + """
            UPDATE "SessionQueuedMessages" SET "HoldUntil" = @now + "Sequence" * interval '1 second'
            WHERE "AgentSessionId" = @session AND "HoldUntil" IS NULL
            """, connection);
        command.Parameters.AddWithValue("session", session.Id);
        command.Parameters.AddWithValue("now", now);
        var write = (string)(await command.ExecuteScalarAsync())!;
        await db.Database.ExecuteSqlRawAsync("ANALYZE \"SessionQueuedMessages\"");

        var probePlan = new QueryPlanInterceptor();
        await using var reader = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>(options)
            .AddInterceptors(probePlan).Options);
        var next = await SessionMessageQueueStore.NextCompletionHoldAsync(reader, session.Id, now, CancellationToken.None);
        next.ShouldBe(now.AddSeconds(2001));
        probePlan.Json.ShouldContain("IX_SessionQueuedMessages_CompletionHold");
        using var writePlan = JsonDocument.Parse(write);
        using var readPlan = JsonDocument.Parse(probePlan.Json);
        var update = writePlan.RootElement[0].GetProperty("Plan");
        var probe = readPlan.RootElement[0].GetProperty("Plan");
        Console.WriteLine($"500 holds: WAL bytes={update.GetProperty("WAL Bytes")}, hits={update.GetProperty("Shared Hit Blocks")}, " +
            $"next deadline hits={probe.GetProperty("Shared Hit Blocks")}");
        probe.GetProperty("Shared Hit Blocks").GetInt32().ShouldBeLessThan(15);
    }

    private sealed class QueryPlanInterceptor : DbCommandInterceptor
    {
        public string Json { get; private set; } = "";

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            await using var explain = ((NpgsqlCommand)command).Clone();
            explain.CommandText = Explain + command.CommandText;
            Json = (string)(await explain.ExecuteScalarAsync(cancellationToken))!;
            return result;
        }
    }
}
