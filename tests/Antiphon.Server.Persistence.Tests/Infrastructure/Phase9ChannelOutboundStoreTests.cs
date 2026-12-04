using System.Security.Cryptography;
using System.Text;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9ChannelOutboundStoreTests
{
    [Test]
    public async Task Channel_lock_excludes_the_legacy_key_until_commit()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var holder = new AppDbContext(options);
        await using var contender = new AppDbContext(options);
        var channelId = Guid.NewGuid();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("channel-outbound:" + channelId.ToString("N")));
        var legacyKey = BitConverter.ToInt64(hash, 0);
        var store = new ChannelOutboundStore(holder);
        await using var transaction = await new EfUnitOfWork(holder).BeginAsync(default);
        await using var probe = await new EfUnitOfWork(contender).BeginAsync(default);

        async Task<bool> TryLegacyLockAsync() =>
            (await contender.Database.SqlQuery<bool>(
                $"SELECT pg_try_advisory_xact_lock({legacyKey}) AS \"Value\"").ToListAsync()).Single();

        await store.LockChannelAsync(channelId, default);
        (await TryLegacyLockAsync()).ShouldBeFalse();
        await transaction.CommitAsync(default);
        (await TryLegacyLockAsync()).ShouldBeTrue();
    }
}
