using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9ChannelOutboundDeliveryStoreTests
{
    [Test]
    public async Task Claim_returns_the_row_count_and_stale_owners_cannot_release_a_takeover()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        var ct = CancellationToken.None;
        var now = new DateTime(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc);
        var firstOwner = Guid.NewGuid();
        var secondOwner = Guid.NewGuid();
        var project = new Project { Id = Guid.NewGuid(), Name = "outbound", CreatedAt = now, UpdatedAt = now };
        var board = new Board { Id = Guid.NewGuid(), ProjectId = project.Id, Name = "outbound", CreatedAt = now, UpdatedAt = now };
        var agent = new Agent { Id = Guid.NewGuid(), BoardId = board.Id, Name = "outbound", Slug = "outbound" };
        var channel = new ChatChannel
        {
            Id = Guid.NewGuid(), AgentId = agent.Id, Provider = "fake", ExternalId = "outbound", CreatedAt = now, UpdatedAt = now,
        };
        var delivery = new ChannelOutboundDelivery
        {
            Id = Guid.NewGuid(), ChannelId = channel.Id, ProjectId = project.Id, InboundAgentId = agent.Id,
            SourceSessionId = Guid.NewGuid(), SourceKey = "outbound", SendKind = "main", Trigger = "Passthrough",
            State = ChannelOutboundDeliveryState.Ready, CreatedAt = now, DeadlineAt = now.AddHours(1),
        };
        await using (var seed = new AppDbContext(options))
        {
            seed.AddRange(project, board, agent, channel, delivery);
            await seed.SaveChangesAsync(ct);
        }

        await using var first = new AppDbContext(options);
        await using var second = new AppDbContext(options);
        var firstStore = new ChannelOutboundDeliveryStore(first);
        var secondStore = new ChannelOutboundDeliveryStore(second);
        var candidate = (await firstStore.ReadSendPageAsync(now, false, false, null, null, 32, ct)).ShouldHaveSingleItem();
        var expires = now.AddSeconds(1);
        (await firstStore.ClaimAsync(delivery.Id, candidate.Version, firstOwner, now, expires, ct)).ShouldBe(1);
        (await secondStore.ClaimAsync(delivery.Id, candidate.Version, secondOwner, expires, now.AddMinutes(1), ct)).ShouldBe(0);
        candidate = (await secondStore.ReadSendPageAsync(expires, false, false, null, null, 32, ct)).ShouldHaveSingleItem();
        (await secondStore.ClaimAsync(delivery.Id, candidate.Version, secondOwner, expires, now.AddMinutes(1), ct)).ShouldBe(1);
        await firstStore.ReleaseAsync(delivery.Id, firstOwner, ct);

        await using var tx = await new EfUnitOfWork(second).BeginAsync(ct);
        var current = await secondStore.LockPublicationAsync(delivery.Id, ct);
        current.LeaseOwner.ShouldBe(secondOwner);
        current.Version.ShouldBe(2);
        await tx.CommitAsync(ct);
    }
}
