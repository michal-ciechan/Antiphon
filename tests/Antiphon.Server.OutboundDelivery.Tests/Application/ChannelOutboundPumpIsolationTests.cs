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
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// Two pumps that can run together must each see only the rows they seeded. The send page is every channel.
/// </summary>
[Category("Integration")]
[ParallelLimiter<OutboundDeliveryProcessLimit>]
public sealed class ChannelOutboundPumpIsolationTests
{
    [Test]
    public async Task Overlapping_pumps_keep_exact_counts()
    {
        var readyRoot = Path.Combine(Path.GetTempPath(), "antiphon-outbound-overlap-ready-" + Guid.NewGuid().ToString("N"));
        var publishingRoot = Path.Combine(Path.GetTempPath(), "antiphon-outbound-overlap-publishing-" + Guid.NewGuid().ToString("N"));
        var readyFiles = new ChannelOutboundFileStore(readyRoot);
        var publishingFiles = new ChannelOutboundFileStore(publishingRoot);
        await using var ready = await OutboundPumpDatabase.OpenAsync();
        await using var publishing = await OutboundPumpDatabase.OpenAsync();
        var readyChannel = await SeedReadyAsync(ready.Db, readyFiles);
        var publishingChannel = await SeedExpiredPublishingAsync(publishing.Db, publishingFiles);
        try
        {
            var readyPump = Pump(ready.Db, readyFiles, new FakeAntiphonMessagingClient());
            var publishingPump = Pump(publishing.Db, publishingFiles, new FakeAntiphonMessagingClient());
            (await readyPump.TickAsync(CancellationToken.None)).ShouldBe(3);
            (await publishingPump.TickAsync(CancellationToken.None)).ShouldBe(1);
        }
        finally
        {
            await DeleteChannelAsync(ready.Db, readyChannel);
            await DeleteChannelAsync(publishing.Db, publishingChannel);
            if (Directory.Exists(readyRoot))
                Directory.Delete(readyRoot, true);
            if (Directory.Exists(publishingRoot))
                Directory.Delete(publishingRoot, true);
        }
    }

    private static ChannelOutboundDeliveryPump Pump(AppDbContext db, ChannelOutboundFileStore files,
        FakeAntiphonMessagingClient producer) =>
        ChannelOutboundPumpTestFactory.Create(db, null!, files, producer,
            Options.Create(new AntiphonMessagingOptions()), TimeProvider.System,
            NullLogger<ChannelOutboundDeliveryPump>.Instance);

    private static async Task<Guid> SeedReadyAsync(AppDbContext db, ChannelOutboundFileStore files)
    {
        var channelId = Guid.NewGuid();
        var graph = await GraphAsync(db, channelId, filesRoot: null);
        var now = graph.Now;
        for (var index = 0; index < 3; index++)
        {
            var id = Guid.NewGuid();
            var snapshot = await files.StageAsync(id, new ChannelReply
            {
                Channel = "fake", ConversationId = channelId.ToString("N"), Text = "ready-" + index,
            }, CancellationToken.None);
            db.ChannelOutboundDeliveries.Add(Delivery(id, graph, snapshot.ReplyPath, snapshot.ReplySha256,
                ChannelOutboundDeliveryState.Ready, now.AddMilliseconds(index), leaseUntil: null, attempts: 0));
        }
        await db.SaveChangesAsync();
        return channelId;
    }

    private static async Task<Guid> SeedExpiredPublishingAsync(AppDbContext db, ChannelOutboundFileStore files)
    {
        var channelId = Guid.NewGuid();
        var deliveryId = Guid.NewGuid();
        var graph = await GraphAsync(db, channelId, filesRoot: null);
        var snapshot = await files.StageAsync(deliveryId, new ChannelReply
        {
            Channel = "fake", ConversationId = channelId.ToString("N"), Text = "expired-publishing",
        }, CancellationToken.None);
        db.ChannelOutboundDeliveries.Add(Delivery(deliveryId, graph, snapshot.ReplyPath, snapshot.ReplySha256,
            ChannelOutboundDeliveryState.Publishing, graph.Now, graph.Now.AddSeconds(-1), attempts: 1));
        await db.SaveChangesAsync();
        return channelId;
    }

    private static async Task<(Guid ProjectId, Guid BoardId, Guid AgentId, Guid ChannelId, DateTime Now)> GraphAsync(
        AppDbContext db, Guid channelId, string? filesRoot)
    {
        var projectId = Guid.NewGuid();
        var boardId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        db.Projects.Add(new Project
        {
            Id = projectId, Name = "overlap-" + projectId.ToString("N"), CreatedAt = now, UpdatedAt = now,
        });
        db.Boards.Add(new Board
        {
            Id = boardId, Name = "overlap", ProjectId = projectId, CreatedAt = now, UpdatedAt = now,
        });
        db.Agents.Add(new Agent
        {
            Id = agentId, BoardId = boardId, Name = "overlap",
            Slug = "overlap-" + agentId.ToString("N"), WorkingDirectory = filesRoot ?? Path.GetTempPath(),
        });
        db.ChatChannels.Add(new ChatChannel
        {
            Id = channelId, Provider = "fake", ExternalId = channelId.ToString("N"), AgentId = agentId,
            CreatedAt = now, UpdatedAt = now,
        });
        await db.SaveChangesAsync();
        return (projectId, boardId, agentId, channelId, now);
    }

    private static ChannelOutboundDelivery Delivery(Guid id,
        (Guid ProjectId, Guid BoardId, Guid AgentId, Guid ChannelId, DateTime Now) graph,
        string path, string sha, ChannelOutboundDeliveryState state, DateTime createdAt, DateTime? leaseUntil, int attempts) =>
        new()
        {
            Id = id, SourceKey = Guid.NewGuid().ToString("N"), ChannelId = graph.ChannelId,
            ProjectId = graph.ProjectId, InboundAgentId = graph.AgentId, SourceSessionId = Guid.NewGuid(),
            SendKind = "main", ProfileName = "", PromptRevision = new string('a', 64),
            InputPath = path, InputSha256 = sha, Trigger = "Passthrough", State = state,
            LeaseOwner = leaseUntil is null ? null : Guid.NewGuid(), LeaseUntil = leaseUntil,
            CreatedAt = createdAt, DeadlineAt = graph.Now.AddMinutes(2), PublicationAttempts = attempts,
        };

    private static async Task DeleteChannelAsync(AppDbContext db, Guid channelId)
    {
        var agentIds = await db.ChatChannels.Where(c => c.Id == channelId).Select(c => c.AgentId).ToListAsync();
        var boardIds = await db.Agents.Where(a => agentIds.Contains(a.Id)).Select(a => a.BoardId).ToListAsync();
        var projectIds = await db.Boards.Where(b => boardIds.Contains(b.Id)).Select(b => b.ProjectId).ToListAsync();
        await db.ChannelOutboundDeliveries.Where(d => d.ChannelId == channelId).ExecuteDeleteAsync();
        await db.ChatChannels.Where(c => c.Id == channelId).ExecuteDeleteAsync();
        await db.Agents.Where(a => agentIds.Contains(a.Id)).ExecuteDeleteAsync();
        await db.Boards.Where(b => boardIds.Contains(b.Id)).ExecuteDeleteAsync();
        await db.Projects.Where(p => projectIds.Contains(p.Id)).ExecuteDeleteAsync();
    }
}
