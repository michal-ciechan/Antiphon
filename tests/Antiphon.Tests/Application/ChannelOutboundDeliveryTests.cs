using System.Security.Cryptography;
using System.Diagnostics;
using System.Text.Json;
using Antiphon.Messaging;
using Antiphon.Messaging.Client;
using Antiphon.Messaging.Client.Testing;
using Antiphon.Messaging.Slack;
using Antiphon.Messaging.Tests.FakeSlack;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Files;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
[NotInParallel]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed partial class ChannelOutboundDeliveryTests
{
    [Test]
    public async Task Pending_conversion_is_not_an_inbound_lost_reply()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        var clock = QueueTestClock.Advancing();
        await using var h = await BridgeQueueHarness.CreateAsync(new BridgeQueueHarness.HarnessOptions
        {
            ConnectionString = isolated.ConnectionString,
            PreserveDatabaseOnDispose = true,
            TimeProvider = clock,
            Bridge = new ChannelBridgeSettings { Enabled = true, DebounceWindowMs = 0,
                PendingReplyTtlMinutes = 30 },
        });
        var chat = await h.BindChannelAsync();
        var root = Directory.CreateTempSubdirectory("c0418-owned-ttl-").FullName;
        var files = new ChannelOutboundFileStore(Path.Combine(root, "store"));
        var deliveryId = Guid.NewGuid();
        const string prompt = "[Telegram] old question awaiting a converted answer";
        var correlationId = await h.SeedPendingMessageAsync(prompt, deliveryAttempts: 1,
            baselineSequence: await h.CurrentTranscriptMaxSequenceAsync(),
            createdAtUtc: h.Now.AddHours(-2), origin: QueuedMessageOrigin.Channel,
            conversationKey: $"telegram:{chat}");
        try
        {
            var frozen = await files.StageAsync(deliveryId, new ChannelReply
            {
                Channel = "telegram", ConversationId = chat, ReplyHandle = chat,
                Text = "frozen original",
                Attachments = [new OutboundAttachment { Kind = AttachmentKind.File,
                    Name = "source.md", Mime = "text/markdown", Content = "# source"u8.ToArray() }],
            }, CancellationToken.None);
            var options = TestDbFixture.CreateDbContextOptions(isolated.ConnectionString);
            Guid channelId;
            Guid projectId;
            await using (var seed = new AppDbContext(options))
            {
                var channel = await seed.ChatChannels.SingleAsync(c => c.ExternalId == chat);
                channelId = channel.Id;
                projectId = await seed.Agents.Where(a => a.Id == h.AgentId)
                    .Join(seed.Boards, a => a.BoardId, b => b.Id, (a, b) => b.ProjectId)
                    .SingleAsync();
                seed.ChannelOutboundDeliveries.Add(new ChannelOutboundDelivery
                {
                    Id = deliveryId, SourceKey = Guid.NewGuid().ToString("N"),
                    ChannelId = channelId, ProjectId = projectId, InboundAgentId = h.AgentId,
                    SourceSessionId = h.SessionId, SendKind = "main", ProfileName = "",
                    PromptRevision = new string('a', 64), InputPath = frozen.ReplyPath,
                    InputSha256 = frozen.ReplySha256, Trigger = "EveryAgentReply",
                    State = ChannelOutboundDeliveryState.Converting,
                    ConversionTaskId = Guid.NewGuid(), CreatedAt = h.Now.AddMinutes(-3),
                    DeadlineAt = h.Now.AddMinutes(1),
                });
                (await seed.SessionQueuedMessages.SingleAsync(m => m.Id == correlationId))
                    .ChannelOutboundDeliveryId = deliveryId;
                await seed.SaveChangesAsync();
            }
            h.Runner.SetTranscript(new SessionRunnerTranscriptDto(h.SessionId,
            [
                new SessionRunnerTranscriptEvent(h.SessionId, 1, TranscriptKinds.UserPrompt,
                    "owned-prompt", null, DateTimeOffset.UtcNow, "user", prompt,
                    null, null, null, null, null),
                new SessionRunnerTranscriptEvent(h.SessionId, 2, TranscriptKinds.AssistantText,
                    "owned-answer", null, DateTimeOffset.UtcNow, "assistant", "late answer",
                    null, null, null, null, null),
                new SessionRunnerTranscriptEvent(h.SessionId, 3, TranscriptKinds.TurnEnd,
                    "owned-end", null, DateTimeOffset.UtcNow, "assistant", null,
                    null, null, null, null, TranscriptKinds.StopReasons.EndTurn),
            ], 3));
            await h.Runtime.SyncTranscriptAsync(h.SessionId, CancellationToken.None);
            (await h.Dispatcher.SweepStaleCorrelationsAsync(CancellationToken.None)).ShouldBe(0);
            (await h.Dispatcher.PendingCountAsync(h.SessionId)).ShouldBe(0);
            h.Messaging.SentReplies.ShouldBeEmpty();
            await using (var check = new AppDbContext(options))
            {
                var owned = await check.SessionQueuedMessages.AsNoTracking()
                    .SingleAsync(m => m.Id == correlationId);
                owned.ChannelOutboundDeliveryId.ShouldBe(deliveryId);
                owned.ChannelReplySettledAt.ShouldBeNull();
                (await check.ChannelOutboundDeliveries.AsNoTracking()
                    .SingleAsync(d => d.Id == deliveryId)).State.ShouldBe(ChannelOutboundDeliveryState.Converting);
                (await check.AgentIncidents.CountAsync(i => i.AgentId == h.AgentId
                    && i.Kind == AgentIncidentKind.ChannelReplyLost)).ShouldBe(0);
            }

            clock.Advance(TimeSpan.FromMinutes(2));
            await using (var pumpDb = new AppDbContext(options))
            {
                var pump = new ChannelOutboundDeliveryPump(pumpDb, null!, files, h.Messaging,
                    Options.Create(new AntiphonMessagingOptions()), clock,
                    NullLogger<ChannelOutboundDeliveryPump>.Instance);
                (await pump.TickAsync(CancellationToken.None)).ShouldBe(1);
                (await pump.TickAsync(CancellationToken.None)).ShouldBe(0);
            }
            var sent = h.Messaging.SentReplies.ShouldHaveSingleItem();
            sent.Text.ShouldContain("frozen original");
            await using (var check = new AppDbContext(options))
            {
                var delivery = await check.ChannelOutboundDeliveries.AsNoTracking()
                    .SingleAsync(d => d.Id == deliveryId);
                delivery.State.ShouldBe(ChannelOutboundDeliveryState.Published);
                delivery.ConversionOutcome.ShouldBe("Fallback");
                delivery.FailureReason.ShouldContain("deadline elapsed");
                (await check.SessionQueuedMessages.AsNoTracking()
                    .SingleAsync(m => m.Id == correlationId)).ChannelReplySettledAt.ShouldNotBeNull();
            }
            (await h.Dispatcher.SweepStaleCorrelationsAsync(CancellationToken.None)).ShouldBe(0);
            await using var finalDb = new AppDbContext(options);
            (await finalDb.AgentIncidents.CountAsync(i => i.AgentId == h.AgentId
                && i.Kind == AgentIncidentKind.ChannelReplyLost)).ShouldBe(0);
            h.Messaging.SentReplies.Count.ShouldBe(1);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Test]
    [Arguments("corrupt")]
    [Arguments("missing")]
    public async Task Accepted_original_storage_failure_is_terminal_without_a_false_send(string fault)
    {
        var root = Directory.CreateTempSubdirectory("c0418-original-storage-").FullName;
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(isolated.ConnectionString);
        var now = DateTime.UtcNow;
        var projectId = Guid.NewGuid();
        var boardId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        var channelId = Guid.NewGuid();
        var deliveryId = Guid.NewGuid();
        var files = new ChannelOutboundFileStore(Path.Combine(root, "store"));
        var producer = new FakeAntiphonMessagingClient();
        try
        {
            var snapshot = await files.StageAsync(deliveryId, new ChannelReply
            {
                Channel = "fake", ConversationId = channelId.ToString("N"), Text = "original",
                Attachments = [new OutboundAttachment { Kind = AttachmentKind.File,
                    Name = "source.md", Mime = "text/markdown", Content = "# Source"u8.ToArray() }],
            }, CancellationToken.None);
            await using var db = new AppDbContext(options);
            db.Projects.Add(new Project { Id = projectId, Name = "storage-" + projectId.ToString("N"),
                CreatedAt = now, UpdatedAt = now });
            db.Boards.Add(new Board { Id = boardId, ProjectId = projectId, Name = "storage",
                CreatedAt = now, UpdatedAt = now });
            db.Agents.Add(new Agent { Id = agentId, BoardId = boardId, Name = "storage",
                Slug = "storage-" + agentId.ToString("N"), WorkingDirectory = root });
            db.ChatChannels.Add(new ChatChannel { Id = channelId, Provider = "fake",
                ExternalId = channelId.ToString("N"), AgentId = agentId,
                CreatedAt = now, UpdatedAt = now });
            db.ChannelOutboundDeliveries.Add(new ChannelOutboundDelivery
            {
                Id = deliveryId, SourceKey = Guid.NewGuid().ToString("N"),
                ChannelId = channelId, ProjectId = projectId, InboundAgentId = agentId,
                SourceSessionId = Guid.NewGuid(), SendKind = "main", ProfileName = "",
                PromptRevision = new string('a', 64), InputPath = snapshot.ReplyPath,
                InputSha256 = snapshot.ReplySha256, Trigger = "Passthrough",
                State = ChannelOutboundDeliveryState.Ready, CreatedAt = now,
                DeadlineAt = now.AddHours(1),
            });
            await db.SaveChangesAsync();
            if (fault == "corrupt")
                await File.WriteAllTextAsync(snapshot.ReplyPath, "corrupted original");
            else
                File.Delete(snapshot.ReplyPath);

            var pump = new ChannelOutboundDeliveryPump(db, null!, files, producer,
                Options.Create(new AntiphonMessagingOptions()), TimeProvider.System,
                NullLogger<ChannelOutboundDeliveryPump>.Instance);
            (await pump.TickAsync(CancellationToken.None)).ShouldBe(1);
            await using var observer = new AppDbContext(options);
            var failed = await observer.ChannelOutboundDeliveries.AsNoTracking()
                .SingleAsync(d => d.Id == deliveryId);
            failed.State.ShouldBe(ChannelOutboundDeliveryState.Failed);
            failed.PublishedAt.ShouldBeNull();
            failed.PublicationAttempts.ShouldBe(0);
            failed.FailureReason.ShouldNotBeNullOrWhiteSpace();
            producer.SentReplies.ShouldBeEmpty();
            (await pump.TickAsync(CancellationToken.None)).ShouldBe(0);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Test]
    public async Task Staging_io_failure_leaves_correlation_owed_and_same_source_retry_admits_once()
    {
        var root = Directory.CreateTempSubdirectory("c0418-stage-retry-").FullName;
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(isolated.ConnectionString);
        var now = DateTime.UtcNow;
        var projectId = Guid.NewGuid();
        var boardId = Guid.NewGuid();
        var inboundId = Guid.NewGuid();
        var converterId = Guid.NewGuid();
        var channelId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var correlationId = Guid.NewGuid();
        var producer = new FakeAntiphonMessagingClient();
        var files = new ChannelOutboundFileStore(Path.Combine(root, "store"));
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "convert.md"), "Convert sources.");
            var settings = Options.Create(new ChannelOutboundSettings
            {
                Profiles = new Dictionary<string, ChannelOutboundProfile>
                {
                    ["convert"] = new() { ProjectId = projectId, AgentId = converterId,
                        PromptFile = "convert.md", Trigger = ChannelOutboundTrigger.EveryAgentReply },
                },
            });
            await using var db = new AppDbContext(options);
            db.Projects.Add(new Project { Id = projectId, Name = "retry-" + projectId.ToString("N"),
                CreatedAt = now, UpdatedAt = now });
            db.Boards.Add(new Board { Id = boardId, ProjectId = projectId, Name = "retry",
                CreatedAt = now, UpdatedAt = now });
            db.Agents.AddRange(
                new Agent { Id = inboundId, Name = "inbound", Slug = "inbound-" + inboundId.ToString("N"),
                    BoardId = boardId, WorkingDirectory = root },
                new Agent { Id = converterId, Name = "converter", Slug = "converter-" + converterId.ToString("N"),
                    BoardId = boardId, WorkingDirectory = root });
            db.ChatChannels.Add(new ChatChannel { Id = channelId, Provider = "slack",
                ExternalId = channelId.ToString("N"), AgentId = inboundId,
                OutboundAgentProfile = "convert", CreatedAt = now, UpdatedAt = now });
            db.AgentSessions.Add(new AgentSession { Id = sessionId, DefinitionName = "inbound", Cwd = root,
                CreatedAt = now, StartedAt = now, LastSeenAt = now });
            db.SessionQueuedMessages.Add(new SessionQueuedMessage
            {
                Id = correlationId, AgentSessionId = sessionId, Body = "asked", Sequence = 1,
                Origin = QueuedMessageOrigin.Channel, Status = QueuedMessageStatus.Sent,
                ConversationKey = "slack:" + channelId.ToString("N"), CreatedAt = now,
            });
            await db.SaveChangesAsync();
            var service = new ChannelOutboundService(db, files, producer, settings, TimeProvider.System);
            var reply = new ChannelReply
            {
                Channel = "slack", ConversationId = channelId.ToString("N"), Text = "original answer",
                Attachments = [new OutboundAttachment { Kind = AttachmentKind.File,
                    Name = "source.md", Mime = "text/markdown", Content = "# Source"u8.ToArray() }],
            };
            var source = new ChannelOutboundSource(sessionId, 1, 2, 3, "main", [correlationId]);
            var faulted = false;
            files.ProbeBarrierAsync = (boundary, _, _) =>
            {
                if (boundary == "input-temporary-complete")
                {
                    faulted = true;
                    throw new IOException("fixture-owned disk full");
                }
                return Task.CompletedTask;
            };
            await Should.ThrowAsync<IOException>(() => service.SendAsync(reply,
                ChannelOutboundOrigin.AgentReply, source, CancellationToken.None));
            faulted.ShouldBeTrue();
            await using (var observer = new AppDbContext(options))
            {
                (await observer.ChannelOutboundDeliveries.CountAsync(d => d.ChannelId == channelId))
                    .ShouldBe(0);
                var owed = await observer.SessionQueuedMessages.SingleAsync(m => m.Id == correlationId);
                owed.ChannelOutboundDeliveryId.ShouldBeNull();
                owed.ChannelReplySettledAt.ShouldBeNull();
            }
            Directory.GetDirectories(Path.Combine(root, "store"), ".stage-*").ShouldBeEmpty();
            producer.SentReplies.ShouldBeEmpty();

            files.ProbeBarrierAsync = null;
            (await service.SendAsync(reply, ChannelOutboundOrigin.AgentReply, source,
                CancellationToken.None)).ShouldBe(ChannelOutboundSendOutcome.Deferred);
            (await service.SendAsync(reply, ChannelOutboundOrigin.AgentReply, source,
                CancellationToken.None)).ShouldBe(ChannelOutboundSendOutcome.Deferred);
            await using var fresh = new AppDbContext(options);
            var intent = (await fresh.ChannelOutboundDeliveries.AsNoTracking()
                .Where(d => d.ChannelId == channelId).ToListAsync()).ShouldHaveSingleItem();
            intent.State.ShouldBe(ChannelOutboundDeliveryState.Pending);
            var correlation = await fresh.SessionQueuedMessages.AsNoTracking()
                .SingleAsync(m => m.Id == correlationId);
            correlation.ChannelOutboundDeliveryId.ShouldBe(intent.Id);
            correlation.ChannelReplySettledAt.ShouldBeNull();
            producer.SentReplies.ShouldBeEmpty();
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Test]
    public async Task Serialized_payload_budget_includes_all_fields()
    {
        const int cap = 2048;
        var root = Directory.CreateTempSubdirectory("c0418-output-wire-").FullName;
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(isolated.ConnectionString);
        var now = DateTime.UtcNow;
        var projectId = Guid.NewGuid();
        var boardId = Guid.NewGuid();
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

            await using (var seed = new AppDbContext(options))
            {
                seed.Projects.Add(new Project { Id = projectId, Name = "wire-" + projectId.ToString("N"),
                    CreatedAt = now, UpdatedAt = now });
                seed.Boards.Add(new Board { Id = boardId, ProjectId = projectId, Name = "wire",
                    CreatedAt = now, UpdatedAt = now });
                seed.Agents.Add(new Agent { Id = agentId, BoardId = boardId, Name = "wire",
                    Slug = "wire-" + agentId.ToString("N"), WorkingDirectory = root });
                seed.ChatChannels.Add(new ChatChannel { Id = channelId, Provider = "fake",
                    ExternalId = channelId.ToString("N"), AgentId = agentId,
                    CreatedAt = now, UpdatedAt = now });
                seed.ChannelOutboundDeliveries.Add(new ChannelOutboundDelivery
                {
                    Id = deliveryId, SourceKey = Guid.NewGuid().ToString("N"),
                    ChannelId = channelId, ProjectId = projectId, InboundAgentId = agentId,
                    SourceSessionId = Guid.NewGuid(), SendKind = "main", ProfileName = "",
                    PromptRevision = new string('a', 64), InputPath = snapshot.ReplyPath,
                    InputSha256 = snapshot.ReplySha256, Trigger = "EveryAgentReply",
                    ConversionTaskId = taskId, State = ChannelOutboundDeliveryState.Converting,
                    CreatedAt = now, DeadlineAt = now.AddHours(1),
                });
                seed.AgentTasks.Add(new AgentTask
                {
                    Id = taskId, RootTaskId = taskId, ProjectId = projectId,
                    AgentId = agentId, Title = "Convert", Goal = "Make PDF",
                    WorkingDirectory = root, RepoPath = root,
                    OutboundDeliveryId = deliveryId, Status = AgentTaskStatus.Succeeded,
                    CreatedAt = now, CompletedAt = now,
                });
                await seed.SaveChangesAsync();
            }
            await using (var pumpDb = new AppDbContext(options))
            {
                var pump = new ChannelOutboundDeliveryPump(pumpDb, null!, files, producer,
                    Options.Create(new AntiphonMessagingOptions { MaxMessageBytes = cap }),
                    TimeProvider.System, NullLogger<ChannelOutboundDeliveryPump>.Instance);
                (await pump.TickAsync(CancellationToken.None)).ShouldBe(1);
                (await pump.TickAsync(CancellationToken.None)).ShouldBe(0);
            }
            var sent = producer.SentReplies.ShouldHaveSingleItem();
            sent.Text.ShouldBe(ChannelOutboundService.AnnotateFallback(original.Text, true));
            sent.Attachments.ShouldHaveSingleItem().Content.ShouldBe(originalBytes);
            JsonSerializer.SerializeToUtf8Bytes(sent,
                global::Antiphon.Messaging.MessagingJson.Options).Length.ShouldBeLessThan(cap);
            await using var check = new AppDbContext(options);
            var delivery = await check.ChannelOutboundDeliveries.AsNoTracking()
                .SingleAsync(d => d.Id == deliveryId);
            delivery.State.ShouldBe(ChannelOutboundDeliveryState.Published);
            delivery.ConversionOutcome.ShouldBe("Fallback");
            delivery.OutputPath.ShouldBeNull();
            delivery.PublicationAttempts.ShouldBe(1);
            (await check.AgentTasks.CountAsync(t => t.OutboundDeliveryId == deliveryId)).ShouldBe(1);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Test]
    public async Task Fallback_annotation_uses_actual_wire_budget_and_overcap_keeps_stamps_null()
    {
        const int cap = 2048;
        var root = Directory.CreateTempSubdirectory("c0418-fallback-wire-").FullName;
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(isolated.ConnectionString);
        var now = DateTime.UtcNow;
        var projectId = Guid.NewGuid();
        var boardId = Guid.NewGuid();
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

            await using var db = new AppDbContext(options);
            db.Projects.Add(new Project { Id = projectId, Name = "fallback-" + projectId.ToString("N"),
                CreatedAt = now, UpdatedAt = now });
            db.Boards.Add(new Board { Id = boardId, ProjectId = projectId, Name = "fallback",
                CreatedAt = now, UpdatedAt = now });
            db.Agents.Add(new Agent { Id = agentId, BoardId = boardId, Name = "fallback",
                Slug = "fallback-" + agentId.ToString("N"), WorkingDirectory = root });
            db.ChatChannels.Add(new ChatChannel { Id = channelId, Provider = "fake",
                ExternalId = channelId.ToString("N"), AgentId = agentId,
                CreatedAt = now, UpdatedAt = now });
            db.AgentSessions.Add(new AgentSession { Id = sessionId, DefinitionName = "fallback",
                Cwd = root, CreatedAt = now, StartedAt = now, LastSeenAt = now });
            var ids = new[] { Guid.NewGuid(), Guid.NewGuid() };
            for (var i = 0; i < ids.Length; i++)
            {
                var reply = i == 0 ? fitting : over;
                var snapshot = await files.StageAsync(ids[i], reply, CancellationToken.None);
                db.ChannelOutboundDeliveries.Add(new ChannelOutboundDelivery
                {
                    Id = ids[i], SourceKey = Guid.NewGuid().ToString("N"),
                    ChannelId = channelId, ProjectId = projectId, InboundAgentId = agentId,
                    SourceSessionId = sessionId, SendKind = "main", ProfileName = "",
                    PromptRevision = new string('a', 64), InputPath = snapshot.ReplyPath,
                    InputSha256 = snapshot.ReplySha256, Trigger = "Passthrough",
                    ConversionOutcome = "Fallback", State = ChannelOutboundDeliveryState.Ready,
                    CreatedAt = now.AddSeconds(i), DeadlineAt = now.AddHours(1),
                });
                db.SessionQueuedMessages.Add(new SessionQueuedMessage
                {
                    Id = Guid.NewGuid(), AgentSessionId = sessionId, Body = "asked",
                    Sequence = i + 1, Origin = QueuedMessageOrigin.Channel,
                    Status = QueuedMessageStatus.Sent,
                    ConversationKey = "fake:" + channelId.ToString("N"),
                    ChannelOutboundDeliveryId = ids[i], CreatedAt = now.AddSeconds(i),
                });
            }
            await db.SaveChangesAsync();
            var pump = new ChannelOutboundDeliveryPump(db, null!, files, producer,
                Options.Create(new AntiphonMessagingOptions { MaxMessageBytes = cap }),
                TimeProvider.System, NullLogger<ChannelOutboundDeliveryPump>.Instance);
            (await pump.TickAsync(CancellationToken.None)).ShouldBe(2);

            var sent = producer.SentReplies.ShouldHaveSingleItem();
            sent.Attachments.ShouldHaveSingleItem().Content.ShouldBe(original);
            sent.Text.ShouldBe(ChannelOutboundService.AnnotateFallback(sourceText, true));
            JsonSerializer.SerializeToUtf8Bytes(sent,
                global::Antiphon.Messaging.MessagingJson.Options).Length.ShouldBe(cap);
            await using var observer = new AppDbContext(options);
            var published = await observer.ChannelOutboundDeliveries.AsNoTracking()
                .SingleAsync(d => d.Id == ids[0]);
            var failed = await observer.ChannelOutboundDeliveries.AsNoTracking()
                .SingleAsync(d => d.Id == ids[1]);
            published.State.ShouldBe(ChannelOutboundDeliveryState.Published);
            published.PublishedAt.ShouldNotBeNull();
            failed.State.ShouldBe(ChannelOutboundDeliveryState.Failed);
            failed.PublishedAt.ShouldBeNull();
            failed.PublicationAttempts.ShouldBe(0);
            failed.FailureReason.ShouldContain("messaging size cap");
            var links = await observer.SessionQueuedMessages.AsNoTracking()
                .Where(m => m.AgentSessionId == sessionId).ToListAsync();
            links.Single(m => m.ChannelOutboundDeliveryId == ids[0])
                .ChannelReplySettledAt.ShouldBe(published.PublishedAt);
            links.Single(m => m.ChannelOutboundDeliveryId == ids[1])
                .ChannelReplySettledAt.ShouldBeNull();
            (await observer.ChatChannels.AsNoTracking().SingleAsync(c => c.Id == channelId))
                .LastReplyAt.ShouldBe(published.PublishedAt);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Test]
    public async Task Expired_lease_takeover_fences_the_old_owner_before_producer_invocation()
    {
        var root = Directory.CreateTempSubdirectory("c0418-stale-producer-").FullName;
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(isolated.ConnectionString);
        await using var firstDb = new AppDbContext(options);
        await using var secondDb = new AppDbContext(options);
        var now = DateTime.UtcNow;
        var clock = new FakeTimeProvider(new DateTimeOffset(now));
        var projectId = Guid.NewGuid();
        var boardId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        var channelId = Guid.NewGuid();
        var deliveryId = Guid.NewGuid();
        var files = new ChannelOutboundFileStore(Path.Combine(root, "store"));
        var producer = new FakeAntiphonMessagingClient();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<int>? firstTick = null;
        try
        {
            var snapshot = await files.StageAsync(deliveryId, new ChannelReply
            {
                Channel = "fake", ConversationId = channelId.ToString("N"), Text = "frozen source",
            }, CancellationToken.None);
            firstDb.Projects.Add(new Project { Id = projectId, Name = "stale-" + projectId.ToString("N"),
                CreatedAt = now, UpdatedAt = now });
            firstDb.Boards.Add(new Board { Id = boardId, ProjectId = projectId, Name = "stale",
                CreatedAt = now, UpdatedAt = now });
            firstDb.Agents.Add(new Agent { Id = agentId, BoardId = boardId, Name = "stale",
                Slug = "stale-" + agentId.ToString("N"), WorkingDirectory = root });
            firstDb.ChatChannels.Add(new ChatChannel { Id = channelId, Provider = "fake",
                ExternalId = channelId.ToString("N"), AgentId = agentId,
                CreatedAt = now, UpdatedAt = now });
            firstDb.ChannelOutboundDeliveries.Add(new ChannelOutboundDelivery
            {
                Id = deliveryId, SourceKey = Guid.NewGuid().ToString("N"),
                ChannelId = channelId, ProjectId = projectId, InboundAgentId = agentId,
                SourceSessionId = Guid.NewGuid(), SendKind = "main", ProfileName = "",
                PromptRevision = new string('a', 64), InputPath = snapshot.ReplyPath,
                InputSha256 = snapshot.ReplySha256, Trigger = "Passthrough",
                State = ChannelOutboundDeliveryState.Ready, CreatedAt = now,
                DeadlineAt = now.AddHours(1),
            });
            await firstDb.SaveChangesAsync();

            var first = new ChannelOutboundDeliveryPump(firstDb, null!, files, producer,
                Options.Create(new AntiphonMessagingOptions()), clock,
                NullLogger<ChannelOutboundDeliveryPump>.Instance);
            first.ProbeBarrierAsync = async (name, id, ct) =>
            {
                if (name != "before-producer-call" || id != deliveryId) return;
                entered.TrySetResult();
                await release.Task.WaitAsync(ct);
            };
            var second = new ChannelOutboundDeliveryPump(secondDb, null!, files, producer,
                Options.Create(new AntiphonMessagingOptions()), clock,
                NullLogger<ChannelOutboundDeliveryPump>.Instance);
            firstTick = first.TickAsync(CancellationToken.None);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            producer.SentReplies.ShouldBeEmpty();
            (await second.TickAsync(CancellationToken.None)).ShouldBe(0);
            (await secondDb.ChannelOutboundDeliveries.AsNoTracking()
                .SingleAsync(d => d.Id == deliveryId)).State.ShouldBe(ChannelOutboundDeliveryState.Publishing);
            clock.Advance(TimeSpan.FromMinutes(6));
            (await second.TickAsync(CancellationToken.None)).ShouldBe(1);
            var taken = await secondDb.ChannelOutboundDeliveries.AsNoTracking()
                .SingleAsync(d => d.Id == deliveryId);
            taken.State.ShouldBe(ChannelOutboundDeliveryState.PublishUncertain);
            taken.PublicationAttempts.ShouldBe(1);
            taken.PublishedAt.ShouldBeNull();
            release.TrySetResult();
            await firstTick.WaitAsync(TimeSpan.FromSeconds(5));
            producer.SentReplies.ShouldBeEmpty();
            (await secondDb.ChannelOutboundDeliveries.AsNoTracking()
                .SingleAsync(d => d.Id == deliveryId)).State.ShouldBe(ChannelOutboundDeliveryState.PublishUncertain);
        }
        finally
        {
            release.TrySetResult();
            if (firstTick is not null)
                try { await firstTick.WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (Exception) { /* Preserve the assertion failure after releasing the fixture barrier. */ }
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public async Task Deferred_is_returned_only_after_intent_and_correlation_commit()
    {
        var root = Directory.CreateTempSubdirectory("c0418-admission-boundary-").FullName;
        var projectId = Guid.NewGuid();
        var boardId = Guid.NewGuid();
        var inboundId = Guid.NewGuid();
        var converterId = Guid.NewGuid();
        var channelId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var correlationId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var entered = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var committed = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCommitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var sendCancellation = new CancellationTokenSource();
        var producer = new FakeAntiphonMessagingClient();
        await File.WriteAllTextAsync(Path.Combine(root, "convert.md"), "Convert sources.");
        var settings = Options.Create(new ChannelOutboundSettings
        {
            Profiles = new Dictionary<string, ChannelOutboundProfile>
            {
                ["convert"] = new() { ProjectId = projectId, AgentId = converterId,
                    PromptFile = "convert.md", Trigger = ChannelOutboundTrigger.EveryAgentReply },
            },
        });
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions());
        db.Projects.Add(new Project { Id = projectId, Name = "admission-" + projectId.ToString("N"),
            CreatedAt = now, UpdatedAt = now });
        db.Boards.Add(new Board { Id = boardId, ProjectId = projectId, Name = "admission",
            CreatedAt = now, UpdatedAt = now });
        db.Agents.AddRange(
            new Agent { Id = inboundId, Name = "inbound", Slug = "inbound-" + inboundId.ToString("N"),
                BoardId = boardId, WorkingDirectory = root },
            new Agent { Id = converterId, Name = "converter", Slug = "converter-" + converterId.ToString("N"),
                BoardId = boardId, WorkingDirectory = root });
        db.ChatChannels.Add(new ChatChannel { Id = channelId, Provider = "slack",
            ExternalId = channelId.ToString("N"), AgentId = inboundId,
            OutboundAgentProfile = "convert", CreatedAt = now, UpdatedAt = now });
        db.AgentSessions.Add(new AgentSession { Id = sessionId, DefinitionName = "inbound", Cwd = root,
            CreatedAt = now, StartedAt = now, LastSeenAt = now });
        db.SessionQueuedMessages.Add(new SessionQueuedMessage
        {
            Id = correlationId, AgentSessionId = sessionId, Body = "asked", Sequence = 1,
            Origin = QueuedMessageOrigin.Channel, Status = QueuedMessageStatus.Sent,
            ConversationKey = "slack:" + channelId.ToString("N"), CreatedAt = now,
        });
        await db.SaveChangesAsync();
        Task<ChannelOutboundSendOutcome>? pendingSend = null;
        try
        {
            var service = new ChannelOutboundService(db,
                new ChannelOutboundFileStore(Path.Combine(root, "outbound")), producer,
                settings, TimeProvider.System);
            service.ProbeBarrierAsync = async (boundary, id, ct) =>
            {
                if (boundary == "admission-before-commit")
                {
                    entered.TrySetResult(id);
                    await release.Task.WaitAsync(ct);
                }
                else if (boundary == "admission-committed")
                {
                    committed.TrySetResult(id);
                    await releaseCommitted.Task.WaitAsync(ct);
                }
            };
            pendingSend = service.SendAsync(new ChannelReply
            {
                Channel = "slack", ConversationId = channelId.ToString("N"), Text = "source answer",
            }, ChannelOutboundOrigin.AgentReply,
                new ChannelOutboundSource(sessionId, 1, 2, 3, "main", [correlationId]),
                sendCancellation.Token);
            var deliveryId = await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            pendingSend.IsCompleted.ShouldBeFalse();
            await using (var observer = new AppDbContext(TestDbFixture.CreateDbContextOptions()))
            {
                (await observer.ChannelOutboundDeliveries.AsNoTracking()
                    .CountAsync(d => d.Id == deliveryId)).ShouldBe(0);
                (await observer.SessionQueuedMessages.AsNoTracking()
                    .SingleAsync(m => m.Id == correlationId)).ChannelOutboundDeliveryId.ShouldBeNull();
            }
            producer.SentReplies.ShouldBeEmpty();
            release.TrySetResult();
            (await committed.Task.WaitAsync(TimeSpan.FromSeconds(15))).ShouldBe(deliveryId);
            pendingSend.IsCompleted.ShouldBeFalse();
            await using (var observer = new AppDbContext(TestDbFixture.CreateDbContextOptions()))
            {
                var intent = await observer.ChannelOutboundDeliveries.AsNoTracking()
                    .SingleAsync(d => d.Id == deliveryId);
                intent.State.ShouldBe(ChannelOutboundDeliveryState.Pending);
                intent.InputSha256.Length.ShouldBe(64);
                var frozen = await new ChannelOutboundFileStore(Path.Combine(root, "outbound"))
                    .ReadReplyAsync(intent.InputPath, intent.InputSha256, CancellationToken.None);
                frozen.Text.ShouldBe("source answer");
                var correlation = await observer.SessionQueuedMessages.AsNoTracking()
                    .SingleAsync(m => m.Id == correlationId);
                correlation.ChannelOutboundDeliveryId.ShouldBe(deliveryId);
                correlation.ChannelReplySettledAt.ShouldBeNull();
                (await observer.ChatChannels.AsNoTracking()
                    .SingleAsync(c => c.Id == channelId)).LastReplyAt.ShouldBeNull();

                // The sender is paused after commit. A second connection must be able to
                // claim the durable intent and update an unrelated row without waiting for it.
                await observer.Database.OpenConnectionAsync();
                await using (var claim = observer.Database.GetDbConnection().CreateCommand())
                {
                    claim.CommandText = "SELECT \"Id\" FROM \"ChannelOutboundDeliveries\" WHERE \"Id\" = @id FOR UPDATE NOWAIT";
                    var parameter = claim.CreateParameter();
                    parameter.ParameterName = "id";
                    parameter.Value = deliveryId;
                    claim.Parameters.Add(parameter);
                    (await claim.ExecuteScalarAsync()).ShouldBe(deliveryId);
                }
                (await observer.Projects.Where(p => p.Id == projectId)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(p => p.UpdatedAt, now.AddSeconds(1))))
                    .ShouldBe(1);
            }
            producer.SentReplies.ShouldBeEmpty();
            releaseCommitted.TrySetResult();
            (await pendingSend.WaitAsync(TimeSpan.FromSeconds(15))).ShouldBe(ChannelOutboundSendOutcome.Deferred);
        }
        finally
        {
            release.TrySetResult();
            releaseCommitted.TrySetResult();
            sendCancellation.Cancel();
            if (pendingSend is not null)
            {
                try { await pendingSend.WaitAsync(TimeSpan.FromSeconds(15)); }
                catch (Exception) { /* Preserve the original test failure and release fixture ownership. */ }
            }
            await db.SessionQueuedMessages.Where(m => m.Id == correlationId).ExecuteDeleteAsync();
            await db.ChannelOutboundDeliveries.Where(d => d.ChannelId == channelId).ExecuteDeleteAsync();
            await db.AgentSessions.Where(s => s.Id == sessionId).ExecuteDeleteAsync();
            await db.ChatChannels.Where(c => c.Id == channelId).ExecuteDeleteAsync();
            await db.Agents.Where(a => a.Id == inboundId || a.Id == converterId).ExecuteDeleteAsync();
            await db.Boards.Where(b => b.Id == boardId).ExecuteDeleteAsync();
            await db.Projects.Where(p => p.Id == projectId).ExecuteDeleteAsync();
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public async Task Concurrent_admission_respects_max_pending_per_channel()
    {
        var projectId = Guid.NewGuid();
        var boardId = Guid.NewGuid();
        var inboundId = Guid.NewGuid();
        var converterId = Guid.NewGuid();
        var channelId = Guid.NewGuid();
        var otherChannelId = Guid.NewGuid();
        var root = Path.Combine(Path.GetTempPath(), "antiphon-outbound-limit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(Path.Combine(root, "convert.md"), "Convert sources.");
        var options = Options.Create(new ChannelOutboundSettings
        {
            Profiles = new Dictionary<string, ChannelOutboundProfile>
            {
                ["limited"] = new()
                {
                    ProjectId = projectId, AgentId = converterId, PromptFile = "convert.md",
                    Trigger = ChannelOutboundTrigger.EveryAgentReply, MaxPending = 1,
                },
            },
        });
        await using var seed = new AppDbContext(TestDbFixture.CreateDbContextOptions());
        var now = DateTime.UtcNow;
        seed.Projects.Add(new Project { Id = projectId, Name = "outbound-" + projectId.ToString("N"),
            CreatedAt = now, UpdatedAt = now });
        seed.Boards.Add(new Board { Id = boardId, ProjectId = projectId, Name = "limit",
            CreatedAt = now, UpdatedAt = now });
        seed.Agents.AddRange(
            new Agent { Id = inboundId, Name = "inbound", Slug = "inbound-" + inboundId.ToString("N"),
                BoardId = boardId, WorkingDirectory = root },
            new Agent { Id = converterId, Name = "converter", Slug = "converter-" + converterId.ToString("N"),
                BoardId = boardId, WorkingDirectory = root });
        seed.ChatChannels.AddRange(
            new ChatChannel { Id = channelId, Provider = "slack", ExternalId = channelId.ToString("N"),
                AgentId = inboundId, OutboundAgentProfile = "limited", CreatedAt = now, UpdatedAt = now },
            new ChatChannel { Id = otherChannelId, Provider = "slack",
                ExternalId = otherChannelId.ToString("N"), AgentId = inboundId,
                OutboundAgentProfile = "limited", CreatedAt = now, UpdatedAt = now });
        await seed.SaveChangesAsync();
        try
        {
            var sourceSessionId = Guid.NewGuid();
            var sourceTaskId = Guid.NewGuid();
            async Task SendOneAsync(int sequence, Guid target, string kind = "main")
            {
                await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions());
                var service = new ChannelOutboundService(db, new ChannelOutboundFileStore(
                    Path.Combine(root, "outbound")), new FakeAntiphonMessagingClient(), options,
                    TimeProvider.System);
                var reply = new ChannelReply { Channel = "slack",
                    ConversationId = target.ToString("N"), Text = "reply " + sequence,
                    Attachments = [new OutboundAttachment { Kind = AttachmentKind.File,
                        Name = "source.md", Mime = "text/markdown",
                        Content = [0, (byte)sequence, 255] }] };
                (await service.SendAsync(reply, ChannelOutboundOrigin.AgentReply,
                    new ChannelOutboundSource(sourceSessionId, sequence, 1, 2, kind, [], sourceTaskId),
                    CancellationToken.None)).ShouldBe(ChannelOutboundSendOutcome.Deferred);
            }
            await Task.WhenAll(SendOneAsync(1, channelId), SendOneAsync(1, channelId));
            (await seed.ChannelOutboundDeliveries.AsNoTracking()
                .CountAsync(d => d.ChannelId == channelId)).ShouldBe(1);
            await SendOneAsync(2, channelId);
            await SendOneAsync(1, channelId, "trailing");
            await SendOneAsync(1, otherChannelId);
            var deliveries = await seed.ChannelOutboundDeliveries.AsNoTracking()
                .Where(d => d.ChannelId == channelId || d.ChannelId == otherChannelId).ToListAsync();
            deliveries.Count.ShouldBe(4);
            deliveries.Select(d => d.SourceKey).Distinct().Count().ShouldBe(4);
            deliveries.All(d => d.SourceTaskId == sourceTaskId).ShouldBeTrue();
            deliveries.Count(d => d.State == ChannelOutboundDeliveryState.Pending).ShouldBe(2);
            deliveries.Count(d => d.ConversionOutcome == "QueueOverflow").ShouldBe(2);
            deliveries.Single(d => d.SendKind == "trailing").ChannelId.ShouldBe(channelId);
            var deliveryIds = deliveries.Select(d => d.Id).ToArray();
            (await seed.AgentTasks.AsNoTracking().CountAsync(t => t.OutboundDeliveryId != null
                && deliveryIds.Contains(t.OutboundDeliveryId.Value)))
                .ShouldBe(0);

            // Release the two older queue heads so the overflow replies can publish.
            await seed.ChannelOutboundDeliveries.Where(d => d.State == ChannelOutboundDeliveryState.Pending
                && (d.ChannelId == channelId || d.ChannelId == otherChannelId))
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.State, ChannelOutboundDeliveryState.Failed));
            var producer = new FakeAntiphonMessagingClient();
            var pump = new ChannelOutboundDeliveryPump(seed, null!,
                new ChannelOutboundFileStore(Path.Combine(root, "outbound")), producer,
                Options.Create(new AntiphonMessagingOptions()), TimeProvider.System,
                NullLogger<ChannelOutboundDeliveryPump>.Instance, options);
            (await pump.TickAsync(CancellationToken.None)).ShouldBe(2);
            producer.SentReplies.Count.ShouldBe(2);
            producer.SentReplies.Select(r => r.Text).ShouldBe([
                ChannelOutboundService.AnnotateFallback("reply 2", true),
                ChannelOutboundService.AnnotateFallback("reply 1", true),
            ]);
            producer.SentReplies[0].Attachments.ShouldHaveSingleItem().Content
                .ShouldBe(new byte[] { 0, 2, 255 });
            producer.SentReplies[1].Attachments.ShouldHaveSingleItem().Content
                .ShouldBe(new byte[] { 0, 1, 255 });
            (await seed.AgentTasks.AsNoTracking().CountAsync(t => t.OutboundDeliveryId != null
                && deliveryIds.Contains(t.OutboundDeliveryId.Value)))
                .ShouldBe(0);
        }
        finally
        {
            await seed.ChannelOutboundDeliveries.Where(d => d.ChannelId == channelId
                || d.ChannelId == otherChannelId).ExecuteDeleteAsync();
            await seed.ChatChannels.Where(c => c.Id == channelId || c.Id == otherChannelId)
                .ExecuteDeleteAsync();
            await seed.Agents.Where(a => a.Id == inboundId || a.Id == converterId).ExecuteDeleteAsync();
            await seed.Boards.Where(b => b.Id == boardId).ExecuteDeleteAsync();
            await seed.Projects.Where(p => p.Id == projectId).ExecuteDeleteAsync();
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public async Task Later_prompt_thread_and_control_cannot_retarget_pending_reply()
    {
        var projectId = Guid.NewGuid();
        var boardId = Guid.NewGuid();
        var inboundAgentId = Guid.NewGuid();
        var converterId = Guid.NewGuid();
        var channelId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var correlationId = Guid.NewGuid();
        var root = Path.Combine(Path.GetTempPath(), "antiphon-outbound-delivery-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(Path.Combine(root, "convert.md"), "Convert the supplied sources.");
        var options = Options.Create(new ChannelOutboundSettings
        {
            Profiles = new Dictionary<string, ChannelOutboundProfile>
            {
                ["conversion"] = new()
                {
                    ProjectId = projectId, AgentId = converterId, PromptFile = "convert.md",
                    Trigger = ChannelOutboundTrigger.EveryAgentReply,
                },
            },
        });
        var producer = new FakeAntiphonMessagingClient();
        var files = new ChannelOutboundFileStore(Path.Combine(root, "outbound"));
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions());
        var now = DateTime.UtcNow;
        db.Projects.Add(new Project { Id = projectId, Name = "outbound-" + projectId.ToString("N"),
            CreatedAt = now, UpdatedAt = now });
        db.Boards.Add(new Board { Id = boardId, ProjectId = projectId, Name = "delivery",
            CreatedAt = now, UpdatedAt = now });
        db.Agents.AddRange(
            new Agent { Id = inboundAgentId, Name = "inbound", Slug = "inbound-" + inboundAgentId.ToString("N"),
                BoardId = boardId, WorkingDirectory = root },
            new Agent { Id = converterId, Name = "converter", Slug = "converter-" + converterId.ToString("N"),
                BoardId = boardId, WorkingDirectory = root });
        db.ChatChannels.Add(new ChatChannel
        {
            Id = channelId, Provider = "slack", ExternalId = channelId.ToString("N"),
            AgentId = inboundAgentId, ReplyHandle = "thread-2", OutboundAgentProfile = "conversion",
            CreatedAt = now, UpdatedAt = now,
        });
        db.AgentSessions.Add(new AgentSession
        {
            Id = sessionId, DefinitionName = "test", Cwd = root,
            CreatedAt = now, StartedAt = now, LastSeenAt = now,
        });
        db.SessionQueuedMessages.Add(new SessionQueuedMessage
        {
            Id = correlationId, AgentSessionId = sessionId, Body = "asked", Sequence = 1,
            Origin = QueuedMessageOrigin.Channel, Status = QueuedMessageStatus.Sent,
            ConversationKey = "slack:" + channelId.ToString("N"), CreatedAt = now,
        });
        await db.SaveChangesAsync();

        try
        {
            await using var fakeSlack = new FakeSlackServer();
            await fakeSlack.StartAsync();
            using var slackHttp = new HttpClient();
            var slack = new SlackChannelAdapter(slackHttp, new SlackSettings
            {
                ApiBaseUrl = fakeSlack.ApiBaseUrl, BotToken = fakeSlack.BotToken,
                AppToken = fakeSlack.AppToken, ErrorBackoffSeconds = 0,
            }, NullLogger<SlackChannelAdapter>.Instance);
            using var inboundTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await using var inbound = slack.ReceiveAsync(inboundTimeout.Token).GetAsyncEnumerator();
            fakeSlack.EnqueueMessage(channelId.ToString("N"), "U1", "prompt T1",
                threadTs: "1700000000.000100", ts: "1700000001.000200");
            (await inbound.MoveNextAsync()).ShouldBeTrue();
            var t1 = inbound.Current;
            t1.Conversation.Id.ShouldBe(channelId.ToString("N"));
            t1.ReplyHandle.ShouldBe(channelId.ToString("N") + "|1700000000.000100");
            var outbound = new ChannelOutboundService(db, files, producer, options, TimeProvider.System);
            using var routeMetadata = JsonDocument.Parse("""{"parse_mode":"MarkdownV2","thread_marker":"T1"}""");
            var sourceBytes = "# Original source"u8.ToArray();
            var reply = new ChannelReply
            {
                Channel = "slack", ConversationId = channelId.ToString("N"),
                ReplyHandle = t1.ReplyHandle, ReplyToMessageId = t1.ChannelMessageId,
                Kind = ChannelReplyKind.Question, RawOverrides = routeMetadata.RootElement.Clone(),
                Text = "Here are the sources.",
                Attachments = [new OutboundAttachment { Kind = AttachmentKind.File,
                    Name = "source.md", Mime = "text/markdown", Caption = "T1 source",
                    Source = "fixture://source.md", Content = sourceBytes }],
            };
            var source = new ChannelOutboundSource(sessionId, 2, 3, 4, "main", [correlationId]);
            (await outbound.SendAsync(reply, ChannelOutboundOrigin.AgentReply, source,
                CancellationToken.None)).ShouldBe(ChannelOutboundSendOutcome.Deferred);
            (await outbound.SendAsync(reply, ChannelOutboundOrigin.AgentReply, source,
                CancellationToken.None)).ShouldBe(ChannelOutboundSendOutcome.Deferred);
            fakeSlack.EnqueueMessage(channelId.ToString("N"), "U1", "prompt T2",
                threadTs: "1700001000.000300", ts: "1700001001.000400");
            (await inbound.MoveNextAsync()).ShouldBeTrue();
            var t2 = inbound.Current;
            t2.ReplyHandle.ShouldBe(channelId.ToString("N") + "|1700001000.000300");
            using var t2Metadata = JsonDocument.Parse("""{"parse_mode":"MarkdownV2","thread_marker":"T2"}""");
            var second = reply with { ReplyHandle = t2.ReplyHandle,
                ReplyToMessageId = t2.ChannelMessageId, Text = "second answer",
                RawOverrides = t2Metadata.RootElement.Clone() };
            (await outbound.SendAsync(second, ChannelOutboundOrigin.AgentReply,
                new ChannelOutboundSource(sessionId, 2, 5, 6, "trailing", []),
                CancellationToken.None)).ShouldBe(ChannelOutboundSendOutcome.Deferred);
            options.Value.Profiles["conversion"].Trigger = ChannelOutboundTrigger.MarkdownSources;
            var plain = reply with { ReplyHandle = "thread-3", Text = "plain follow-up",
                Attachments = [] };
            (await outbound.SendAsync(plain, ChannelOutboundOrigin.AgentReply,
                new ChannelOutboundSource(sessionId, 2, 7, 8, "trailing", []),
                CancellationToken.None)).ShouldBe(ChannelOutboundSendOutcome.Deferred);
            options.Value.Profiles["conversion"].Trigger = ChannelOutboundTrigger.EveryAgentReply;
            producer.SentReplies.ShouldBeEmpty();
            // Restart a separate worker process after both inbound-derived replies are durable.
            // Its pending heads are leased so the probe can only inspect the queued follower.
            var restartLease = Guid.NewGuid();
            await db.ChannelOutboundDeliveries.Where(d => d.ChannelId == channelId
                && d.State == ChannelOutboundDeliveryState.Pending)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.LeaseOwner, restartLease)
                    .SetProperty(d => d.LeaseUntil, DateTime.UtcNow.AddMinutes(5)));
            var probeDll = Path.Combine(AppContext.BaseDirectory, "channel-outbound-probe",
                "Antiphon.ChannelOutbound.Probe.dll");
            File.Exists(probeDll).ShouldBeTrue();
            var restartSent = Path.Combine(root, "restart-sent.bin");
            var probeConfig = Path.Combine(root, "restart-probe.json");
            await File.WriteAllTextAsync(probeConfig, JsonSerializer.Serialize(new
            {
                ConnectionString = TestDbFixture.ConnectionString,
                StoreRoot = Path.Combine(root, "outbound"), DeliveryId = Guid.NewGuid(),
                EvidencePath = restartSent, MarkerPath = Path.Combine(root, "restart-marker"),
                Barrier = (string?)null, ClockOffsetSeconds = 0,
            }));
            var start = new ProcessStartInfo("dotnet") { UseShellExecute = false };
            start.ArgumentList.Add(probeDll);
            start.ArgumentList.Add(probeConfig);
            using (var restartedWorker = Process.Start(start)!)
            {
                using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                try { await restartedWorker.WaitForExitAsync(watchdog.Token); }
                finally
                {
                    if (!restartedWorker.HasExited) restartedWorker.Kill(entireProcessTree: true);
                    await restartedWorker.WaitForExitAsync();
                }
                restartedWorker.ExitCode.ShouldBe(0);
            }
            File.Exists(restartSent).ShouldBeFalse();
            await db.ChannelOutboundDeliveries.Where(d => d.ChannelId == channelId
                && d.LeaseOwner == restartLease)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.LeaseOwner, (Guid?)null)
                    .SetProperty(d => d.LeaseUntil, (DateTime?)null));
            var control = reply with { Text = "# Control notice", ReplyHandle = "control-thread" };
            (await outbound.SendAsync(control, ChannelOutboundOrigin.Control, source,
                CancellationToken.None)).ShouldBe(ChannelOutboundSendOutcome.Published);
            producer.SentReplies.ShouldHaveSingleItem().ReplyHandle.ShouldBe("control-thread");

            await using var verify = new AppDbContext(TestDbFixture.CreateDbContextOptions());
            var intents = await verify.ChannelOutboundDeliveries.Where(d => d.ChannelId == channelId)
                .OrderBy(d => d.CreatedAt).ToListAsync();
            intents.Count.ShouldBe(3);
            var intent = intents[0];
            var later = intents[1];
            var plainIntent = intents[2];
            intent.State.ShouldBe(ChannelOutboundDeliveryState.Pending);
            intent.PromptText.ShouldBe("Convert the supplied sources.");
            var frozen = await files.ReadReplyAsync(intent.InputPath, intent.InputSha256,
                CancellationToken.None);
            frozen.Channel.ShouldBe("slack");
            frozen.ConversationId.ShouldBe(channelId.ToString("N"));
            frozen.ReplyHandle.ShouldBe(t1.ReplyHandle);
            frozen.ReplyToMessageId.ShouldBe(t1.ChannelMessageId);
            frozen.Kind.ShouldBe(ChannelReplyKind.Question);
            frozen.RawOverrides!.Value.GetProperty("thread_marker").GetString().ShouldBe("T1");
            frozen.Attachments.ShouldHaveSingleItem().Content.ShouldBe(sourceBytes);
            plainIntent.Trigger.ShouldBe("Passthrough");
            plainIntent.State.ShouldBe(ChannelOutboundDeliveryState.Ready);
            var row = await verify.SessionQueuedMessages.SingleAsync(m => m.Id == correlationId);
            row.ChannelOutboundDeliveryId.ShouldBe(intent.Id);
            row.ChannelReplySettledAt.ShouldBeNull();
            var channel = await verify.ChatChannels.SingleAsync(c => c.Id == channelId);
            channel.ReplyHandle = t2.ReplyHandle;
            intent.LeaseOwner = Guid.NewGuid();
            intent.LeaseUntil = DateTime.UtcNow.AddMinutes(5);
            intent.Version++;
            await verify.SaveChangesAsync();
            var tasks = new AgentTaskService(verify,
                new DelegationWorkspaceResolver(NullLogger<DelegationWorkspaceResolver>.Instance),
                Options.Create(new DelegationSettings { AllowedRoots = [root] }),
                new MockEventBus(), new RecordingSessionStopper(), TimeProvider.System,
                NullLogger<AgentTaskService>.Instance);
            var runner = new OutboundConversionTaskRunner(new OutboundConversionTaskStore(verify), new EfUnitOfWork(verify), tasks);
            var taskId = await runner.CreateAsync(intent, CancellationToken.None);
            (await runner.CreateAsync(intent, CancellationToken.None)).ShouldBe(taskId);
            intent.LeaseOwner = null;
            intent.LeaseUntil = null;
            intent.Version++;
            await verify.SaveChangesAsync();
            var conversionTask = await verify.AgentTasks.SingleAsync(t => t.Id == taskId);
            conversionTask.OutboundDeliveryId.ShouldBe(intent.Id);
            conversionTask.Workspace.ShouldBe(WorkspaceMode.Shared);
            conversionTask.ReplyTo.ShouldBe(AgentTaskReplyTo.None);
            conversionTask.MaxAttempts.ShouldBe(1);
            conversionTask.CommitOnSettle.ShouldBe(CommitOnSettlePolicy.Never);
            var outputDir = Path.Combine(Path.GetDirectoryName(intent.InputPath)!, "output");
            var pdf = new byte[] { 37, 80, 68, 70, 45, 49, 46, 55, 10 };
            await File.WriteAllBytesAsync(Path.Combine(outputDir, "combined.pdf"), pdf);
            await File.WriteAllTextAsync(Path.Combine(outputDir, "manifest.json"),
                JsonSerializer.Serialize(new
                {
                    version = 1, deliveryId = intent.Id, disposition = "converted",
                    replacementText = "converted answer",
                    files = new[] { new { path = "combined.pdf", name = "combined.pdf",
                        mime = "application/pdf", length = pdf.Length,
                        sha256 = Convert.ToHexString(SHA256.HashData(pdf)).ToLowerInvariant() } },
                }));
            later.State = ChannelOutboundDeliveryState.Ready;
            later.ConversionOutcome = "Passthrough";
            await verify.SaveChangesAsync();

            var pump = new ChannelOutboundDeliveryPump(verify, null!, files, producer,
                Options.Create(new AntiphonMessagingOptions()), TimeProvider.System,
                NullLogger<ChannelOutboundDeliveryPump>.Instance, options);
            (await pump.TickAsync(CancellationToken.None)).ShouldBeGreaterThan(0);
            producer.SentReplies.Count.ShouldBe(1);
            (await verify.ChannelOutboundDeliveries.AsNoTracking()
                .SingleAsync(d => d.Id == later.Id)).State.ShouldBe(ChannelOutboundDeliveryState.Ready);
            var completedTask = await verify.AgentTasks.SingleAsync(t => t.Id == taskId);
            completedTask.Status = AgentTaskStatus.Succeeded;
            completedTask.CompletedAt = DateTime.UtcNow;
            await verify.SaveChangesAsync();
            (await pump.TickAsync(CancellationToken.None)).ShouldBeGreaterThan(0);
            producer.SentReplies.Count.ShouldBe(4);
            var sent = producer.SentReplies[1];
            sent.ReplyHandle.ShouldBe(t1.ReplyHandle);
            sent.Text.ShouldBe("converted answer");
            sent.Channel.ShouldBe("slack");
            sent.ConversationId.ShouldBe(channelId.ToString("N"));
            sent.ReplyToMessageId.ShouldBe(t1.ChannelMessageId);
            sent.Kind.ShouldBe(ChannelReplyKind.Question);
            sent.RawOverrides!.Value.GetProperty("thread_marker").GetString().ShouldBe("T1");
            sent.Attachments.Count.ShouldBe(2);
            sent.Attachments[0].Content.ShouldBe(sourceBytes);
            sent.Attachments[0].Source.ShouldBe("fixture://source.md");
            sent.Attachments[0].Caption.ShouldBe("T1 source");
            sent.Attachments[1].Content.ShouldBe(pdf);
            producer.SentReplies[2].ReplyHandle.ShouldBe(t2.ReplyHandle);
            producer.SentReplies[2].ReplyToMessageId.ShouldBe(t2.ChannelMessageId);
            producer.SentReplies[2].RawOverrides!.Value.GetProperty("thread_marker")
                .GetString().ShouldBe("T2");
            producer.SentReplies[2].Text.ShouldBe("second answer");
            producer.SentReplies[3].ReplyHandle.ShouldBe("thread-3");
            producer.SentReplies[3].Text.ShouldBe("plain follow-up");
            (await verify.ChannelOutboundDeliveries.AsNoTracking().SingleAsync(d => d.Id == intent.Id))
                .State.ShouldBe(ChannelOutboundDeliveryState.Published);
            (await verify.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.Id == correlationId))
                .ChannelReplySettledAt.ShouldNotBeNull();

            (await verify.ChannelOutboundDeliveries.AsNoTracking()
                .CountAsync(d => d.ChannelId == channelId)).ShouldBe(3);

            var machine = reply with { Text = "# Machine completion", ReplyHandle = "machine-thread" };
            (await outbound.SendAsync(machine, ChannelOutboundOrigin.AgentReply,
                new ChannelOutboundSource(sessionId, 4, 9, 10, "machine", []),
                CancellationToken.None)).ShouldBe(ChannelOutboundSendOutcome.Deferred);
            var machineIntent = await verify.ChannelOutboundDeliveries
                .SingleAsync(d => d.ChannelId == channelId && d.PromptSequence == 4);
            machineIntent.SendKind.ShouldBe("machine");
            machineIntent.State = ChannelOutboundDeliveryState.Ready;
            machineIntent.ConversionOutcome = "Passthrough";
            await verify.SaveChangesAsync();
            (await pump.TickAsync(CancellationToken.None)).ShouldBeGreaterThan(0);
            producer.SentReplies[4].ReplyHandle.ShouldBe("machine-thread");
            producer.SentReplies[4].Text.ShouldBe("# Machine completion");
            (await verify.ChannelOutboundDeliveries.AsNoTracking()
                .SingleAsync(d => d.Id == machineIntent.Id)).State.ShouldBe(ChannelOutboundDeliveryState.Published);

            var revokedReply = reply with { Text = "sources after revocation" };
            (await outbound.SendAsync(revokedReply, ChannelOutboundOrigin.AgentReply,
                new ChannelOutboundSource(sessionId, 3, 7, 8, "main", []), CancellationToken.None))
                .ShouldBe(ChannelOutboundSendOutcome.Deferred);
            var revoked = await verify.ChannelOutboundDeliveries
                .SingleAsync(d => d.ChannelId == channelId && d.PromptSequence == 3);
            (await verify.ChatChannels.SingleAsync(c => c.Id == channelId))
                .OutboundAgentProfile = null;
            revoked.State = ChannelOutboundDeliveryState.Ready;
            revoked.ConversionOutcome = "Converted";
            revoked.OutputPath = "obsolete-worker-output";
            revoked.OutputSha256 = new string('a', 64);
            await verify.SaveChangesAsync();
            (await pump.TickAsync(CancellationToken.None)).ShouldBeGreaterThan(0);
            producer.SentReplies.Count.ShouldBe(5);
            (await pump.TickAsync(CancellationToken.None)).ShouldBeGreaterThan(0);
            producer.SentReplies[5].Text.ShouldBe("sources after revocation");
            (await verify.ChannelOutboundDeliveries.AsNoTracking().SingleAsync(d => d.Id == revoked.Id))
                .ConversionOutcome.ShouldBe("Revoked");

            var uncertain = await verify.ChannelOutboundDeliveries.SingleAsync(d => d.Id == later.Id);
            uncertain.State = ChannelOutboundDeliveryState.PublishUncertain;
            await verify.SaveChangesAsync();
            var retry = new ChannelOutboundService(verify, files, producer, options, TimeProvider.System);
            await Should.ThrowAsync<Antiphon.Server.Application.Exceptions.ValidationException>(() =>
                retry.RetryUncertainAsync(later.Id, false, CancellationToken.None));
            await retry.RetryUncertainAsync(later.Id, true, CancellationToken.None);
            (await verify.ChannelOutboundDeliveries.AsNoTracking().SingleAsync(d => d.Id == later.Id))
                .State.ShouldBe(ChannelOutboundDeliveryState.Ready);
        }
        finally
        {
            await db.SessionQueuedMessages.Where(m => m.Id == correlationId).ExecuteDeleteAsync();
            await db.AgentTasks.Where(t => t.OutboundDeliveryId != null
                && db.ChannelOutboundDeliveries.Where(d => d.ChannelId == channelId)
                    .Select(d => d.Id).Contains(t.OutboundDeliveryId.Value)).ExecuteDeleteAsync();
            await db.ChannelOutboundDeliveries.Where(d => d.ChannelId == channelId).ExecuteDeleteAsync();
            await db.AgentSessions.Where(s => s.Id == sessionId).ExecuteDeleteAsync();
            await db.ChatChannels.Where(c => c.Id == channelId).ExecuteDeleteAsync();
            await db.Agents.Where(a => a.Id == inboundAgentId || a.Id == converterId).ExecuteDeleteAsync();
            await db.Boards.Where(b => b.Id == boardId).ExecuteDeleteAsync();
            await db.Projects.Where(p => p.Id == projectId).ExecuteDeleteAsync();
            Directory.Delete(root, recursive: true);
        }
    }
}
