using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// CARD-1729 Phase 9: the EF <see cref="ChannelIngressIncidentStore"/> against Postgres. The service tests run on the
/// in-memory fake; this pins what the fake mirrors: one row per (topic, partition, offset), a replay refused by the
/// existence check, and the unique index that refuses a concurrent insert.
/// </summary>
[Category("Integration")]
public sealed class ChannelIngressIncidentStoreTests
{
    [Test]
    public async Task One_row_per_topic_partition_and_offset()
    {
        var options = TestDbFixture.CreateDbContextOptions();
        var offset = Random.Shared.NextInt64(1_000_000_000, 9_000_000_000);
        var ids = new List<Guid>();
        try
        {
            await using (var db = new AppDbContext(options))
            {
                var store = new ChannelIngressIncidentStore(db);
                var first = Incident(offset);
                ids.Add(first.Id);
                (await store.TryAddAsync(first, CancellationToken.None)).ShouldBeTrue();
                var replay = Incident(offset);
                ids.Add(replay.Id);
                (await store.TryAddAsync(replay, CancellationToken.None)).ShouldBeFalse("the replay finds the row");
                var next = Incident(offset + 1);
                ids.Add(next.Id);
                (await store.TryAddAsync(next, CancellationToken.None)).ShouldBeTrue();
            }

            await using (var db = new AppDbContext(options))
            {
                (await db.ChannelIngressIncidents.AsNoTracking().CountAsync(i => ids.Contains(i.Id))).ShouldBe(2);
                var index = db.Model.FindEntityType(typeof(ChannelIngressIncident))!.GetIndexes()
                    .Single(i => i.GetDatabaseName() == "IX_ChannelIngressIncidents_Topic_Partition_Offset");
                index.IsUnique.ShouldBeTrue("a concurrent insert that passes the existence check still fails");
                index.Properties.Select(p => p.Name).ShouldBe([
                    nameof(ChannelIngressIncident.Topic), nameof(ChannelIngressIncident.Partition),
                    nameof(ChannelIngressIncident.Offset)]);
            }
        }
        finally
        {
            await using var cleanup = new AppDbContext(options);
            await cleanup.ChannelIngressIncidents.Where(i => ids.Contains(i.Id)).ExecuteDeleteAsync();
        }
    }

    private static ChannelIngressIncident Incident(long offset) => new()
    {
        Id = Guid.NewGuid(),
        Provider = "slack",
        ConversationId = "C-store",
        OriginalMessageId = "msg-store",
        Topic = "channels.inbound.store-test",
        Partition = 0,
        Offset = offset,
        FirstSeenAt = DateTimeOffset.UtcNow.AddMinutes(-12),
        DetectedAt = DateTimeOffset.UtcNow,
        Acknowledged = true,
        CreatedAt = DateTime.UtcNow,
    };
}
