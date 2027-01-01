using System.Text.Json;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class CompletionHoldIndexTests
{
    [Test]
    public async Task Next_deadline_seeks_past_expired_holds_in_a_busy_session()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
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
        async Task<string> ExplainAsync(string sql)
        {
            await using var command = new NpgsqlCommand("EXPLAIN (ANALYZE, BUFFERS, WAL, TIMING OFF, FORMAT JSON) " + sql, connection);
            command.Parameters.AddWithValue("session", session.Id);
            command.Parameters.AddWithValue("now", now);
            return (string)(await command.ExecuteScalarAsync())!;
        }

        // Measure the cost of adding 500 holds as well as retrieving the next one.
        var write = await ExplainAsync("""
            UPDATE "SessionQueuedMessages" SET "HoldUntil" = @now + "Sequence" * interval '1 second'
            WHERE "AgentSessionId" = @session AND "HoldUntil" IS NULL
            """);
        await db.Database.ExecuteSqlRawAsync("ANALYZE \"SessionQueuedMessages\"");
        // CompletionNoteWorkHostedService.FlushAsync
        const string next = """
            SELECT min("HoldUntil") FROM "SessionQueuedMessages"
            WHERE "AgentSessionId" = @session AND "Status" = 0 AND "DeliveryAttempts" = 0
                AND "SourceTaskId" IS NOT NULL AND "ContentDigest" IS NOT NULL AND "HoldUntil" > @now
            """;
        var read = await ExplainAsync(next);
        using var writePlan = JsonDocument.Parse(write);
        using var readPlan = JsonDocument.Parse(read);
        var update = writePlan.RootElement[0].GetProperty("Plan");
        var probe = readPlan.RootElement[0].GetProperty("Plan");
        Console.WriteLine($"500 holds: WAL bytes={update.GetProperty("WAL Bytes")}, hits={update.GetProperty("Shared Hit Blocks")}, " +
            $"next deadline hits={probe.GetProperty("Shared Hit Blocks")}");
        await using var query = new NpgsqlCommand(next, connection);
        query.Parameters.AddWithValue("session", session.Id);
        query.Parameters.AddWithValue("now", now);
        (await query.ExecuteScalarAsync()).ShouldBe(now.AddSeconds(2001));
        read.ShouldContain("IX_SessionQueuedMessages_CompletionHold");
        probe.GetProperty("Shared Hit Blocks").GetInt32().ShouldBeLessThan(15);
    }
}
