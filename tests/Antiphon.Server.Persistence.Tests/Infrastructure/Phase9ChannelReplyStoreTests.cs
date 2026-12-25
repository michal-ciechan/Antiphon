using Antiphon.Server.Application.Interfaces;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9ChannelReplyStoreTests
{
    private static readonly DateTime At = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Correlation_match_and_machine_reads_filter_track_and_order_as_the_dispatcher_did()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        db.AgentSessions.Add(session);
        long sequence = 0;
        SessionQueuedMessage Message(QueuedMessageOrigin origin, QueuedMessageStatus status, string? key = "telegram:1",
            DateTime? sent = null, long? baseline = null, int attempts = 1) => new()
        {
            Id = Guid.NewGuid(), AgentSessionId = session.Id, Sequence = ++sequence, Body = "body " + sequence,
            Origin = origin, Status = status, ConversationKey = key, CreatedAt = At.AddMinutes(-60), SentAt = sent,
            LastDeliveryBaselineSequence = baseline, DeliveryAttempts = attempts,
        };
        var owed = Message(QueuedMessageOrigin.Channel, QueuedMessageStatus.Sent, sent: At.AddMinutes(-50), baseline: 3);
        var fresh = Message(QueuedMessageOrigin.Channel, QueuedMessageStatus.Sent, sent: At.AddMinutes(-1), baseline: 9);
        var review = Message(QueuedMessageOrigin.Channel, QueuedMessageStatus.Sent, key: "review:x", sent: At.AddMinutes(-50));
        var settled = Message(QueuedMessageOrigin.Channel, QueuedMessageStatus.Sent, sent: At.AddMinutes(-50), baseline: 2);
        settled.ChannelReplySettledAt = At;
        var pending = Message(QueuedMessageOrigin.Channel, QueuedMessageStatus.Pending);
        var machine = Message(QueuedMessageOrigin.Delegation, QueuedMessageStatus.Sent, key: null, sent: At.AddMinutes(-40), baseline: 4);
        var ui = Message(QueuedMessageOrigin.Ui, QueuedMessageStatus.Sent, key: null, sent: At.AddMinutes(-40), baseline: 4);
        db.SessionQueuedMessages.AddRange(owed, fresh, review, settled, pending, machine, ui);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new ChannelReplyStore(db);

        (await store.CountOpenCorrelationsAsync(session.Id, default)).ShouldBe(2);
        (await store.ListOpenCorrelationsAsync(session.Id, [owed.Id, settled.Id, review.Id], default))
            .ShouldHaveSingleItem().Id.ShouldBe(owed.Id);
        (await store.ListOpenCorrelationsInOrderAsync(session.Id, new List<Guid> { fresh.Id, owed.Id }, default))
            .Select(m => m.Id).ShouldBe([owed.Id, fresh.Id]);
        (await store.IsOpenCorrelationAsync(owed.Id, default)).ShouldBeTrue();
        (await store.IsOpenCorrelationAsync(settled.Id, default)).ShouldBeFalse();
        (await store.FindNewestConversationKeyAsync(session.Id, default)).ShouldBe("telegram:1");
        (await store.ListChannelMatchCandidatesAsync(session.Id, 5, null, default)).Select(m => m.Id).Order()
            .ShouldBe(new[] { owed.Id, settled.Id }.Order());
        (await store.ListMachineMatchCandidatesAsync(session.Id, 5, null, default)).ShouldHaveSingleItem().Id.ShouldBe(machine.Id);
        (await store.FindOriginalMachineContextAsync(session.Id, machine.Sequence, At, default)).ShouldNotBeNull().Id.ShouldBe(settled.Id);
        (await store.HasOriginalMachineContextAsync(session.Id, owed.Sequence, At, default)).ShouldBeFalse();
        (await store.IsSourceResolvedAsync(settled.Id, default)).ShouldBeTrue();
        (await store.IsSourceResolvedAsync(owed.Id, default)).ShouldBeFalse();
        db.ChangeTracker.Entries().ShouldBeEmpty();

        var open = await store.ListOpenCorrelationsTrackedAsync(session.Id, default);
        open.Select(m => m.Id).ShouldBe([owed.Id, fresh.Id]);
        db.Entry(open[0]).State.ShouldBe(EntityState.Unchanged);
        (await store.ListStaleCorrelationsTrackedAsync(At.AddMinutes(-10), null, default)).ShouldHaveSingleItem().Id.ShouldBe(owed.Id);
        (await store.ListStaleCorrelationsTrackedAsync(At.AddMinutes(-10), Guid.NewGuid(), default)).ShouldBeEmpty();
        (await store.ListUnsettledMachineRowsTrackedAsync(session.Id, default)).ShouldHaveSingleItem().Id.ShouldBe(machine.Id);
        db.ChangeTracker.Clear();

        await store.SettleCorrelationsAsync([owed.Id, settled.Id], At, default);
        (await store.IsOpenCorrelationAsync(owed.Id, default)).ShouldBeFalse();
        (await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.Id == settled.Id)).ChannelReplySettledAt.ShouldBe(At);

        await store.CloseDiscoveryAsync(machine.Id, null, At.AddDays(1), At, default);
        (await store.IsSourceResolvedAsync(machine.Id, default)).ShouldBeFalse();
        await store.CloseDiscoveryAsync(machine.Id, 9, null, At, default);
        (await store.IsSourceResolvedAsync(machine.Id, default)).ShouldBeTrue();
    }

    [Test]
    public async Task Transcript_routing_tail_and_incident_reads_filter_and_track_as_the_dispatcher_did()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Stopped, At);
        db.AgentSessions.Add(session);
        long sequence = 0;
        TranscriptEntry Entry(string kind, string? text, bool? apiError = null, string? uuid = null)
        {
            var entry = new TranscriptEntry
            {
                Id = Guid.NewGuid(), AgentSessionId = session.Id, Sequence = ++sequence, Kind = kind, Text = text,
                IsApiError = apiError, Uuid = uuid, CreatedAt = At,
            };
            db.TranscriptEntries.Add(entry);
            return entry;
        }
        Entry(TranscriptKinds.UserPrompt, "hello");                       // 1
        Entry(TranscriptKinds.AssistantText, "first");                    // 2
        Entry(TranscriptKinds.AssistantText, "API Error", true, "stub");  // 3
        Entry(TranscriptKinds.TurnEnd, "boom", true, "stub");             // 4
        Entry(TranscriptKinds.QueuedUserPrompt, "queued");                // 5
        Entry(TranscriptKinds.AssistantText, "later");                    // 6
        Entry(TranscriptKinds.TurnEnd, null);                             // 7
        var now = At;
        var project = new Project { Id = Guid.NewGuid(), Name = "reply", CreatedAt = now, UpdatedAt = now };
        var board = new Board { Id = Guid.NewGuid(), ProjectId = project.Id, Name = "reply", CreatedAt = now, UpdatedAt = now };
        var agent = new Agent { Id = Guid.NewGuid(), BoardId = board.Id, Name = "reply", Slug = "reply", PersistentSessionId = session.Id.ToString("D") };
        var channel = new ChatChannel
        {
            Id = Guid.NewGuid(), AgentId = agent.Id, Provider = "telegram", ExternalId = "1", ReplyHandle = "h", CreatedAt = now, UpdatedAt = now,
        };
        db.AddRange(project, board, agent, channel);
        db.ChannelInbounds.AddRange(
            new ChannelInbound { Id = Guid.NewGuid(), Provider = "telegram", ConversationId = "1", NativeMessageId = "a", EnvelopeJson = "{}", AcceptedAt = now },
            new ChannelInbound { Id = Guid.NewGuid(), Provider = "telegram", ConversationId = "1", NativeMessageId = "b", AcceptedAt = now });
        ChannelOutboundDelivery Delivery(string key, DateTime created) => new()
        {
            Id = Guid.NewGuid(), ChannelId = channel.Id, ProjectId = project.Id, InboundAgentId = agent.Id,
            SourceSessionId = session.Id, PromptSequence = 1, SourceKey = key, SendKind = "main", Trigger = "Passthrough",
            State = ChannelOutboundDeliveryState.Ready, CreatedAt = created, DeadlineAt = now.AddHours(1),
            CaptureJson = "{}", ReservedThroughSequence = 2,
        };
        var root = Delivery("root", now);
        db.ChannelOutboundDeliveries.Add(root);
        db.SessionQueuedMessages.AddRange(
            new SessionQueuedMessage
            {
                Id = Guid.NewGuid(), AgentSessionId = session.Id, Sequence = 1, Body = "m1", Origin = QueuedMessageOrigin.Channel,
                Status = QueuedMessageStatus.Sent, CreatedAt = now, ChannelOutboundDeliveryId = root.Id,
                DirectReplyPromptSequence = 1, DirectReplyThroughSequence = 2, DirectReplyProvider = "telegram",
                DirectReplyConversationId = "1",
            },
            new SessionQueuedMessage
            {
                Id = Guid.NewGuid(), AgentSessionId = session.Id, Sequence = 2, Body = "m2", Origin = QueuedMessageOrigin.Channel,
                Status = QueuedMessageStatus.Sent, CreatedAt = now, DirectReplyPromptSequence = 1,
            });
        db.AgentIncidents.Add(new AgentIncident
        {
            Id = Guid.NewGuid(), SessionId = session.Id, Kind = AgentIncidentKind.ChannelAttachmentsDropped,
            Severity = AlertSeverity.Warning, Message = "m", FailureReason = "Unroutable:1", CreatedAt = now,
        });
        var task = Phase9Rows.Task(now, session.Id);
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new ChannelReplyStore(db);

        (await store.FindLastSequenceAsync(session.Id, default)).ShouldBe(7);
        (await store.FindLastTurnEndSequenceAsync(session.Id, default)).ShouldBe(7);
        (await store.FindNextTurnOpeningPromptSeqAsync(session.Id, 1, default)).ShouldBe(5);
        (await store.ListPromptPageAsync(session.Id, 0, 4, default)).Select(t => t.Sequence).ShouldBe([1L]);
        (await store.ListPromptPageAsync(session.Id, 0, default)).Select(t => t.Sequence).ShouldBe([1L, 5L]);
        (await store.FindTurnEndAsync(session.Id, 1, 5, 7, default)).ShouldBe(4);
        (await store.FindTurnEndAsync(session.Id, 1, 5, 3, default)).ShouldBeNull();
        (await store.FindTurnEndAsync(session.Id, 5, null, default)).ShouldBe(7);
        (await store.ListTurnWindowAsync(session.Id, 1, 5, default)).ShouldBe(
            [new ChannelReplyTurnWindowRow(2, "first", TranscriptKinds.AssistantText, null),
             new ChannelReplyTurnWindowRow(3, "API Error", TranscriptKinds.AssistantText, true)]);
        (await store.ListTurnWindowAsync(session.Id, 1, null, default)).Count.ShouldBe(3);
        (await store.HasApiErrorTurnEndAsync(session.Id, 1, 5, default)).ShouldBeTrue();
        (await store.HasApiErrorTurnEndAsync(session.Id, 5, null, default)).ShouldBeFalse();
        (await store.FindApiErrorAssistantTextAsync(session.Id, "stub", default)).ShouldBe("API Error");
        (await store.FindCatalogReplyHandleAsync("telegram", "1", default)).ShouldBe(new ChannelReplyCatalogRow("h"));
        (await store.FindCatalogReplyHandleAsync("telegram", "2", default)).ShouldBeNull();
        (await store.FindChatChannelAsync("telegram", "1", default)).ShouldNotBeNull().Id.ShouldBe(channel.Id);
        (await store.HasChatChannelAsync("telegram", "2", default)).ShouldBeFalse();
        var inbounds = await db.ChannelInbounds.AsNoTracking().Select(i => i.Id).ToArrayAsync();
        (await store.ListInboundEnvelopesAsync(inbounds, default)).ShouldHaveSingleItem().EnvelopeJson.ShouldBe("{}");
        (await store.FindSessionAsync(session.Id, default)).ShouldNotBeNull();
        (await store.ListDurableRootIdsAsync(session.Id, default)).ShouldBe([root.Id]);
        (await store.FindDeliveryAsync(root.Id, default)).ShouldNotBeNull();
        (await store.GetDeliveryAsync(root.Id, default)).Id.ShouldBe(root.Id);
        (await store.ListDeliveryMembersAsync(root.Id, default)).ShouldHaveSingleItem().Body.ShouldBe("m1");
        (await store.CountUncertainDirectMembersAsync(session.Id, default)).ShouldBe(1);
        (await store.ListDirectReplyRootsAsync(session.Id, default)).ShouldBe(
            [new ChannelReplyDirectRootRow(1, 2, null, "telegram", "1", null)]);
        var members = await store.ListDirectReplyMemberIdsAsync(session.Id, 1, "telegram", "1", null, 2, default);
        members.Length.ShouldBe(1);
        (await store.HasAttachmentsDroppedIncidentAsync(session.Id, "Unroutable:1", default)).ShouldBeTrue();
        (await store.FindSessionOwnerAgentIdAsync(session.Id.ToString("D"), default)).ShouldBe(agent.Id);
        (await store.FindChannelAgentIdAsync("telegram", "1", default)).ShouldBe(agent.Id);
        db.ChangeTracker.Entries().ShouldBeEmpty();

        (await store.FindOwningPromptAsync(session.Id, 4, default)).ShouldNotBeNull().Sequence.ShouldBe(1);
        (await store.FindLatestApiErrorTurnEndTrackedAsync(session.Id, 1, 5, default)).ShouldNotBeNull().Sequence.ShouldBe(4);
        (await store.ListTurnEndsTrackedAsync(session.Id, 1, null, default)).Select(t => t.Sequence).ShouldBe([4L, 7L]);
        (await store.ListPromptCandidatesTrackedAsync(session.Id, default)).Select(t => t.Sequence).ShouldBe([1L, 5L]);
        (await store.FindTaskTrackedAsync(task.Id, default)).ShouldNotBeNull();
        db.ChangeTracker.Entries().All(e => e.State == EntityState.Unchanged).ShouldBeTrue();
        db.ChangeTracker.Clear();

        await store.CloseDirectReplyTailAsync(members, 2, null, session.Id, session.StartedAt, At, default);
        (await store.ListDirectReplyRootsAsync(session.Id, default)).ShouldBeEmpty();
        store.Work.ShouldBeOfType<EfUnitOfWork>();
        store.TerminalTranscript.ShouldBeOfType<ChannelOutboundTerminalTranscriptStore>();
    }
}
