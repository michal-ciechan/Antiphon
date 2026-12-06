using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9ParkedMessageSweepStoreTests
{
    private static readonly DateTime At = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Candidate_and_owner_reads_filter_project_and_order_as_the_sweep_did()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var idle = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Failed, At.AddHours(-2));
        var busy = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At.AddHours(-2));
        var rules = Phase9Rows.Session(AgentKind.Grok, SessionStatus.Running, At.AddHours(-2));
        rules.GrokRulesState = GrokRulesState.Pending;
        db.AgentSessions.AddRange(idle, busy, rules);
        var floor = At.AddMinutes(-10);
        var old = At.AddMinutes(-30);

        var match = Message(idle.Id, QueuedMessageOrigin.Delegation, old, new string('x', 100));
        var keyed = Message(idle.Id, QueuedMessageOrigin.Check, old, "keyed", conversationKey: "task-input:abc");
        var retried = Message(idle.Id, QueuedMessageOrigin.System, At.AddHours(-1), "retried");
        retried.LastDeliveryStartedAt = old;
        db.SessionQueuedMessages.AddRange(
            match, keyed, retried,
            Message(idle.Id, QueuedMessageOrigin.Ui, old, "human"),
            Message(idle.Id, QueuedMessageOrigin.Delegation, old, "under the cap", attempts: 2),
            Message(idle.Id, QueuedMessageOrigin.Delegation, At, "too young"),
            Message(idle.Id, QueuedMessageOrigin.Delegation, old, "other key", conversationKey: "completion:1"),
            Message(idle.Id, QueuedMessageOrigin.Delegation, old, "sent", status: QueuedMessageStatus.Sent),
            Message(busy.Id, QueuedMessageOrigin.Delegation, old, "open task"),
            Message(rules.Id, QueuedMessageOrigin.Delegation, old, "rules pending"));
        var sourced = Message(idle.Id, QueuedMessageOrigin.Delegation, old, "sourced");
        sourced.SourceTaskId = Guid.NewGuid();
        var refresh = Message(idle.Id, QueuedMessageOrigin.Delegation, old, "refresh");
        refresh.RulesRefreshKey = "r1";
        db.SessionQueuedMessages.AddRange(sourced, refresh);

        var earlier = Phase9Rows.Task(old.AddMinutes(-20), sessionId: idle.Id);
        var owner = Phase9Rows.Task(old.AddMinutes(-5), sessionId: idle.Id);
        var later = Phase9Rows.Task(old.AddMinutes(1), sessionId: idle.Id);
        var open = Phase9Rows.Task(old, sessionId: busy.Id, status: AgentTaskStatus.Blocked);
        db.AgentTasks.AddRange(earlier, owner, later, open);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new ParkedMessageSweepStore(db);

        var candidates = await store.ListCandidatesAsync(3, floor, default);
        candidates.Select(c => c.Id).Order().ShouldBe(new[] { match.Id, keyed.Id, retried.Id }.Order());
        var read = candidates.Single(c => c.Id == match.Id);
        read.ShouldBe(new ParkedMessageCandidate(
            match.Id, idle.Id, QueuedMessageOrigin.Delegation, 3, old, null, null, new string('x', 80)));
        candidates.Single(c => c.Id == keyed.Id).ConversationKey.ShouldBe("task-input:abc");
        (await store.ListCandidatesAsync(4, floor, default)).ShouldBeEmpty();

        (await store.ReadOwnerAsync(idle.Id, old, default)).ShouldBe(new(owner.Id, AgentTaskStatus.Succeeded),
            "the newest dispatched no later than five seconds after the message");
        (await store.ReadOwnerAsync(idle.Id, old.AddMinutes(1).AddSeconds(-5), default))!.Id.ShouldBe(later.Id);
        (await store.ReadOwnerAsync(idle.Id, old.AddHours(-1), default)).ShouldBeNull();
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }

    private static SessionQueuedMessage Message(Guid sessionId, QueuedMessageOrigin origin, DateTime created, string body,
        int attempts = 3, string? conversationKey = null, QueuedMessageStatus status = QueuedMessageStatus.Pending) => new()
    {
        Id = Guid.NewGuid(), AgentSessionId = sessionId, Origin = origin, Status = status, Body = body,
        DeliveryAttempts = attempts, ConversationKey = conversationKey, CreatedAt = created,
    };
}
