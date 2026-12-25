using System.Security.Cryptography;
using System.Text.Json;
using Antiphon.Messaging;
using Antiphon.Messaging.Client;
using Antiphon.Messaging.Client.Testing;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Files;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

public sealed partial class ChannelOutboundDeliveryTests
{
    [Test]
    public async Task Two_dispatchers_preserve_source_window_and_destination_identity_under_admission_race()
    {
        var root = Directory.CreateTempSubdirectory("c0418-identity-").FullName;
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(isolated.ConnectionString);
        var projectId = Guid.NewGuid();
        var boardId = Guid.NewGuid();
        var inboundId = Guid.NewGuid();
        var converterId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var xId = Guid.NewGuid();
        var yId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var store = new ChannelOutboundFileStore(Path.Combine(root, "store"));
        var producer = new FakeAntiphonMessagingClient();
        var settings = Options.Create(new ChannelOutboundSettings
        {
            Profiles = new Dictionary<string, ChannelOutboundProfile>
            {
                ["convert"] = new() { ProjectId = projectId, AgentId = converterId,
                    PromptFile = "convert.md", Trigger = ChannelOutboundTrigger.EveryAgentReply },
            },
        });
        await File.WriteAllTextAsync(Path.Combine(root, "convert.md"), "Convert the frozen reply.");
        await using var firstDb = new AppDbContext(options);
        await using var secondDb = new AppDbContext(options);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<ChannelOutboundSendOutcome>? firstCall = null;
        Task<ChannelOutboundSendOutcome>? secondCall = null;
        try
        {
            firstDb.Projects.Add(new Project { Id = projectId, Name = "identity-" + projectId.ToString("N"),
                CreatedAt = now, UpdatedAt = now });
            firstDb.Boards.Add(new Board { Id = boardId, ProjectId = projectId, Name = "identity",
                CreatedAt = now, UpdatedAt = now });
            firstDb.Agents.AddRange(
                new Agent { Id = inboundId, BoardId = boardId, Name = "inbound",
                    Slug = "inbound-" + inboundId.ToString("N"), WorkingDirectory = root },
                new Agent { Id = converterId, BoardId = boardId, Name = "converter",
                    Slug = "converter-" + converterId.ToString("N"), WorkingDirectory = root });
            foreach (var id in new[] { xId, yId })
                firstDb.ChatChannels.Add(new ChatChannel { Id = id, Provider = "fake",
                    ExternalId = id.ToString("N"), AgentId = inboundId,
                    OutboundAgentProfile = "convert", CreatedAt = now, UpdatedAt = now });
            firstDb.AgentSessions.Add(new AgentSession { Id = sessionId, DefinitionName = "identity",
                Cwd = root, CreatedAt = now, StartedAt = now, LastSeenAt = now });
            await firstDb.SaveChangesAsync();

            var first = new ChannelOutboundService(new ChannelOutboundStore(firstDb), new ChatChannelStore(firstDb), new EfUnitOfWork(firstDb), store, producer, settings, TimeProvider.System);
            var second = new ChannelOutboundService(new ChannelOutboundStore(secondDb), new ChatChannelStore(secondDb), new EfUnitOfWork(secondDb), store, producer, settings, TimeProvider.System);
            first.ProbeBarrierAsync = async (boundary, _, ct) =>
            {
                if (boundary != "admission-before-commit") return;
                entered.TrySetResult();
                await release.Task.WaitAsync(ct);
            };
            var x = new ChannelReply { Channel = "fake", ConversationId = xId.ToString("N"),
                Text = "same frozen answer", Attachments =
                [new OutboundAttachment { Kind = AttachmentKind.File, Name = "source.md",
                    Mime = "text/markdown", Content = "# source\n"u8.ToArray() }] };
            var sourceTaskId = Guid.NewGuid();
            var source = new ChannelOutboundSource(sessionId, 10, 11, 12, "trailing", [], sourceTaskId);
            firstCall = first.SendAsync(x, ChannelOutboundOrigin.AgentReply, source, CancellationToken.None);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            secondCall = second.SendAsync(x, ChannelOutboundOrigin.AgentReply, source, CancellationToken.None);
            await Task.Delay(100);
            secondCall.IsCompleted.ShouldBeFalse();
            await using (var observer = new AppDbContext(options))
                (await observer.ChannelOutboundDeliveries.CountAsync()).ShouldBe(0);
            release.TrySetResult();
            (await firstCall.WaitAsync(TimeSpan.FromSeconds(15))).ShouldBe(ChannelOutboundSendOutcome.Deferred);
            (await secondCall.WaitAsync(TimeSpan.FromSeconds(15))).ShouldBe(ChannelOutboundSendOutcome.Deferred);

            // The same source window can answer another destination, and a later
            // trailing window for X is a distinct reply even with identical bytes.
            (await second.SendAsync(x with { ConversationId = yId.ToString("N") },
                ChannelOutboundOrigin.AgentReply, source, CancellationToken.None))
                .ShouldBe(ChannelOutboundSendOutcome.Deferred);

            var pumpDb = new AppDbContext(options);
            await using (pumpDb)
            {
                var tasks = new AgentTaskService(new AgentTaskStore(pumpDb),
                    new DelegationWorkspaceResolver(NullLogger<DelegationWorkspaceResolver>.Instance),
                    Options.Create(new DelegationSettings { AllowedRoots = [root] }),
                    new MockEventBus(), new RecordingSessionStopper(), TimeProvider.System,
                    NullLogger<AgentTaskService>.Instance);
                var pump = ChannelOutboundPumpTestFactory.Create(pumpDb,
                    new OutboundConversionTaskRunner(new OutboundConversionTaskStore(pumpDb), new EfUnitOfWork(pumpDb), tasks), store, producer,
                    Options.Create(new AntiphonMessagingOptions()), TimeProvider.System,
                    NullLogger<ChannelOutboundDeliveryPump>.Instance, settings);
                (await pump.TickAsync(CancellationToken.None)).ShouldBe(2);
                pumpDb.ChangeTracker.Clear();
                var xDelivery = await pumpDb.ChannelOutboundDeliveries.SingleAsync(d => d.ChannelId == xId);
                var yDelivery = await pumpDb.ChannelOutboundDeliveries.SingleAsync(d => d.ChannelId == yId);
                xDelivery.State.ShouldBe(ChannelOutboundDeliveryState.Converting);
                yDelivery.State.ShouldBe(ChannelOutboundDeliveryState.Pending);
                var pdf = "%PDF-1.4 X-only\n"u8.ToArray();
                var output = Path.Combine(Path.GetDirectoryName(xDelivery.InputPath)!, "output");
                await File.WriteAllBytesAsync(Path.Combine(output, "x.pdf"), pdf);
                await File.WriteAllTextAsync(Path.Combine(output, "manifest.json"), JsonSerializer.Serialize(new
                {
                    version = 1, deliveryId = xDelivery.Id, disposition = "converted",
                    files = new[] { new { path = "x.pdf", name = "x.pdf", mime = "application/pdf",
                        length = pdf.Length,
                        sha256 = Convert.ToHexString(SHA256.HashData(pdf)).ToLowerInvariant() } },
                }));
                var xTask = await pumpDb.AgentTasks.SingleAsync(t => t.Id == xDelivery.ConversionTaskId);
                xTask.Status = AgentTaskStatus.Succeeded;
                xTask.CompletedAt = DateTime.UtcNow;
                await pumpDb.SaveChangesAsync();
                (await pump.TickAsync(CancellationToken.None)).ShouldBe(2);
                pumpDb.ChangeTracker.Clear();
                yDelivery = await pumpDb.ChannelOutboundDeliveries.SingleAsync(d => d.ChannelId == yId);
                yDelivery.State.ShouldBe(ChannelOutboundDeliveryState.Converting);
                var yTask = await pumpDb.AgentTasks.SingleAsync(t => t.Id == yDelivery.ConversionTaskId);
                yTask.Status = AgentTaskStatus.Failed;
                yTask.CompletedAt = DateTime.UtcNow;
                await pumpDb.SaveChangesAsync();
                (await pump.TickAsync(CancellationToken.None)).ShouldBe(1);
            }
            producer.SentReplies.Count.ShouldBe(2);
            var xReply = producer.SentReplies.Single(r => r.ConversationId == xId.ToString("N"));
            var yReply = producer.SentReplies.Single(r => r.ConversationId == yId.ToString("N"));
            xReply.Attachments.Count.ShouldBe(2);
            xReply.Attachments[0].Content.ShouldBe("# source\n"u8.ToArray());
            xReply.Attachments[1].Content.ShouldBe("%PDF-1.4 X-only\n"u8.ToArray());
            yReply.Attachments.ShouldHaveSingleItem().Content.ShouldBe("# source\n"u8.ToArray());
            yReply.Text.ShouldContain("Conversion unavailable");

            (await second.SendAsync(x, ChannelOutboundOrigin.AgentReply,
                source with { LastTextSequence = 13 }, CancellationToken.None))
                .ShouldBe(ChannelOutboundSendOutcome.Deferred);
            foreach (var changed in new[]
            {
                source with { PromptSequence = 11 },
                source with { FirstTextSequence = 10 },
                source with { SendKind = "main" },
            })
                (await second.SendAsync(x, ChannelOutboundOrigin.AgentReply, changed,
                    CancellationToken.None)).ShouldBe(ChannelOutboundSendOutcome.Deferred);
            await using var verify = new AppDbContext(options);
            var deliveries = await verify.ChannelOutboundDeliveries.AsNoTracking().ToListAsync();
            deliveries.Count.ShouldBe(6);
            deliveries.Select(d => d.SourceKey).Distinct().Count().ShouldBe(6);
            deliveries.Count(d => d.ChannelId == xId).ShouldBe(5);
            deliveries.Count(d => d.ChannelId == yId).ShouldBe(1);
            deliveries.Select(d => d.InputSha256).Distinct().Count().ShouldBe(2);
            deliveries.ShouldAllBe(d => d.SourceTaskId == sourceTaskId);
            deliveries.Count(d => d.State == ChannelOutboundDeliveryState.Published).ShouldBe(2);
            deliveries.Count(d => d.State == ChannelOutboundDeliveryState.Pending).ShouldBe(4);
            deliveries.Single(d => d.ChannelId == xId && d.State == ChannelOutboundDeliveryState.Published)
                .ConversionOutcome.ShouldBe("Converted");
            deliveries.Single(d => d.ChannelId == yId).ConversionOutcome.ShouldBe("Fallback");
            producer.SentReplies.Count.ShouldBe(2);
        }
        finally
        {
            release.TrySetResult();
            if (firstCall is not null) try { await firstCall.WaitAsync(TimeSpan.FromSeconds(15)); } catch { }
            if (secondCall is not null) try { await secondCall.WaitAsync(TimeSpan.FromSeconds(15)); } catch { }
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    [Arguments("before-conversion-create")]
    [Arguments("conversion-task-committed")]
    public async Task Two_pumps_create_one_linked_task_and_expired_lease_takeover_fences_old_owner(
        string barrier)
    {
        var root = Directory.CreateTempSubdirectory("c0418-pump-race-").FullName;
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(isolated.ConnectionString);
        var now = DateTime.UtcNow;
        var clock = new FakeTimeProvider(new DateTimeOffset(now));
        var projectId = Guid.NewGuid();
        var boardId = Guid.NewGuid();
        var inboundId = Guid.NewGuid();
        var converterId = Guid.NewGuid();
        var channelId = Guid.NewGuid();
        var deliveryId = Guid.NewGuid();
        var files = new ChannelOutboundFileStore(Path.Combine(root, "store"));
        var producer = new FakeAntiphonMessagingClient();
        var settings = Options.Create(new ChannelOutboundSettings
        {
            Profiles = new Dictionary<string, ChannelOutboundProfile>
            {
                ["convert"] = new() { ProjectId = projectId, AgentId = converterId,
                    PromptFile = "convert.md", Trigger = ChannelOutboundTrigger.EveryAgentReply },
            },
        });
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstOwnerCreatedTasks = 0;
        Task<int>? firstTick = null;
        try
        {
            var frozen = await files.StageAsync(deliveryId, new ChannelReply
            {
                Channel = "fake", ConversationId = channelId.ToString("N"), Text = "frozen",
            }, CancellationToken.None);
            await File.WriteAllTextAsync(Path.Combine(root, "convert.md"), "Convert.");
            await using (var seed = new AppDbContext(options))
            {
                seed.Projects.Add(new Project { Id = projectId, Name = "pump-" + projectId.ToString("N"),
                    CreatedAt = now, UpdatedAt = now });
                seed.Boards.Add(new Board { Id = boardId, ProjectId = projectId, Name = "pump",
                    CreatedAt = now, UpdatedAt = now });
                seed.Agents.AddRange(
                    new Agent { Id = inboundId, BoardId = boardId, Name = "inbound",
                        Slug = "inbound-" + inboundId.ToString("N"), WorkingDirectory = root },
                    new Agent { Id = converterId, BoardId = boardId, Name = "converter",
                        Slug = "converter-" + converterId.ToString("N"), WorkingDirectory = root });
                seed.ChatChannels.Add(new ChatChannel { Id = channelId, Provider = "fake",
                    ExternalId = channelId.ToString("N"), AgentId = inboundId,
                    OutboundAgentProfile = "convert", CreatedAt = now, UpdatedAt = now });
                seed.ChannelOutboundDeliveries.Add(new ChannelOutboundDelivery
                {
                    Id = deliveryId, SourceKey = Guid.NewGuid().ToString("N"), ChannelId = channelId,
                    ProjectId = projectId, InboundAgentId = inboundId, SourceSessionId = Guid.NewGuid(),
                    SendKind = "main", ProfileName = "convert", ConverterAgentId = converterId,
                    PromptRevision = new string('a', 64), PromptText = "Convert.",
                    Trigger = ChannelOutboundTrigger.EveryAgentReply.ToString(),
                    InputPath = frozen.ReplyPath, InputSha256 = frozen.ReplySha256,
                    State = ChannelOutboundDeliveryState.Pending, CreatedAt = now,
                    DeadlineAt = now.AddHours(1),
                });
                await seed.SaveChangesAsync();
            }
            await using var firstDb = new AppDbContext(options);
            await using var secondDb = new AppDbContext(options);
            OutboundConversionTaskRunner Runner(AppDbContext db)
            {
                var tasks = new AgentTaskService(new AgentTaskStore(db),
                    new DelegationWorkspaceResolver(NullLogger<DelegationWorkspaceResolver>.Instance),
                    Options.Create(new DelegationSettings { AllowedRoots = [root] }),
                    new MockEventBus(), new RecordingSessionStopper(), clock,
                    NullLogger<AgentTaskService>.Instance);
                return new OutboundConversionTaskRunner(new OutboundConversionTaskStore(db), new EfUnitOfWork(db), tasks);
            }
            var firstRunner = Runner(firstDb);
            firstRunner.ProbeBarrierAsync = async (boundary, _, ct) =>
            {
                if (boundary != "conversion-task-committed") return;
                Interlocked.Increment(ref firstOwnerCreatedTasks);
                if (barrier != boundary) return;
                entered.TrySetResult();
                await release.Task.WaitAsync(ct);
            };
            var first = ChannelOutboundPumpTestFactory.Create(firstDb, firstRunner, files, producer,
                Options.Create(new AntiphonMessagingOptions()), clock,
                NullLogger<ChannelOutboundDeliveryPump>.Instance, settings);
            first.ProbeBarrierAsync = async (boundary, _, ct) =>
            {
                if (barrier != "before-conversion-create" || boundary != barrier) return;
                entered.TrySetResult();
                await release.Task.WaitAsync(ct);
            };
            var second = ChannelOutboundPumpTestFactory.Create(secondDb, Runner(secondDb), files, producer,
                Options.Create(new AntiphonMessagingOptions()), clock,
                NullLogger<ChannelOutboundDeliveryPump>.Instance, settings);
            firstTick = first.TickAsync(CancellationToken.None);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            (await second.TickAsync(CancellationToken.None)).ShouldBe(0);
            Guid? firstLeaseOwner;
            await using (var verify = new AppDbContext(options))
            {
                var delivery = await verify.ChannelOutboundDeliveries.AsNoTracking().SingleAsync();
                firstLeaseOwner = delivery.LeaseOwner;
                firstLeaseOwner.ShouldNotBeNull();
                delivery.State.ShouldBe(barrier == "conversion-task-committed"
                    ? ChannelOutboundDeliveryState.Converting : ChannelOutboundDeliveryState.Pending);
                (await verify.AgentTasks.CountAsync(t => t.OutboundDeliveryId == deliveryId))
                    .ShouldBe(barrier == "conversion-task-committed" ? 1 : 0);
            }
            clock.Advance(TimeSpan.FromMinutes(6));
            var secondTick = second.TickAsync(CancellationToken.None);
            if (barrier == "before-conversion-create")
            {
                // The first pump still holds the advisory lock at this barrier.
                // Confirm the second owner has claimed the expired lease before
                // releasing the first; otherwise scheduling can let the old owner
                // create the task before the intended takeover even starts.
                var claimed = false;
                for (var attempt = 0; attempt < 300 && !secondTick.IsCompleted; attempt++)
                {
                    await using var observation = new AppDbContext(options);
                    var owner = await observation.ChannelOutboundDeliveries.AsNoTracking()
                        .Where(d => d.Id == deliveryId).Select(d => d.LeaseOwner).SingleAsync();
                    if (owner is not null && owner != firstLeaseOwner)
                    {
                        claimed = true;
                        break;
                    }
                    await Task.Delay(50);
                }
                claimed.ShouldBeTrue("the competing pump must claim the expired lease before the old owner resumes");
            }
            else
                (await secondTick.WaitAsync(TimeSpan.FromSeconds(15))).ShouldBe(1);
            release.TrySetResult();
            (await firstTick.WaitAsync(TimeSpan.FromSeconds(15))).ShouldBe(1);
            if (barrier == "before-conversion-create")
                (await secondTick.WaitAsync(TimeSpan.FromSeconds(15))).ShouldBe(1);
            firstOwnerCreatedTasks.ShouldBe(barrier == "conversion-task-committed" ? 1 : 0);
            await using (var verify = new AppDbContext(options))
            {
                var delivery = await verify.ChannelOutboundDeliveries.AsNoTracking().SingleAsync();
                delivery.State.ShouldBe(ChannelOutboundDeliveryState.Converting);
                delivery.ConversionTaskId.ShouldNotBeNull();
                delivery.LeaseOwner.ShouldBeNull();
                delivery.PublishedAt.ShouldBeNull();
                var tasks = await verify.AgentTasks.AsNoTracking()
                    .Where(t => t.OutboundDeliveryId == deliveryId).ToListAsync();
                tasks.ShouldHaveSingleItem().Id.ShouldBe(delivery.ConversionTaskId.Value);
            }
            (await first.TickAsync(CancellationToken.None)).ShouldBe(1);
            await using (var verify = new AppDbContext(options))
            {
                (await verify.AgentTasks.CountAsync(t => t.OutboundDeliveryId == deliveryId)).ShouldBe(1);
                (await verify.AgentTasks.Where(t => t.OutboundDeliveryId == deliveryId)
                    .ExecuteUpdateAsync(u => u.SetProperty(t => t.Status, AgentTaskStatus.Failed)))
                    .ShouldBe(1);
            }
            await Task.WhenAll(first.TickAsync(CancellationToken.None), second.TickAsync(CancellationToken.None));
            await Task.WhenAll(first.TickAsync(CancellationToken.None), second.TickAsync(CancellationToken.None));
            producer.SentReplies.ShouldHaveSingleItem().Text.ShouldContain("frozen");
            await using (var verify = new AppDbContext(options))
            {
                var delivery = await verify.ChannelOutboundDeliveries.AsNoTracking().SingleAsync();
                delivery.State.ShouldBe(ChannelOutboundDeliveryState.Published);
                delivery.PublishedAt.ShouldNotBeNull();
                (await verify.AgentTasks.CountAsync(t => t.OutboundDeliveryId == deliveryId)).ShouldBe(1);
            }
        }
        finally
        {
            release.TrySetResult();
            if (firstTick is not null) try { await firstTick.WaitAsync(TimeSpan.FromSeconds(15)); } catch { }
            Directory.Delete(root, recursive: true);
        }
    }
}
