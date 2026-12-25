using Antiphon.Messaging;
using Antiphon.Messaging.Client.Testing;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Tests.TestHelpers;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class ChannelOutboundCapturePolicyTests
{
    [Test]
    public async Task C519_Growing_main_window_reuses_its_root()
    {
        var database = new InMemoryDatabase();
        var deliveries = database.Table(new InMemoryRows<ChannelOutboundDelivery>(d => d.Id), d => d.Id);
        var members = database.Table(new InMemoryRows<SessionQueuedMessage>(m => m.Id), m => m.Id);
        var route = new ChannelReply { Channel = "slack", ConversationId = "capture-chat" };
        var channel = new ChatChannel { Id = Guid.NewGuid(), Provider = route.Channel, ExternalId = route.ConversationId! };
        var projectId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var member = new SessionQueuedMessage { Id = Guid.NewGuid(), AgentSessionId = sessionId };
        members.Insert(member);
        var files = new UnusedFiles();
        var producer = new FakeAntiphonMessagingClient();
        var settings = Options.Create(new ChannelOutboundSettings());
        var bridge = new ChannelBridgeSettings();

        ChannelOutboundService OpenService()
        {
            var work = database.OpenUnitOfWork();
            return new ChannelOutboundService(new CaptureStore(work, deliveries, members, channel, projectId),
                null!, work, files, producer, settings, TimeProvider.System);
        }

        var first = await OpenService().CaptureAsync(route, new(sessionId, 100, 101, 102, "main", [member.Id]),
            ChannelReplyPreparation.Describe("original short answer"), bridge, default);
        // Empty members isolates root-identity dedupe from source membership dedupe.
        var second = await OpenService().CaptureAsync(route, new(sessionId, 100, 101, 120, "machine", []),
            ChannelReplyPreparation.Describe("answer with more text"), bridge, default);

        second.Id.ShouldBe(first.Id);
        var stored = deliveries.Snapshot().ShouldHaveSingleItem();
        stored.LastTextSequence.ShouldBe(102);
        stored.ReservedThroughSequence.ShouldBe(102);
        ChannelReplyPreparation.Deserialize(stored.CaptureJson!).Body.OriginalResponse.ShouldBe("original short answer");
        members.Snapshot().Single().ChannelOutboundDeliveryId.ShouldBe(first.Id);
        producer.SentReplies.ShouldBeEmpty();
    }

    private sealed class UnusedFiles : IChannelOutboundFileStore
    {
        public Task<ChannelOutboundSnapshot> StageAsync(Guid id, ChannelReply reply, CancellationToken ct, string? manifest = null) =>
            throw new NotSupportedException();
        public Task<ChannelReply> ReadReplyAsync(string path, string hash, CancellationToken ct) => throw new NotSupportedException();
        public Task<ChannelOutboundSealed> ValidateAndSealAsync(Guid id, string path, string hash, int max, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private sealed class CaptureStore : IChannelOutboundStore
    {
        private readonly InMemoryUnitOfWork work;
        private readonly InMemoryRows<ChannelOutboundDelivery> deliveries;
        private readonly InMemoryRows<SessionQueuedMessage> members;
        private readonly ChatChannel channel;
        private readonly Guid projectId;
        private readonly List<ChannelOutboundDelivery> pending = [];

        public CaptureStore(InMemoryUnitOfWork work, InMemoryRows<ChannelOutboundDelivery> deliveries,
            InMemoryRows<SessionQueuedMessage> members, ChatChannel channel, Guid projectId)
        {
            this.work = work;
            this.deliveries = deliveries;
            this.members = members;
            this.channel = channel;
            this.projectId = projectId;
            work.Participate(() =>
            {
                foreach (var delivery in pending) deliveries.Insert(delivery);
                pending.Clear();
            }, pending.Clear);
        }

        public Task<ChatChannel?> FindCaptureChannelAsync(string provider, string conversationId, CancellationToken ct) =>
            Task.FromResult<ChatChannel?>(channel.Provider == provider && channel.ExternalId == conversationId ? channel : null);

        public Task<ChatChannel?> FindSendChannelAsync(string provider, string conversationId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<ChatChannel?> FindChannelAsync(Guid channelId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<ChannelOutboundDelivery> ReadDeliveryAsync(Guid id, CancellationToken ct) =>
            Task.FromResult(deliveries.Snapshot().Single(d => d.Id == id));

        public Task<ChannelOutboundDelivery?> FindTailAsync(Guid rootId, long firstTextSequence, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<ChannelOutboundDelivery?> FindRootAsync(Guid sessionId, long promptSequence, Guid channelId, CancellationToken ct) =>
            Task.FromResult(deliveries.Snapshot().SingleOrDefault(d => d.SourceSessionId == sessionId
                && d.PromptSequence == promptSequence && d.ChannelId == channelId
                && d.RootDeliveryId == null && d.CaptureJson != null && d.SendKind is "main" or "machine"));

        public Task<string?> FindCaptureBundleAsync(Guid id, CancellationToken ct) =>
            Task.FromResult<string?>(null);

        public Task<string?> FindSourceBundleAsync(Guid id, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<Guid> FindProjectAsync(Guid? agentId, CancellationToken ct) =>
            Task.FromResult(projectId);

        public Task<Guid?> FindOptionalProjectAsync(Guid? agentId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<Agent?> FindAgentAsync(Guid agentId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<string> ReadSessionCwdAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult(Path.GetTempPath());

        public void Add(ChannelOutboundDelivery delivery) =>
            pending.Add(delivery);

        public Task MarkSuppressedAsync(Guid[] memberIds, Guid deliveryId, DateTime now, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<int> AdvanceRootAsync(ChannelOutboundDelivery root, long lastTextSequence, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task CloseTailAsync(ChannelOutboundDelivery root, DateTime? terminalGeneration, DateTime closedAt, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<ChannelOutboundDelivery?> FindTrackedDeliveryAsync(Guid id, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<bool> HasOlderIntentAsync(Guid channelId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<ChannelOutboundDelivery?> FindBySourceKeyAsync(string key, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<int> CountPendingAsync(Guid channelId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task SetDirectClaimAsync(Guid[] memberIds, long promptSequence, long lastTextSequence, string provider, string? conversationId, string? replyHandle, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task CompleteDirectClaimAsync(Guid[] memberIds, long promptSequence, long lastTextSequence, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task ReleaseDirectTailAsync(Guid[] memberIds, long lastTextSequence, long firstTextSequence, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task ReleaseDirectRootAsync(Guid[] memberIds, DateTime now, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<SessionQueuedMessage> LockSourceMemberAsync(Guid id, CancellationToken ct) =>
            Task.FromResult(members.Snapshot().Single(m => m.Id == id));

        public Task<int> ClaimSourceMembersAsync(Guid[] memberIds, Guid? deliveryId, DateTime? settledAt, CancellationToken ct) =>
            new InMemorySetBasedWriter(work.Database).UpdateAsync<SessionQueuedMessage>(
                m => memberIds.Contains(m.Id) && m.ChannelOutboundDeliveryId == null
                    && m.ChannelReplySettledAt == null && m.ChannelReplyDiscoveryClosedAt == null,
                [ColumnValue<SessionQueuedMessage>.Of(m => m.ChannelOutboundDeliveryId, deliveryId),
                 ColumnValue<SessionQueuedMessage>.Of(m => m.ChannelReplySettledAt, settledAt)], ct);

        public bool IsDuplicateKey(Exception exception) =>
            throw new NotSupportedException();

        public Task LockChannelAsync(Guid channelId, CancellationToken ct) =>
            new InMemoryAdvisoryLocks(work).AcquireAsync($"channel-outbound:{channelId:N}", ct);
    }
}
