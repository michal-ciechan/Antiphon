using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// CARD-1729 Phase 9, round (d): the reply store's review-row lock and the set-based queue-hold clear.
/// </summary>
[Category("Integration")]
public sealed class Phase9AgentTaskReplyStoreTests
{
    private static readonly DateTime At = new(2026, 12, 10, 9, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Task_row_lock_waits_for_the_holder()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        var task = Phase9Rows.Task(At, session.Id, status: AgentTaskStatus.Working);
        await using (var seed = new AppDbContext(options))
        {
            seed.AgentSessions.Add(session);
            seed.AgentTasks.Add(task);
            await seed.SaveChangesAsync();
        }

        await using var held = new AppDbContext(options);
        await using var waiting = new AppDbContext(options);
        var heldStore = new AgentTaskReplyStore(held);
        await using var first = await heldStore.BeginAsync(CancellationToken.None);
        await heldStore.LockTaskForUpdateAsync(task.Id, CancellationToken.None);
        var rowWait = new AgentTaskReplyStore(waiting).LockTaskForUpdateAsync(task.Id, CancellationToken.None);
        await Task.Delay(300);
        rowWait.IsCompleted.ShouldBeFalse("SELECT 1 FROM \"AgentTasks\" FOR UPDATE waits for the first transaction");

        await first.CommitAsync(CancellationToken.None);
        await rowWait;
    }

    [Test]
    public async Task ClearQueueHold_nulls_only_the_named_row()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        var named = new SessionQueuedMessage
        {
            Id = Guid.NewGuid(), AgentSessionId = session.Id, Sequence = 1, Body = "held",
            Origin = QueuedMessageOrigin.Delegation, Status = QueuedMessageStatus.Pending,
            CreatedAt = At, HoldUntil = At.AddHours(1),
        };
        var other = new SessionQueuedMessage
        {
            Id = Guid.NewGuid(), AgentSessionId = session.Id, Sequence = 2, Body = "kept",
            Origin = QueuedMessageOrigin.Delegation, Status = QueuedMessageStatus.Pending,
            CreatedAt = At, HoldUntil = At.AddHours(2),
        };
        await using (var seed = new AppDbContext(options))
        {
            seed.AgentSessions.Add(session);
            seed.SessionQueuedMessages.AddRange(named, other);
            await seed.SaveChangesAsync();
        }

        await using (var db = new AppDbContext(options))
        {
            var updated = await new AgentTaskReplyStore(db).ClearQueueHoldAsync(named.Id, CancellationToken.None);
            updated.ShouldBe(1);
        }

        await using var verify = new AppDbContext(options);
        var rows = await verify.SessionQueuedMessages.AsNoTracking().OrderBy(m => m.Sequence).ToListAsync();
        rows.Select(m => (m.Id, m.HoldUntil)).ShouldBe([(named.Id, (DateTime?)null), (other.Id, At.AddHours(2))]);
    }
}
