using System.Security.Cryptography;
using System.Text;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9OutboundRecordingStoreTests
{
    [Test]
    public async Task Failure_store_uses_the_capture_lock_and_locks_the_delivery()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var writer = new AppDbContext(options);
        await using var observer = new AppDbContext(options);
        var delivery = await SeedDeliveryAsync(writer);
        await using var transaction = await new EfUnitOfWork(writer).BeginAsync(default, joinExisting: false);
        var store = new ChannelOutboundFailureStore(writer);
        (await store.ReadDestinationsAsync(["test:outbound"], default)).Single().Id.ShouldBe(delivery.ChannelId);
        await store.LockDestinationAsync(delivery.ChannelId, default);
        (await store.LockDeliveryAsync(delivery.Id, default)).Id.ShouldBe(delivery.Id);

        await using var otherTransaction = await new EfUnitOfWork(observer).BeginAsync(default, joinExisting: false);
        var key = BitConverter.ToInt64(SHA256.HashData(
            Encoding.UTF8.GetBytes("channel-outbound:" + delivery.ChannelId.ToString("N"))), 0);
        var acquired = await observer.Database.SqlQuery<bool>(
            $"SELECT pg_try_advisory_xact_lock({key}) AS \"Value\"").SingleAsync();
        acquired.ShouldBeFalse();
        var error = await Should.ThrowAsync<Npgsql.PostgresException>(() => observer.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT 1 FROM \"ChannelOutboundDeliveries\" WHERE \"Id\" = {delivery.Id} FOR UPDATE NOWAIT"));
        error.SqlState.ShouldBe(Npgsql.PostgresErrorCodes.LockNotAvailable);
    }

    [Test]
    public async Task Conversion_fence_rejects_a_stale_version_and_preserves_the_tracked_save()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var writer = new AppDbContext(options);
        await using var observer = new AppDbContext(options);
        var delivery = await SeedDeliveryAsync(writer);
        var store = new OutboundConversionTaskStore(writer);
        var work = new EfUnitOfWork(writer);
        await using var transaction = await work.BeginAsync(default, joinExisting: false);
        await Should.ThrowAsync<DbUpdateConcurrencyException>(() => store.FenceLeaseAsync(
            new ChannelOutboundDelivery { Id = delivery.Id, LeaseOwner = delivery.LeaseOwner, Version = 1 }, default));

        await store.FenceLeaseAsync(delivery, default);
        delivery.Version.ShouldBe(6);
        delivery.Version++;
        delivery.State = ChannelOutboundDeliveryState.Converting;
        await work.SaveAsync(default);
        (await observer.ChannelOutboundDeliveries.AsNoTracking().SingleAsync()).Version.ShouldBe(5);
        await transaction.CommitAsync(default);

        var saved = await observer.ChannelOutboundDeliveries.AsNoTracking().SingleAsync();
        saved.State.ShouldBe(ChannelOutboundDeliveryState.Converting);
        saved.Version.ShouldBe(7);
    }

    private static async Task<ChannelOutboundDelivery> SeedDeliveryAsync(AppDbContext db)
    {
        var now = DateTime.UtcNow;
        var channel = new ChatChannel { Id = Guid.NewGuid(), Provider = "test", ExternalId = "outbound" };
        var delivery = new ChannelOutboundDelivery
        {
            Id = Guid.NewGuid(), ChannelId = channel.Id, SourceKey = "outbound",
            CreatedAt = now, DeadlineAt = now.AddMinutes(5), LeaseUntil = now.AddMinutes(5),
            LeaseOwner = Guid.NewGuid(), State = ChannelOutboundDeliveryState.Pending, Version = 5,
        };
        db.AddRange(channel, delivery);
        await db.SaveChangesAsync();
        return delivery;
    }
}
