using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9AgentTaskCheckStoreTests
{
    private static readonly DateTime Now = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Snapshot_claim_settlement_completion_note_and_blocked_reads_filter_as_the_service_did()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var parentSession = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, Now);
        var runSession = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, Now);
        db.AgentSessions.AddRange(parentSession, runSession);
        var parent = parentSession.Id;
        var checkedTask = Phase9Rows.Task(Now, status: AgentTaskStatus.Working);
        checkedTask.ParentSessionId = parent;
        checkedTask.ReplyTo = AgentTaskReplyTo.Session;
        checkedTask.CheckCount = 2;
        var stamped = Phase9Rows.Task(Now);
        stamped.RootTaskId = checkedTask.Id;
        stamped.ParentSessionId = parent;
        stamped.CompletionNoteQueuedAt = Now;
        var blocked = Phase9Rows.Task(Now, role: AgentTaskRole.Check, status: AgentTaskStatus.Blocked);
        blocked.Result = "reading";
        var blockedEmpty = Phase9Rows.Task(Now, role: AgentTaskRole.Check, status: AgentTaskStatus.Blocked);
        blockedEmpty.Result = "";
        var run = Phase9Rows.Task(Now, sessionId: runSession.Id, role: AgentTaskRole.Check);
        db.AgentTasks.AddRange(checkedTask, stamped, blocked, blockedEmpty, run);
        var queueRoot = Guid.NewGuid();
        db.SessionQueuedMessages.Add(new SessionQueuedMessage
        {
            Id = Guid.NewGuid(), AgentSessionId = parent, Status = QueuedMessageStatus.Sent,
            Origin = QueuedMessageOrigin.Delegation, ConversationKey = $"task:{queueRoot:N}", Body = "done", CreatedAt = Now,
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new AgentTaskCheckStore(db);

        (await store.FindTaskAsync(checkedTask.Id, default)).ShouldNotBeNull().CheckCount.ShouldBe(2);
        (await store.FindRunSessionAsync(run.Id, default)).ShouldBe(run.AgentSessionId);
        (await store.FindSettlementAsync(stamped.Id, default)).ShouldBe(
            new Antiphon.Server.Application.Interfaces.AgentTaskCheckSettlementRow(AgentTaskStatus.Succeeded, stamped.CompletedAt));
        (await store.FindSettlementAsync(Guid.NewGuid(), default)).ShouldBeNull();

        // The claim: a stale view (another check count) writes nothing and reads nothing back.
        var stale = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == checkedTask.Id);
        stale.CheckCount = 1;
        (await store.TryWriteFactsSnapshotAsync(stale, null, "{}", default)).ShouldBe(0);
        (await store.ReadFactsSnapshotAsync(stale, default)).ShouldBeNull();
        var current = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == checkedTask.Id);
        (await store.TryWriteFactsSnapshotAsync(current, "other", "{}", default)).ShouldBe(0);
        (await store.TryWriteFactsSnapshotAsync(current, null, "{\"a\":1}", default)).ShouldBe(1);
        (await store.ReadFactsSnapshotAsync(current, default)).ShouldBe("{\"a\":1}");

        (await store.HasCompletionNoteAsync(parent, checkedTask.Id, default)).ShouldBeTrue("the stamp on a root task");
        (await store.HasCompletionNoteAsync(parent, queueRoot, default)).ShouldBeTrue("a live Delegation queue row");
        (await store.HasCompletionNoteAsync(Guid.NewGuid(), checkedTask.Id, default)).ShouldBeFalse();
        (await store.HasCompletionNoteAsync(parent, Guid.NewGuid(), default)).ShouldBeFalse();
        (await store.FindCheckOwnerAsync(default)).ShouldBeNull();
        db.ChangeTracker.Entries().ShouldBeEmpty();

        var rows = await store.ListBlockedInterpretationsAsync(default);
        rows.Select(r => r.Id).ShouldBe([blocked.Id]);
        db.Entry(rows[0]).State.ShouldBe(EntityState.Unchanged);
    }
}
