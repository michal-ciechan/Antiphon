using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9DelegationCapabilityStoreTests
{
    private static readonly DateTime At = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Name_scope_find_list_and_add_reads_track_and_order_as_the_service_did()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var (boardId, _) = await Phase9Rows.BoardWithCardAsync(db, "CARD-0001");
        var projectId = await db.Boards.Where(b => b.Id == boardId).Select(b => b.ProjectId).SingleAsync();
        var store = new DelegationCapabilityStore(db);
        DelegationCapability Capability(string name, int minutes, DateTime? revoked = null) => new()
        {
            Id = Guid.NewGuid(), Name = name, TokenHash = "hash-" + Guid.NewGuid().ToString("N"), RootsJson = "[]",
            CreatedAt = At.AddMinutes(minutes), RevokedAt = revoked,
        };
        var older = Capability("older", 0);
        var newer = Capability("newer", 5);
        var revoked = Capability("gone", 2, At);
        store.AddCapability(older);
        store.AddCapability(newer);
        store.AddCapability(revoked);
        store.AddEvent(new DelegationCapabilityEvent
        {
            Id = Guid.NewGuid(), CapabilityId = older.Id, Type = DelegationCapabilityEventType.Issued, Detail = "d", At = At,
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        (await store.IsNameTakenAsync("older", default)).ShouldBeTrue();
        (await store.IsNameTakenAsync("gone", default)).ShouldBeFalse();
        (await store.IsNameTakenAsync("absent", default)).ShouldBeFalse();
        (await store.BoardExistsAsync(boardId, default)).ShouldBeTrue();
        (await store.BoardExistsAsync(Guid.NewGuid(), default)).ShouldBeFalse();
        (await store.ProjectExistsAsync(projectId, default)).ShouldBeTrue();
        (await store.ProjectExistsAsync(Guid.NewGuid(), default)).ShouldBeFalse();
        (await store.ListAsync(default)).Select(c => c.Name).ShouldBe(["newer", "gone", "older"]);
        (await store.FindAsync(older.Id, default)).ShouldNotBeNull().Name.ShouldBe("older");
        (await store.FindAsync(Guid.NewGuid(), default)).ShouldBeNull();
        db.ChangeTracker.Entries().ShouldBeEmpty();
        (await db.DelegationCapabilityEvents.CountAsync(e => e.CapabilityId == older.Id)).ShouldBe(1);

        var tracked = (await store.FindTrackedAsync(newer.Id, default)).ShouldNotBeNull();
        db.Entry(tracked).State.ShouldBe(EntityState.Unchanged);
        (await store.FindTrackedAsync(Guid.NewGuid(), default)).ShouldBeNull();

        store.IsSaveFailure(new DbUpdateException("x")).ShouldBeTrue();
        store.IsSaveFailure(new DbUpdateConcurrencyException("x")).ShouldBeTrue();
        store.IsSaveFailure(new InvalidOperationException("x")).ShouldBeFalse();
    }
}
