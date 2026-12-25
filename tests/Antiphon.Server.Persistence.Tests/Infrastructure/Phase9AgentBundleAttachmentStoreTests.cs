using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9AgentBundleAttachmentStoreTests
{
    private static readonly DateTime At = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Keys_read_untracked_in_position_then_key_order_and_rows_list_tracked_for_one_agent()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var first = Agent("bundle-first");
        var second = Agent("bundle-second");
        var other = Agent("bundle-other");
        db.Agents.AddRange(first, second, other);
        db.AgentBundleAttachments.AddRange(
            Row(first.Id, "b", 1), Row(first.Id, "a", 1), Row(first.Id, "z", 0),
            Row(second.Id, "c", 0), Row(other.Id, "o", 0));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new AgentBundleAttachmentStore(db);

        (await store.ReadKeysAsync([first.Id, second.Id], default)).ShouldBe(
        [
            new AgentBundleKey(second.Id, "c"), new AgentBundleKey(first.Id, "z"),
            new AgentBundleKey(first.Id, "a"), new AgentBundleKey(first.Id, "b"),
        ]);
        db.ChangeTracker.Entries().ShouldBeEmpty();

        var rows = await store.ListTrackedAsync(first, default);
        rows.Select(r => r.BundleKey).Order().ShouldBe(["a", "b", "z"]);
        db.ChangeTracker.Entries<AgentBundleAttachment>().Count().ShouldBe(3);

        store.RemoveRange(rows);
        store.Add(Row(first.Id, "n", 0));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        (await db.AgentBundleAttachments.AsNoTracking().Where(a => a.AgentId == first.Id)
            .Select(a => a.BundleKey).ToListAsync()).ShouldBe(["n"]);
        (await db.AgentBundleAttachments.CountAsync(a => a.AgentId != first.Id)).ShouldBe(2);
    }

    private static Agent Agent(string name) => new()
    {
        Id = Guid.NewGuid(), Name = name, Slug = name, WorkingDirectory = Path.GetTempPath(), Details = "phase9",
        Status = AgentStatus.Running, ModelLevel = AgentModelLevel.High, CreatedAt = At, UpdatedAt = At,
    };

    private static AgentBundleAttachment Row(Guid agentId, string key, int position) => new()
    {
        AgentId = agentId, BundleKey = key, Position = position, CreatedAt = At,
    };
}
