using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// CARD-1729 Phase 9, round (d): the task store's card fence and the polled-report generation stamp.
/// </summary>
[Category("Integration")]
public sealed class Phase9AgentTaskStoreTests
{
    [Test]
    public async Task Card_row_lock_waits_for_the_holder()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        Guid cardId;
        await using (var seed = new AppDbContext(options))
            cardId = (await Phase9Rows.BoardWithCardAsync(seed, "P9-1729")).CardId;

        await using var held = new AppDbContext(options);
        await using var waiting = new AppDbContext(options);
        var heldStore = new AgentTaskStore(held);
        await using var first = await heldStore.BeginAsync(CancellationToken.None);
        await heldStore.LockCardForNoKeyUpdateAsync(cardId, CancellationToken.None);
        var rowWait = new AgentTaskStore(waiting).LockCardForNoKeyUpdateAsync(cardId, CancellationToken.None);
        await Task.Delay(300);
        rowWait.IsCompleted.ShouldBeFalse("SELECT 1 FOR NO KEY UPDATE waits for the first transaction");

        await first.CommitAsync(CancellationToken.None);
        await rowWait;
    }

    /// <summary>
    /// CARD-2941. case: the time of a session's newest line was the maximum over its whole history. mutation: return to the
    /// maximum, or drop the order. red: the statement aggregates, or an older line answers.
    /// </summary>
    [Test]
    public async Task C2941_The_newest_line_answers_from_one_row()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        var other = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        db.AgentSessions.AddRange(session, other);
        foreach (var (owner, sequence, minute) in new[] { (session, 2, 5), (session, 1, 1), (session, 3, 9), (other, 7, 30) })
            db.TranscriptEntries.Add(new TranscriptEntry
            {
                Id = Guid.NewGuid(), AgentSessionId = owner.Id, Sequence = sequence, Kind = "AssistantText",
                Text = "line", CreatedAt = At.AddMinutes(minute),
            });
        await db.SaveChangesAsync();
        var store = new AgentTaskStore(db);

        (await store.LatestTranscriptAtAsync(session.Id, CancellationToken.None)).ShouldBe(At.AddMinutes(9));
        (await store.LatestTranscriptAtAsync(Guid.NewGuid(), CancellationToken.None)).ShouldBeNull();
        var sql = AgentTaskStore.LatestTranscriptAt(db, session.Id).ToQueryString();
        sql.ShouldContain("ORDER BY t.\"Sequence\" DESC");
        sql.ShouldNotContain("max(");
    }

    [Test]
    public async Task StampPolledReport_updates_only_the_matching_generation()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        var task = Phase9Rows.Task(At, session.Id);
        task.ParentSessionId = session.Id;
        await using (var seed = new AppDbContext(options))
        {
            seed.AgentSessions.Add(session);
            seed.AgentTasks.Add(task);
            await seed.SaveChangesAsync();
        }

        var now = At.AddMinutes(6);
        var mismatch = new AgentTask
        {
            Status = task.Status,
            CompletedAt = task.CompletedAt,
            ConcurrencyToken = Guid.NewGuid(),
        };
        await using (var db = new AppDbContext(options))
        {
            var store = new AgentTaskStore(db);
            (await store.StampPolledReportAsync(task.Id, mismatch, session.Id, "report", now, CancellationToken.None)).ShouldBe(0);
            (await store.StampPolledReportAsync(task.Id, task, session.Id, "report", now, CancellationToken.None)).ShouldBe(1);
        }

        await using var verify = new AppDbContext(options);
        var row = await verify.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == task.Id);
        row.ReceivedReportSessionId.ShouldBe(session.Id);
        row.LastPolledResultAt.ShouldBe(now);
        row.ReceivedReportCompletedAt.ShouldBe(task.CompletedAt);
    }

    /// <summary>
    /// CARD-2940. mutation: read the whole row. red: Goal is there. mutation: leave one more column out. red: that column.
    /// </summary>
    [Test]
    public async Task Listed_rows_have_every_column_except_the_long_texts()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        var task = Phase9Rows.Task(At, null);
        await using var db = new AppDbContext(options);
        var columns = db.Model.FindEntityType(typeof(AgentTask))!.GetProperties().ToList();
        columns.ShouldAllBe(column => column.PropertyInfo != null, "a column without a property would be missing from the list");
        foreach (var column in columns.Where(column => !column.IsKey() && !column.IsForeignKey()))
        {
            var property = column.PropertyInfo!;
            object? value = (Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType) switch
            {
                var type when type == typeof(string) => column.GetColumnType() == "jsonb" ? "{}" : "x",
                var type when type == typeof(DateTime) => At.AddMinutes(columns.IndexOf(column)),
                var type when type == typeof(int) => columns.IndexOf(column) + 1,
                var type when type == typeof(long) => columns.IndexOf(column) + 1L,
                var type when type == typeof(decimal) => columns.IndexOf(column) + 1m,
                var type when type == typeof(Guid) => Guid.NewGuid(),
                var type when type == typeof(bool) => true,
                _ => null,
            };
            if (value != null)
                property.SetValue(task, value);
        }
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync();

        var listed = (await new AgentTaskStore(db).LoadListCandidatesAsync(null, null, true, null, false, CancellationToken.None))
            .ShouldHaveSingleItem();

        var stored = await db.AgentTasks.AsNoTracking().SingleAsync();
        foreach (var property in columns.Select(column => column.PropertyInfo!))
        {
            if (property.Name is "Goal" or "Result" or "CheckFactsSnapshotJson" or "WorktreeBasePreviewJson" or "ProgressBaselineJson"
                or "NextHandoff")
                (property.GetValue(listed) as string).ShouldBeNullOrEmpty(property.Name);
            else
                property.GetValue(listed).ShouldBe(property.GetValue(stored), property.Name);
        }
    }

    private static readonly DateTime At = new(2026, 12, 6, 8, 0, 0, DateTimeKind.Utc);
}
