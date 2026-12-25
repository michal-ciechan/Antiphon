using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9AwayDigestNotifierStoreTests
{
    [Test]
    public async Task Digest_channels_read_tracked_and_narrow_to_the_asked_channel_and_the_stamp_saves()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var now = new DateTime(2026, 12, 7, 9, 0, 0, DateTimeKind.Utc);
        ChatChannel Channel(bool digest) => new()
        {
            Id = Guid.NewGuid(), Provider = "telegram", ExternalId = Guid.NewGuid().ToString("N"),
            DigestEnabled = digest, CreatedAt = now, UpdatedAt = now,
        };
        var first = Channel(true);
        var second = Channel(true);
        var off = Channel(false);
        db.ChatChannels.AddRange(first, second, off);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new AwayDigestNotifierStore(db);

        (await store.ListDigestChannelsAsync(null, default)).Select(c => c.Id).ShouldBe([first.Id, second.Id], ignoreOrder: true);
        (await store.ListDigestChannelsAsync(off.Id, default)).ShouldBeEmpty();
        var asked = (await store.ListDigestChannelsAsync(second.Id, default)).ShouldHaveSingleItem();
        asked.DigestLastSentAt = now;
        await new EfUnitOfWork(db).SaveAsync(default);
        db.ChangeTracker.Clear();

        (await db.ChatChannels.FindAsync(second.Id))!.DigestLastSentAt.ShouldBe(now);
    }
}
