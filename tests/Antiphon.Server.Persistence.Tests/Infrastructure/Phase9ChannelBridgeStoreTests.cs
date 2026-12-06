using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9ChannelBridgeStoreTests
{
    private static readonly DateTime At = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Journal_wake_and_catalog_reads_filter_and_order_as_the_bridge_did()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var (agent, channel, session) = await SeedAsync(db);
        var other = Guid.NewGuid();
        async Task<ChannelInbound> Inbound(string native, Guid? agentId, bool envelope = true, Guid? queue = null,
            Guid? channelId = null, int ageMinutes = 0)
        {
            var row = new ChannelInbound
            {
                Id = Guid.NewGuid(), Provider = "fake", ConversationId = "chat-1", NativeMessageId = native,
                EnvelopeJson = envelope ? "{}" : null, AgentId = agentId, ChatChannelId = channelId ?? channel.Id,
                QueueMessageId = queue, AcceptedAt = At.AddMinutes(-ageMinutes),
            };
            db.ChannelInbounds.Add(row);
            await db.SaveChangesAsync();
            return row;
        }
        var a1 = await Inbound("a1", agent.Id, ageMinutes: 10);
        var b1 = await Inbound("b1", other);
        var a2 = await Inbound("a2", agent.Id);
        var queued = await Inbound("a3", agent.Id, queue: Guid.NewGuid());
        var noEnvelope = await Inbound("a4", agent.Id, envelope: false);
        var noAgent = await Inbound("n1", null);
        db.SessionQueuedMessages.AddRange(
            new SessionQueuedMessage { Id = Guid.NewGuid(), AgentSessionId = session.Id, Sequence = 1, Body = "b",
                Status = QueuedMessageStatus.Pending, SourceChannelInboundId = a1.Id, CreatedAt = At },
            new SessionQueuedMessage { Id = Guid.NewGuid(), AgentSessionId = session.Id, Sequence = 2, Body = "b",
                Status = QueuedMessageStatus.Sent, SourceChannelInboundId = a2.Id, CreatedAt = At });
        db.AgentIncidents.Add(new AgentIncident
        {
            Id = Guid.NewGuid(), AgentId = agent.Id, Kind = AgentIncidentKind.ChannelReplyLost, Severity = AlertSeverity.Critical,
            FailureReason = "ProviderCapacity", Message = "m", CreatedAt = At,
        });
        db.AgentSupervisionStates.Add(new AgentSupervisionState { AgentId = agent.Id, HerdrFailureHeldAt = At.AddMinutes(-1) });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new ChannelBridgeStore(db);

        (await store.FindInboundByNativeIdAsync("fake", "chat-1", "a2", default)).ShouldNotBeNull().Id.ShouldBe(a2.Id);
        (await store.FindInboundByNativeIdAsync("fake", "chat-2", "a2", default)).ShouldBeNull();
        (await store.FindInboundAsync(noAgent.Id, default)).ShouldNotBeNull();
        var heads = await store.ListPendingHeadsAsync(null, default);
        heads.ShouldBe([new(agent.Id, a1.AcceptanceSequence), new(other, b1.AcceptanceSequence)]);
        (await store.ListPendingHeadsAsync(a1.AcceptanceSequence, default)).ShouldBe([new(other, b1.AcceptanceSequence)]);
        (await store.ListPendingMembersAsync(agent.Id, null, default)).Select(m => m.Id).ShouldBe([a1.Id, a2.Id]);
        (await store.ListPendingMembersAsync(agent.Id, a1.AcceptanceSequence, default)).Select(m => m.Id).ShouldBe([a2.Id]);
        (await store.ListOwnedRunningSessionIdsAsync(default)).ShouldBe([session.Id]);
        (await store.FindOldestStalledInboundAsync(At.AddMinutes(-5), default)).ShouldNotBeNull().Id.ShouldBe(a1.Id);
        (await store.FindOldestStalledInboundAsync(At.AddMinutes(-11), default)).ShouldBeNull();
        (await store.ListDeliverableAsync(agent.Id, [a2.Id, a1.Id, queued.Id, noEnvelope.Id, b1.Id], default))
            .Select(i => i.Id).ShouldBe([a1.Id, a2.Id]);
        (await store.ListOldestDeliverableAsync(agent.Id, default)).Select(i => i.Id).ShouldBe([a1.Id, a2.Id]);
        (await store.GetInboundIdByNativeIdAsync("fake", "chat-1", "a3")).ShouldBe(queued.Id);
        (await store.GetQueueMessageIdAsync(queued.Id)).ShouldBe(queued.QueueMessageId);
        (await store.GetQueueMessageIdAsync(a1.Id)).ShouldBeNull();
        (await store.GetChannelAsync(channel.Id, default)).ExternalId.ShouldBe("bridge");
        (await store.FindAgentAsync(agent.Id, default)).ShouldNotBeNull();
        (await store.FindAgentWorkingDirectoryAsync(agent.Id)).ShouldBe("/work/bridge");
        (await store.FindSupervisionAsync(agent.Id, default)).ShouldNotBeNull();
        (await store.FindHerdrFailureHeldAtAsync(agent.Id, default)).ShouldBe(At.AddMinutes(-1));
        (await store.FindHerdrFailureHeldAtAsync(other, default)).ShouldBeNull();
        (await store.FindSessionStatusAsync(session.Id, default)).ShouldBe(SessionStatus.Running);
        (await store.FindSessionStatusAsync(Guid.NewGuid(), default)).ShouldBeNull();
        (await store.HasReplyLostIncidentSinceAsync(agent.Id, "ProviderCapacity", At, default)).ShouldBeTrue();
        (await store.HasReplyLostIncidentSinceAsync(agent.Id, "ProviderCapacity", At.AddSeconds(1), default)).ShouldBeFalse();
        (await store.HasReplyLostIncidentSinceAsync(agent.Id, "HerdrSupervisionHeld", At, default)).ShouldBeFalse();
        db.ChangeTracker.Entries().ShouldBeEmpty();

        await using (var tx = await store.Work.BeginAsync(default))
        {
            var locked = await store.LockInboundAsync(a1.Id, default);
            db.Entry(locked).State.ShouldBe(EntityState.Unchanged);
            locked.WakeTimeoutIncidentAt = At;
            await store.Work.SaveAsync(default);
            await tx.CommitAsync(default);
        }
        (await db.ChannelInbounds.AsNoTracking().SingleAsync(i => i.Id == a1.Id)).WakeTimeoutIncidentAt.ShouldBe(At);

        await using var otherDb = new AppDbContext(options);
        var otherStore = new ChannelBridgeStore(otherDb);
        await using (var claim = await store.TryClaimAgentWakeAsync(agent.Id, default))
        {
            claim.ShouldNotBeNull();
            (await otherStore.TryClaimAgentWakeAsync(agent.Id, default)).ShouldBeNull();
        }
        await using (var reclaimed = await otherStore.TryClaimAgentWakeAsync(agent.Id, default))
            reclaimed.ShouldNotBeNull();
    }

    [Test]
    public async Task Withheld_scan_sql_stamp_and_failure_insert_run_in_one_transaction()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var (agent, _, session) = await SeedAsync(db);
        var queue = new SessionQueuedMessage
        {
            Id = Guid.NewGuid(), AgentSessionId = session.Id, Sequence = 1, Body = "b", Origin = QueuedMessageOrigin.Channel,
            Status = QueuedMessageStatus.Pending, WithholdCount = 1, FirstWithheldAt = At.AddMinutes(-30),
            LastWithholdReason = "busy", CreatedAt = At.AddMinutes(-30),
        };
        var inbound = new ChannelInbound
        {
            Id = Guid.NewGuid(), Provider = "fake", ConversationId = "chat-1", NativeMessageId = "w1", AgentId = agent.Id,
            QueueMessageId = queue.Id, EnvelopeJson = "{}", AcceptedAt = At.AddMinutes(-30),
        };
        db.AddRange(queue, inbound);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new ChannelBridgeStore(db);

        await using (var tx = await store.Work.BeginAsync(default))
        {
            await store.SetWithheldScanTimeoutsAsync(default);
            var page = await store.ListWithheldQueuePageAsync(At.AddMinutes(-10), 64, null, Guid.Empty, default);
            page.ShouldBe([new(queue.Id, queue.FirstWithheldAt!.Value)]);
            (await store.ListWithheldQueuePageAsync(At.AddMinutes(-10), 64, queue.FirstWithheldAt, queue.Id, default))
                .ShouldBeEmpty();
            (await store.ListWithheldQueuePageAsync(At.AddMinutes(-40), 64, null, Guid.Empty, default)).ShouldBeEmpty();
            var candidates = await store.ListWithheldCandidatesAsync(At.AddMinutes(-10), 64, [queue.Id], default);
            candidates.ShouldBe([new(inbound.Id, agent.Id, session.Id, "fake", "chat-1", "w1", "busy")]);
            (await store.IsWorkingBatchAsync([session.Id], "phase9.bridge", default))[session.Id].ShouldBeFalse();
            await store.StampInputWithheldIncidentAsync([inbound.Id], At, default);
            var failureId = Guid.NewGuid();
            await store.InsertWithheldScanFailureIncidentAsync(failureId, (int)AgentIncidentKind.ChannelReplyLost,
                (int)AlertSeverity.Critical, "scan failed", At, default);
            await store.InsertWithheldScanFailureIncidentAsync(failureId, (int)AgentIncidentKind.ChannelReplyLost,
                (int)AlertSeverity.Critical, "scan failed again", At, default);
            await tx.CommitAsync(default);
        }

        (await db.ChannelInbounds.AsNoTracking().SingleAsync(i => i.Id == inbound.Id)).InputWithheldIncidentAt.ShouldBe(At);
        var failure = await db.AgentIncidents.AsNoTracking().SingleAsync(i => i.FailureReason == "ChannelWithheldScanFailed");
        failure.Message.ShouldBe("scan failed");
        failure.AgentId.ShouldBeNull();
    }

    private static async Task<(Agent Agent, ChatChannel Channel, AgentSession Session)> SeedAsync(AppDbContext db)
    {
        var project = new Project { Id = Guid.NewGuid(), Name = "bridge", CreatedAt = At, UpdatedAt = At };
        var board = new Board { Id = Guid.NewGuid(), ProjectId = project.Id, Name = "bridge", CreatedAt = At, UpdatedAt = At };
        var agent = new Agent
        {
            Id = Guid.NewGuid(), BoardId = board.Id, Name = "bridge", Slug = "bridge", WorkingDirectory = "/work/bridge",
        };
        var channel = new ChatChannel
        {
            Id = Guid.NewGuid(), AgentId = agent.Id, Provider = "fake", ExternalId = "bridge", CreatedAt = At, UpdatedAt = At,
        };
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        db.AddRange(project, board, agent, channel, session);
        await db.SaveChangesAsync();
        return (agent, channel, session);
    }
}
