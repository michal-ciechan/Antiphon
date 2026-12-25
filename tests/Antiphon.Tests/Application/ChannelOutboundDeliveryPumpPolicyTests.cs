using System.Security.Cryptography;
using System.Text.Json;
using Antiphon.Messaging;
using Antiphon.Messaging.Client;
using Antiphon.Messaging.Client.Testing;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Files;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class ChannelOutboundDeliveryPumpPolicyTests
{
    [Test]
    public async Task Serialized_payload_budget_includes_all_fields()
    {
        const int cap = 2048;
        var root = Directory.CreateTempSubdirectory("c0418-output-wire-").FullName;
        var now = new DateTime(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc);
        var clock = new FakeTimeProvider(now);
        var projectId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        var channelId = Guid.NewGuid();
        var deliveryId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        var files = new ChannelOutboundFileStore(Path.Combine(root, "store"));
        var producer = new FakeAntiphonMessagingClient();
        try
        {
            using var raw = JsonDocument.Parse("""{"note":"zażółć ✨","format":"file"}""");
            var originalBytes = "# original source"u8.ToArray();
            var original = new ChannelReply
            {
                Channel = "fake", ConversationId = channelId.ToString("N"),
                ReplyHandle = "thread-✨", RawOverrides = raw.RootElement.Clone(),
                Text = "original answer",
                Attachments = [new OutboundAttachment { Kind = AttachmentKind.File,
                    Name = "źródło.md", Mime = "text/markdown", Content = originalBytes }],
            };
            var snapshot = await files.StageAsync(deliveryId, original, CancellationToken.None);
            var addition = new byte[1500];
            Random.Shared.NextBytes(addition);
            await File.WriteAllBytesAsync(Path.Combine(snapshot.OutputDirectory, "combined.pdf"), addition);
            await File.WriteAllTextAsync(Path.Combine(snapshot.OutputDirectory, "manifest.json"),
                JsonSerializer.Serialize(new
                {
                    version = 1, deliveryId, disposition = "converted",
                    files = new[] { new { path = "combined.pdf", name = "combined.pdf",
                        mime = "application/pdf", length = addition.Length,
                        sha256 = Convert.ToHexStringLower(SHA256.HashData(addition)) } },
                }));
            var converted = original with
            {
                Attachments = [.. original.Attachments,
                    new OutboundAttachment { Kind = AttachmentKind.File, Name = "combined.pdf",
                        Mime = "application/pdf", Content = addition }],
            };
            JsonSerializer.SerializeToUtf8Bytes(converted,
                global::Antiphon.Messaging.MessagingJson.Options).Length.ShouldBeGreaterThan(cap);
            JsonSerializer.SerializeToUtf8Bytes(original with
            {
                Text = ChannelOutboundService.AnnotateFallback(original.Text, true),
            }, global::Antiphon.Messaging.MessagingJson.Options).Length.ShouldBeLessThan(cap);

            var work = new InMemoryDatabase().OpenUnitOfWork();
            var store = new InMemoryOutboundDeliveryStore(work, projectId,
                new ChatChannel { Id = channelId, AgentId = agentId });
            store.Deliveries.Insert(new ChannelOutboundDelivery
            {
                Id = deliveryId, SourceKey = Guid.NewGuid().ToString("N"),
                ChannelId = channelId, ProjectId = projectId, InboundAgentId = agentId,
                SourceSessionId = Guid.NewGuid(), SendKind = "main", ProfileName = "",
                PromptRevision = new string('a', 64), InputPath = snapshot.ReplyPath,
                InputSha256 = snapshot.ReplySha256, Trigger = "EveryAgentReply",
                ConversionTaskId = taskId, State = ChannelOutboundDeliveryState.Converting,
                CreatedAt = now, DeadlineAt = now.AddHours(1),
            });
            store.Tasks.Insert(new AgentTask
            {
                Id = taskId, RootTaskId = taskId, ProjectId = projectId,
                AgentId = agentId, Title = "Convert", Goal = "Make PDF",
                WorkingDirectory = root, RepoPath = root,
                OutboundDeliveryId = deliveryId, Status = AgentTaskStatus.Succeeded,
                CreatedAt = now, CompletedAt = now,
            });
            var pump = CreatePump(store, work, files, producer, clock, cap);
            (await pump.TickAsync(CancellationToken.None)).ShouldBe(1);
            (await pump.TickAsync(CancellationToken.None)).ShouldBe(0);
            var sent = producer.SentReplies.ShouldHaveSingleItem();
            sent.Text.ShouldBe(ChannelOutboundService.AnnotateFallback(original.Text, true));
            sent.Attachments.ShouldHaveSingleItem().Content.ShouldBe(originalBytes);
            JsonSerializer.SerializeToUtf8Bytes(sent,
                global::Antiphon.Messaging.MessagingJson.Options).Length.ShouldBeLessThan(cap);
            var delivery = store.Deliveries.Snapshot().Single(d => d.Id == deliveryId);
            delivery.State.ShouldBe(ChannelOutboundDeliveryState.Published);
            delivery.ConversionOutcome.ShouldBe("Fallback");
            delivery.OutputPath.ShouldBeNull();
            delivery.PublicationAttempts.ShouldBe(1);
            store.Tasks.Snapshot().Count(t => t.OutboundDeliveryId == deliveryId).ShouldBe(1);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Test]
    public async Task Fallback_annotation_uses_actual_wire_budget_and_overcap_keeps_stamps_null()
    {
        const int cap = 2048;
        var root = Directory.CreateTempSubdirectory("c0418-fallback-wire-").FullName;
        var now = new DateTime(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc);
        var clock = new FakeTimeProvider(now);
        var projectId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        var channelId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var files = new ChannelOutboundFileStore(Path.Combine(root, "store"));
        var producer = new FakeAntiphonMessagingClient();
        try
        {
            using var raw = JsonDocument.Parse("""{"note":"zażółć ✨"}""");
            var original = new byte[] { 0, 1, 2, 255 };
            var template = new ChannelReply
            {
                Channel = "fake", ConversationId = channelId.ToString("N"),
                ReplyHandle = "thread-✨", RawOverrides = raw.RootElement.Clone(),
                Attachments = [new OutboundAttachment
                {
                    Kind = AttachmentKind.File, Name = "źródło.md", Mime = "text/markdown",
                    Content = original,
                }],
            };
            var oneChar = template with
            {
                Text = ChannelOutboundService.AnnotateFallback("x", hasAttachments: true),
            };
            var oneCharLength = JsonSerializer.SerializeToUtf8Bytes(oneChar,
                global::Antiphon.Messaging.MessagingJson.Options).Length;
            var sourceText = new string('x', cap - oneCharLength + 1);
            var fitting = template with { Text = sourceText };
            var over = template with { Text = sourceText + "x" };
            JsonSerializer.SerializeToUtf8Bytes(fitting with
            {
                Text = ChannelOutboundService.AnnotateFallback(fitting.Text, true),
            }, global::Antiphon.Messaging.MessagingJson.Options).Length.ShouldBe(cap);
            JsonSerializer.SerializeToUtf8Bytes(over with
            {
                Text = ChannelOutboundService.AnnotateFallback(over.Text, true),
            }, global::Antiphon.Messaging.MessagingJson.Options).Length.ShouldBe(cap + 1);

            var work = new InMemoryDatabase().OpenUnitOfWork();
            var store = new InMemoryOutboundDeliveryStore(work, projectId,
                new ChatChannel { Id = channelId, AgentId = agentId });
            var ids = new[] { Guid.NewGuid(), Guid.NewGuid() };
            for (var i = 0; i < ids.Length; i++)
            {
                var reply = i == 0 ? fitting : over;
                var snapshot = await files.StageAsync(ids[i], reply, CancellationToken.None);
                store.Deliveries.Insert(new ChannelOutboundDelivery
                {
                    Id = ids[i], SourceKey = Guid.NewGuid().ToString("N"),
                    ChannelId = channelId, ProjectId = projectId, InboundAgentId = agentId,
                    SourceSessionId = sessionId, SendKind = "main", ProfileName = "",
                    PromptRevision = new string('a', 64), InputPath = snapshot.ReplyPath,
                    InputSha256 = snapshot.ReplySha256, Trigger = "Passthrough",
                    ConversionOutcome = "Fallback", State = ChannelOutboundDeliveryState.Ready,
                    CreatedAt = now.AddSeconds(i), DeadlineAt = now.AddHours(1),
                });
                store.Members.Insert(new SessionQueuedMessage
                {
                    Id = Guid.NewGuid(), AgentSessionId = sessionId, Body = "asked",
                    Sequence = i + 1, Origin = QueuedMessageOrigin.Channel,
                    Status = QueuedMessageStatus.Sent,
                    ConversationKey = "fake:" + channelId.ToString("N"),
                    ChannelOutboundDeliveryId = ids[i], CreatedAt = now.AddSeconds(i),
                });
            }
            var pump = CreatePump(store, work, files, producer, clock, cap);
            (await pump.TickAsync(CancellationToken.None)).ShouldBe(2);

            var sent = producer.SentReplies.ShouldHaveSingleItem();
            sent.Attachments.ShouldHaveSingleItem().Content.ShouldBe(original);
            sent.Text.ShouldBe(ChannelOutboundService.AnnotateFallback(sourceText, true));
            JsonSerializer.SerializeToUtf8Bytes(sent,
                global::Antiphon.Messaging.MessagingJson.Options).Length.ShouldBe(cap);
            var published = store.Deliveries.Snapshot().Single(d => d.Id == ids[0]);
            var failed = store.Deliveries.Snapshot().Single(d => d.Id == ids[1]);
            published.State.ShouldBe(ChannelOutboundDeliveryState.Published);
            published.PublishedAt.ShouldNotBeNull();
            failed.State.ShouldBe(ChannelOutboundDeliveryState.Failed);
            failed.PublishedAt.ShouldBeNull();
            failed.PublicationAttempts.ShouldBe(0);
            failed.FailureReason.ShouldContain("messaging size cap");
            var links = store.Members.Snapshot().Where(m => m.AgentSessionId == sessionId).ToList();
            links.Single(m => m.ChannelOutboundDeliveryId == ids[0])
                .ChannelReplySettledAt.ShouldBe(published.PublishedAt);
            links.Single(m => m.ChannelOutboundDeliveryId == ids[1])
                .ChannelReplySettledAt.ShouldBeNull();
            store.Channels.Snapshot().Single(c => c.Id == channelId)
                .LastReplyAt.ShouldBe(published.PublishedAt);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static ChannelOutboundDeliveryPump CreatePump(InMemoryOutboundDeliveryStore store, InMemoryUnitOfWork work,
        ChannelOutboundFileStore files, FakeAntiphonMessagingClient producer, TimeProvider clock, int cap) =>
        new(store, work, null!, files, producer, Options.Create(new AntiphonMessagingOptions { MaxMessageBytes = cap }),
            clock, NullLogger<ChannelOutboundDeliveryPump>.Instance, null!, null!);
}
