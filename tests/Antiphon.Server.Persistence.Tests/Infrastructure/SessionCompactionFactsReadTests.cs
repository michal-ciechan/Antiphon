using System.Collections.Concurrent;
using System.Data.Common;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// The three narrow reads. Activity and fullness do not select Text. The signal read can see
/// /compact, a compact boundary, and /clear.
/// </summary>
[Category("Integration")]
public sealed class SessionCompactionFactsReadTests
{
    private static readonly DateTime At = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Three_narrow_reads_select_text_only_for_compact_signals()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var commands = new ConcurrentQueue<string>();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString, new RecordingInterceptor(commands)));
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        db.AgentSessions.Add(session);
        TranscriptEntry Row(long sequence, string kind, string? text, int? tokens, int? modelCalls, bool? isApiError, int minutes) => new()
        {
            Id = Guid.NewGuid(),
            AgentSessionId = session.Id,
            Sequence = sequence,
            Kind = kind,
            Text = text,
            InputTokens = tokens,
            OutputTokens = tokens is null ? null : 0,
            CacheReadTokens = tokens is null ? null : 0,
            CacheCreationTokens = tokens is null ? null : 0,
            ModelCalls = modelCalls,
            IsApiError = isApiError,
            Model = "m",
            Timestamp = At.AddMinutes(minutes),
            CreatedAt = At.AddMinutes(minutes),
        };
        db.TranscriptEntries.AddRange(
            Row(1, TranscriptKinds.UserPrompt, "hello there", null, null, null, 0),
            Row(2, TranscriptKinds.AssistantText, "usage body", 120_000, 1, null, 1),
            Row(3, TranscriptKinds.UserPrompt, "/compact Focus the summary", null, null, null, 2),
            Row(4, TranscriptKinds.CompactBoundary, "Context compacted (auto)", null, null, null, 3),
            Row(5, TranscriptKinds.UserPrompt, "<command-name>/clear</command-name>", null, null, null, 4),
            Row(6, TranscriptKinds.AssistantText, "stub", 500_000, 1, true, 5),
            Row(10, TranscriptKinds.QueueEnqueue, "QUEUE-SECRET-TEXT", 999_999, null, null, 10));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        commands.Clear();

        var store = new ContextCompactionStore(db);
        var activity = await store.ReadNewestActivityAsync(session.Id, default);
        var signals = await store.ReadCompactSignalsAsync(session.Id, default);
        var usage = await store.ReadUsageInputsAsync(session.Id, default);

        activity.ShouldNotBeNull();
        activity!.Value.Ticks.ShouldBe(At.AddMinutes(10).Ticks);

        signals.Select(s => s.Sequence).ShouldBe([3L, 4L, 5L]);
        signals.Select(s => s.Text).ShouldBe([
            "/compact Focus the summary",
            "Context compacted (auto)",
            "<command-name>/clear</command-name>",
        ]);

        usage.Additive.ShouldNotBeNull();
        usage.Additive!.Sequence.ShouldBe(2);
        usage.Additive.InputTokens.ShouldBe(120_000);
        usage.TurnSum.ShouldNotBeNull();
        usage.TurnSum!.Sequence.ShouldBe(2);
        usage.TurnSum.InputTokens.ShouldBe(120_000);

        var sql = commands.ToArray();
        var activitySql = sql.Where(c => c.Contains("MAX(COALESCE", StringComparison.Ordinal)).ShouldHaveSingleItem();
        var usageSql = sql.Where(c => c.Contains("turnsum", StringComparison.Ordinal)).ShouldHaveSingleItem();
        activitySql.Contains("\"Text\"", StringComparison.Ordinal).ShouldBeFalse();
        usageSql.Contains("\"Text\"", StringComparison.Ordinal).ShouldBeFalse();
        sql.ShouldContain(c => c.Contains("\"Text\"", StringComparison.Ordinal));
    }

    private sealed class RecordingInterceptor(ConcurrentQueue<string> commands) : DbCommandInterceptor
    {
        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            commands.Enqueue(command.CommandText);
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            commands.Enqueue(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }
}
