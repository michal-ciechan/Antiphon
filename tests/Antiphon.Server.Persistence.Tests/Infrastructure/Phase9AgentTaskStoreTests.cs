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

    private static readonly DateTime At = new(2026, 12, 6, 8, 0, 0, DateTimeKind.Utc);
}
