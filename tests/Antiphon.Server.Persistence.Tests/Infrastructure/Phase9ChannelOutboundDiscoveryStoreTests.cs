using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9ChannelOutboundDiscoveryStoreTests
{
    private static readonly DateTime At = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Source_and_open_root_pages_filter_order_and_follow_the_keyset_cursor()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var project = new Project { Id = Guid.NewGuid(), Name = "discovery", CreatedAt = At, UpdatedAt = At };
        var board = new Board { Id = Guid.NewGuid(), ProjectId = project.Id, Name = "discovery", CreatedAt = At, UpdatedAt = At };
        var agent = new Agent { Id = Guid.NewGuid(), BoardId = board.Id, Name = "discovery", Slug = "discovery" };
        var channel = new ChatChannel
        {
            Id = Guid.NewGuid(), AgentId = agent.Id, Provider = "fake", ExternalId = "discovery", CreatedAt = At, UpdatedAt = At,
        };
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        db.AddRange(project, board, agent, channel, session);
        var sequence = 0L;
        SessionQueuedMessage Source(QueuedMessageOrigin origin, DateTime created, QueuedMessageStatus status = QueuedMessageStatus.Sent,
            string? key = "fake:1") => new()
        {
            Id = Guid.NewGuid(), AgentSessionId = session.Id, Sequence = ++sequence, Origin = origin, Status = status,
            ConversationKey = key, CreatedAt = created, Body = "b",
        };
        var a = Source(QueuedMessageOrigin.Channel, At);
        var b = Source(QueuedMessageOrigin.Delegation, At.AddMinutes(1), key: null);
        var c = Source(QueuedMessageOrigin.Check, At.AddMinutes(1), key: null);
        b.Id = new Guid("00000000-0000-0000-0000-0000000000b1");
        c.Id = new Guid("00000000-0000-0000-0000-0000000000c1");
        var settled = Source(QueuedMessageOrigin.System, At.AddMinutes(2));
        settled.ChannelReplySettledAt = At;
        db.SessionQueuedMessages.AddRange(a, b, c, settled, Source(QueuedMessageOrigin.Channel, At, key: null),
            Source(QueuedMessageOrigin.Scheduled, At, QueuedMessageStatus.Pending));
        var prompt = 0L;
        ChannelOutboundDelivery Root(DateTime created, string sendKind = "main") => new()
        {
            Id = Guid.NewGuid(), ChannelId = channel.Id, ProjectId = project.Id, InboundAgentId = agent.Id,
            SourceSessionId = session.Id, PromptSequence = ++prompt, SourceKey = "root-" + prompt, SendKind = sendKind,
            Trigger = "Passthrough", State = ChannelOutboundDeliveryState.Ready, CreatedAt = created, DeadlineAt = created.AddHours(1),
            CaptureJson = "{}", ReservedThroughSequence = 1,
        };
        var first = Root(At);
        var second = Root(At.AddMinutes(1), "machine");
        var closed = Root(At.AddMinutes(2));
        closed.TailClosedAt = At;
        var unreserved = Root(At.AddMinutes(3));
        unreserved.ReservedThroughSequence = null;
        db.ChannelOutboundDeliveries.AddRange(first, second, closed, unreserved, Root(At.AddMinutes(4), "aside"));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new ChannelOutboundDiscoveryStore(db);

        var bc = new[] { b, c }; // same CreatedAt; ids chosen to order the same in .NET and in PostgreSQL
        (await store.ListSourcesAsync(null, Guid.Empty, 10, default)).Select(m => m.Id).ShouldBe([a.Id, bc[0].Id, bc[1].Id]);
        (await store.ListSourcesAsync(null, Guid.Empty, 2, default)).Count.ShouldBe(2);
        (await store.ListSourcesAsync(bc[0].CreatedAt, bc[0].Id, 10, default)).Select(m => m.Id).ShouldBe([bc[1].Id]);
        (await store.ListOpenRootsAsync(null, Guid.Empty, 10, default)).Select(d => d.Id).ShouldBe([first.Id, second.Id]);
        (await store.ListOpenRootsAsync(first.CreatedAt, first.Id, 10, default)).Select(d => d.Id).ShouldBe([second.Id]);
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }
}
