using System.Text.Json;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Shouldly;

namespace Antiphon.Tests.Application;

/// <summary>
/// The ensure reads brief evidence from its own session only. The first test holds the cost of those
/// reads, the others hold every place a counted prompt or queue row can be.
/// </summary>
public partial class DelegationDispatchRecoveryBoundaryTests
{
    [Test]
    public async Task Brief_evidence_reads_only_its_own_session()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var seeded = await SeedCurrentAsync(schema.ConnectionString, "Find this brief without reading every session.");
        try
        {
            var marker = DelegationReportFormatter.TaskMarker(seeded.TaskId);
            var row = HealthyRow(seeded, seeded.Goal);
            await using (var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString)))
            {
                db.SessionQueuedMessages.Add(row);
                db.TranscriptEntries.Add(Prompt(seeded, row.Body, 1));
                await db.SaveChangesAsync();
            }

            await using var connection = new NpgsqlConnection(schema.ConnectionString);
            await connection.OpenAsync();
            await using (var seed = new NpgsqlCommand("""
                INSERT INTO "AgentSessions" SELECT (jsonb_populate_record(s, jsonb_build_object('Id', md5('brief-search-' || n)::uuid))).*
                FROM "AgentSessions" s, generate_series(1, 50) n WHERE s."Id" = @session;
                INSERT INTO "TranscriptEntries" ("Id", "AgentSessionId", "Sequence", "Kind", "Text", "Timestamp", "CreatedAt")
                SELECT gen_random_uuid(), md5('brief-search-' || (1 + n % 50))::uuid, n,
                    CASE WHEN n % 2 = 0 THEN 'UserPrompt' ELSE 'QueuedUserPrompt' END, 'other work ' || n, now(), now()
                FROM generate_series(1, 20000) n;
                INSERT INTO "SessionQueuedMessages" ("Id", "AgentSessionId", "Body", "Status", "Sequence", "Origin", "CreatedAt", "DeliveryAttempts")
                SELECT gen_random_uuid(), md5('brief-search-' || (1 + n % 50))::uuid, 'other work ' || n, 1, n, 0, now(), 1
                FROM generate_series(1, 20000) n;
                ANALYZE "TranscriptEntries";
                ANALYZE "SessionQueuedMessages";
                """, connection))
            {
                seed.Parameters.AddWithValue("session", seeded.SessionId);
                await seed.ExecuteNonQueryAsync();
            }

            var capture = new TranscriptCommandCapture();
            var options = new DbContextOptionsBuilder<AppDbContext>(TestDbFixture.CreateDbContextOptions(schema.ConnectionString))
                .AddInterceptors(capture).Options;
            await using (var db = new AppDbContext(options))
            {
                var store = new SessionMessageQueueStore(db);
                (await store.ListBriefPromptsAsync(seeded.SessionId, marker, CancellationToken.None))
                    .Select(p => p.Sequence).ShouldBe([1L]);
                (await store.ListBriefRelatedAsync(
                        seeded.SessionId, seeded.TaskId, "task-input:" + seeded.TaskId.ToString("D") + ":", marker, CancellationToken.None))
                    .Select(m => m.Id).ShouldBe([row.Id]);
                (await store.ListBriefCustodyAsync(seeded.SessionId, [row.Id], CancellationToken.None)).ShouldBeEmpty();
            }

            capture.Commands.Count.ShouldBe(3);
            foreach (var sql in capture.Commands)
            {
                await using var explain = new NpgsqlCommand("EXPLAIN (ANALYZE, FORMAT JSON) " + sql.Sql, connection);
                explain.Parameters.AddRange(sql.Parameters.Select(p => p.Clone()).ToArray());
                using var plan = JsonDocument.Parse((string)(await explain.ExecuteScalarAsync())!);
                foreach (var node in TranscriptPlanAssertions.Nodes(plan.RootElement))
                {
                    TranscriptPlanAssertions.Property(node, "Node Type").ShouldNotContain("Seq Scan", customMessage: sql.Sql);
                    if (node.TryGetProperty("Rows Removed by Filter", out var removed))
                        removed.GetInt64().ShouldBeLessThanOrEqualTo(1, sql.Sql);
                }
            }
        }
        finally
        {
            if (Directory.Exists(seeded.Directory))
                Directory.Delete(seeded.Directory, true);
        }
    }

    /// <summary>
    /// A complete prompt of this session counts whatever the session's state or the order of storage.
    /// Production holds briefs stored after their session ended, so "still running" is no safe bound.
    /// </summary>
    [Test]
    [Arguments("in-window", "Received")]
    [Arguments("stored-after-session-ended", "Received")]
    [Arguments("stored-long-after-its-timestamp", "Received")]
    [Arguments("session-older-than-the-task", "Received")]
    [Arguments("undated-past-the-delivery-floor", "Received")]
    [Arguments("queued-kind-without-a-row", "Uncertain")]
    [Arguments("undated-without-a-row", "Uncertain")]
    [Arguments("stored-after-session-ended-without-a-row", "Uncertain")]
    [Arguments("runner-clock-behind-dispatch", "AttemptOwned")]
    [Arguments("other-session-only", "Absent")]
    public async Task Brief_prompt_is_found_wherever_it_counts(string condition, string expected)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var seeded = await SeedCurrentAsync(schema.ConnectionString, "Deliver this brief once.");
        try
        {
            var row = HealthyRow(seeded, seeded.Goal);
            row.Status = QueuedMessageStatus.Sent;
            row.SentAt = seeded.DispatchedAt;
            row.DeliveryAttempts = 1;
            var prompt = Prompt(seeded, row.Body, 7);
            var other = SessionRow(Guid.NewGuid(), seeded.Directory, seeded.StartedAt);
            await using (var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString)))
            {
                var session = await db.AgentSessions.SingleAsync(s => s.Id == seeded.SessionId);
                if (condition.StartsWith("stored-after-session-ended", StringComparison.Ordinal))
                {
                    session.Status = SessionStatus.Stopped;
                    session.EndedAt = seeded.DispatchedAt.AddSeconds(5);
                    prompt.CreatedAt = seeded.DispatchedAt.AddHours(3);
                }
                else if (condition == "stored-long-after-its-timestamp")
                    prompt.CreatedAt = seeded.DispatchedAt.AddDays(2);
                else if (condition == "session-older-than-the-task")
                    session.CreatedAt = seeded.DispatchedAt.AddDays(-30);
                else if (condition == "undated-past-the-delivery-floor")
                {
                    prompt.Timestamp = null;
                    row.LastDeliveryBaselineSequence = 6;
                }
                else if (condition == "queued-kind-without-a-row")
                    prompt.Kind = TranscriptKinds.QueuedUserPrompt;
                else if (condition == "undated-without-a-row")
                    prompt.Timestamp = null;
                else if (condition == "runner-clock-behind-dispatch")
                    prompt.Timestamp = seeded.DispatchedAt.AddSeconds(-5);
                else if (condition == "other-session-only")
                {
                    db.AgentSessions.Add(other);
                    prompt.AgentSessionId = other.Id;
                }

                if (!condition.EndsWith("without-a-row", StringComparison.Ordinal) && condition != "other-session-only")
                    db.SessionQueuedMessages.Add(row);
                db.TranscriptEntries.Add(prompt);
                await db.SaveChangesAsync();
            }

            await using (var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString)))
                (await new SessionMessageQueueStore(db).ListBriefPromptsAsync(
                        seeded.SessionId, DelegationReportFormatter.TaskMarker(seeded.TaskId), CancellationToken.None))
                    .Count.ShouldBe(condition == "other-session-only" ? 0 : 1, condition);

            await using var queue = await OpenQueueAsync(schema.ConnectionString);
            var result = await queue.Queue.EnsureDispatchBriefAsync(RequestFor(seeded), CancellationToken.None);
            result.Kind.ToString().ShouldBe(expected, condition);
            result.Inserted.ShouldBe(expected == "Absent", condition);
        }
        finally
        {
            if (Directory.Exists(seeded.Directory))
                Directory.Delete(seeded.Directory, true);
        }
    }

    /// <summary>Each way a queue row of this session is related to the task, alone, holds the ensure or answers it.</summary>
    [Test]
    [Arguments("execution-task")]
    [Arguments("source-task")]
    [Arguments("correlation-key")]
    [Arguments("body-marker")]
    [Arguments("spill-marker")]
    [Arguments("covered-by-related")]
    public async Task Brief_queue_row_is_found_by_each_relation(string relation)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var seeded = await SeedCurrentAsync(schema.ConnectionString, "Any trace of this brief blocks a second one.");
        try
        {
            var marker = DelegationReportFormatter.TaskMarker(seeded.TaskId);
            var row = HealthyRow(seeded, seeded.Goal);
            row.ExecutionTaskId = null;
            row.Body = "no identity here";
            switch (relation)
            {
                case "execution-task": row.ExecutionTaskId = seeded.TaskId; break;
                case "source-task": row.SourceTaskId = seeded.TaskId; break;
                case "correlation-key": row.ConversationKey = "task-input:" + seeded.TaskId.ToString("D") + ":note"; break;
                case "body-marker": row.Body = marker + " only"; break;
                case "spill-marker": row.RemoteSpillBody = marker + " only"; break;
            }

            await using (var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString)))
            {
                if (relation == "covered-by-related")
                {
                    // The leader precedes this dispatch, so only the row it covers is current evidence.
                    var leader = HealthyRow(seeded, seeded.Goal);
                    leader.CreatedAt = seeded.DispatchedAt.AddMinutes(-30);
                    row.Sequence = 2;
                    row.RulesCoveredByMessageId = leader.Id;
                    db.SessionQueuedMessages.Add(leader);
                }

                db.SessionQueuedMessages.Add(row);
                await db.SaveChangesAsync();
            }

            await using var queue = await OpenQueueAsync(schema.ConnectionString);
            var result = await queue.Queue.EnsureDispatchBriefAsync(RequestFor(seeded), CancellationToken.None);
            result.Kind.ShouldBe(DispatchBriefKind.Uncertain, relation);
            result.Inserted.ShouldBeFalse(relation);
        }
        finally
        {
            if (Directory.Exists(seeded.Directory))
                Directory.Delete(seeded.Directory, true);
        }
    }
}
