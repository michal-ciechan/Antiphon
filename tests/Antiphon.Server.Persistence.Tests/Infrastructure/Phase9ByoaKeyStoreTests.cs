using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9ByoaKeyStoreTests
{
    [Test]
    public async Task Usage_update_increments_the_selected_key_and_tracks_the_callers_transaction()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var store = new ByoaKeyStore(db);
        var work = new EfUnitOfWork(db);
        var first = NewKey("first", "aaaaaaaa");
        var other = NewKey("other", "bbbbbbbb");
        var at = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        store.AddKey(first);
        store.AddKey(other);
        await work.SaveAsync(default);

        await using (await work.BeginAsync(default))
        {
            store.AddRequest(new ByoaKeyRequest
            {
                Id = Guid.NewGuid(), KeyId = first.Id, OwnerLogin = first.OwnerLogin,
                Method = "GET", Path = "/api/review-runs", Outcome = "allowed", At = at,
            });
            await work.SaveAsync(default);
            await store.RecordUsageAsync(first.Id, at, default);
            (await store.ListKeyRequestsAsync(first.Id, 10, default)).ShouldHaveSingleItem();
            (await store.FindOwnedKeyAsync(first.OwnerLogin, first.Id, tracked: false, default))!.RequestCount.ShouldBe(1);
        }

        (await store.ListKeyRequestsAsync(first.Id, 10, default)).ShouldBeEmpty();
        await using var concurrentDb = new AppDbContext(options);
        await Task.WhenAll(
            store.RecordUsageAsync(first.Id, at, default),
            new ByoaKeyStore(concurrentDb).RecordUsageAsync(first.Id, at, default));

        var updated = await store.FindOwnedKeyAsync(first.OwnerLogin, first.Id, tracked: false, default);
        updated!.RequestCount.ShouldBe(2);
        updated.LastUsedAt.ShouldBe(at);
        (await store.FindOwnedKeyAsync(other.OwnerLogin, other.Id, tracked: false, default))!.RequestCount.ShouldBe(0);
        (await store.FindOwnedKeyAsync(other.OwnerLogin, first.Id, tracked: false, default)).ShouldBeNull();

        static ByoaKey NewKey(string owner, string prefix) => new()
        {
            Id = Guid.NewGuid(), OwnerLogin = owner, OwnerIdentity = owner,
            Prefix = prefix, Name = owner, KeyHash = new string(prefix[0], 64),
            CreatedAt = DateTime.UtcNow, RateLimitPerMinute = 10,
        };
    }
}
