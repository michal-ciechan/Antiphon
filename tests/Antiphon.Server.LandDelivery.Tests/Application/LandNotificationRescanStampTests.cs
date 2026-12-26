using System.Data.Common;
using System.Text.Json;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Orchestration;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>The rescan's session stamp: newest receipt prompt of either kind, without reading the session's prompts.</summary>
[Category("Integration")]
public sealed class LandNotificationRescanStampTests
{
    [Test]
    public async Task Stamp_is_the_newest_prompt_and_reads_one_entry_per_kind()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var capture = new Capture();
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>(
            TestDbFixture.CreateDbContextOptions(schema.ConnectionString)).AddInterceptors(capture).Options);
        var started = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        AgentSession Session(SessionStatus status)
        {
            var session = new AgentSession
            {
                Id = Guid.NewGuid(), DefinitionName = "claude", AgentKind = AgentKind.ClaudeCode, Status = status,
                Cwd = Path.GetTempPath(), Cols = 120, Rows = 30, CreatedAt = started, StartedAt = started, LastSeenAt = started,
            };
            db.AgentSessions.Add(session);
            return session;
        }
        void Rows(AgentSession session, string kind, long from, int count)
        {
            for (var i = 0; i < count; i++)
                db.TranscriptEntries.Add(new TranscriptEntry
                {
                    Id = Guid.NewGuid(), AgentSessionId = session.Id, Sequence = from + i, Kind = kind, Text = "text", CreatedAt = started,
                });
        }

        var userLast = Session(SessionStatus.Running);
        Rows(userLast, TranscriptKinds.QueuedUserPrompt, 1, 2000);
        Rows(userLast, TranscriptKinds.UserPrompt, 2001, 3000);
        Rows(userLast, TranscriptKinds.AssistantText, 5001, 5);
        var queuedLast = Session(SessionStatus.Stopped);
        Rows(queuedLast, TranscriptKinds.UserPrompt, 1, 3);
        Rows(queuedLast, TranscriptKinds.QueuedUserPrompt, 4, 1);
        var noPrompt = Session(SessionStatus.Running);
        Rows(noPrompt, TranscriptKinds.AssistantText, 1, 1);
        var empty = Session(SessionStatus.Starting);
        var notAsked = Session(SessionStatus.Running);
        Rows(notAsked, TranscriptKinds.UserPrompt, 1, 1);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await db.Database.ExecuteSqlRawAsync("VACUUM ANALYZE \"TranscriptEntries\"");

        capture.Commands.Clear();
        var stamps = await AgentTaskLandNotificationHostedService.LoadStampsAsync(
            db, [userLast.Id, queuedLast.Id, noPrompt.Id, empty.Id, Guid.NewGuid()], default);

        stamps.OrderBy(s => s.Key).ShouldBe(new Dictionary<Guid, AgentTaskLandNotificationHostedService.SessionRescanStamp>
        {
            [userLast.Id] = new(SessionStatus.Running, started, 5000),
            [queuedLast.Id] = new(SessionStatus.Stopped, started, 4),
            [noPrompt.Id] = new(SessionStatus.Running, started, 0),
            [empty.Id] = new(SessionStatus.Starting, started, 0),
        }.OrderBy(s => s.Key));

        var read = 0L;
        foreach (var (sql, parameters) in capture.Commands.ToArray())
        {
            await using var connection = new NpgsqlConnection(schema.ConnectionString);
            await connection.OpenAsync();
            await using var explain = new NpgsqlCommand("EXPLAIN (ANALYZE, TIMING OFF, FORMAT JSON) " + sql, connection);
            explain.Parameters.AddRange(parameters);
            using var plan = JsonDocument.Parse((string)(await explain.ExecuteScalarAsync())!);
            read += TranscriptRows(plan.RootElement[0].GetProperty("Plan"));
        }
        read.ShouldBe(8, "one entry per session and kind, of 5,000 prompts");
    }

    private static long TranscriptRows(JsonElement node)
    {
        long Value(string name) => node.TryGetProperty(name, out var value) ? (long)value.GetDouble() : 0;
        var own = node.TryGetProperty("Relation Name", out var relation) && relation.GetString() == "TranscriptEntries"
            // PostgreSQL 16 rounds the rows of one loop, so count every lookup as at least one entry.
            ? Math.Max(1, Value("Actual Rows") + Value("Rows Removed by Filter")) * Value("Actual Loops") : 0;
        return own + (node.TryGetProperty("Plans", out var children) ? children.EnumerateArray().Sum(TranscriptRows) : 0);
    }

    private sealed class Capture : DbCommandInterceptor
    {
        public List<(string Sql, NpgsqlParameter[] Parameters)> Commands { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Commands.Add((command.CommandText, command.Parameters.Cast<NpgsqlParameter>().Select(p => p.Clone()).ToArray()));
            return ValueTask.FromResult(result);
        }
    }
}
