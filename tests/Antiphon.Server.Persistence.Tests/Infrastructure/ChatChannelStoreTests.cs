using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// CARD-1729 Phase 9: the EF <see cref="ChatChannelStore"/> against Postgres, on what its in-memory fake reproduces:
/// tracked and untracked reads, a save of a tracked change and an added channel, the unique (Provider, ExternalId),
/// and the set-based reply stamp that leaves the inbound columns alone.
/// </summary>
[Category("Integration")]
public sealed class ChatChannelStoreTests
{
    [Test]
    public async Task Reads_saves_stamps_and_refuses_a_duplicate_conversation()
    {
        var options = TestDbFixture.CreateDbContextOptions();
        var at = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        var external = "phase9-" + Guid.NewGuid().ToString("N");
        var channel = new ChatChannel
        {
            Id = Guid.NewGuid(), Provider = "telegram", ExternalId = external, Kind = ChatChannelKind.Direct,
            LastMessageAt = at, LastAuthor = "Mike", CreatedAt = at, UpdatedAt = at,
        };
        try
        {
            await using (var db = new AppDbContext(options))
            {
                var store = new ChatChannelStore(db);
                store.Add(channel);
                await store.SaveAsync(CancellationToken.None);
            }

            await using (var db = new AppDbContext(options))
            {
                var store = new ChatChannelStore(db);
                var tracked = (await store.FindByConversationAsync("telegram", external, CancellationToken.None)).ShouldNotBeNull();
                (await store.FindTrackedAsync(channel.Id, CancellationToken.None)).ShouldBeSameAs(tracked);
                (await store.FindByConversationAsync("Telegram", external, CancellationToken.None)).ShouldBeNull("ordinal");
                tracked.Title = "family";
                await store.SaveAsync(CancellationToken.None);

                await store.StampLastReplyAsync("telegram", external, at.AddMinutes(5), "pong", CancellationToken.None);
                tracked.LastReplyAt.ShouldBeNull("the set-based stamp does not refresh a tracked instance");
            }

            await using (var db = new AppDbContext(options))
            {
                var row = await db.ChatChannels.AsNoTracking().SingleAsync(c => c.Id == channel.Id);
                (row.Title, row.LastReplyAt, row.LastReplyPreview, row.LastAuthor).ShouldBe(("family", at.AddMinutes(5), "pong", "Mike"));
                var store = new ChatChannelStore(db);
                (await store.FindAsync(channel.Id, CancellationToken.None)).ShouldNotBeNull();
                db.ChangeTracker.Entries().ShouldBeEmpty("an untracked read");
                store.Add(new ChatChannel
                {
                    Id = Guid.NewGuid(), Provider = "telegram", ExternalId = external, Kind = ChatChannelKind.Direct,
                    CreatedAt = at, UpdatedAt = at,
                });
                await Should.ThrowAsync<DbUpdateException>(() => store.SaveAsync(CancellationToken.None));
            }
        }
        finally
        {
            await using var cleanup = new AppDbContext(options);
            await cleanup.ChatChannels.Where(c => c.ExternalId == external).ExecuteDeleteAsync();
        }
    }
}
