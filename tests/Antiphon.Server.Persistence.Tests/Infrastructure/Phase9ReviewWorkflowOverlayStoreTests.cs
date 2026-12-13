using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// CARD-1729 Phase 9: <see cref="ReviewWorkflowOverlayStore"/>, the overlay re-merge ledger's revision and pin rows, against PostgreSQL.
/// </summary>
[Category("Integration")]
public sealed class Phase9ReviewWorkflowOverlayStoreTests
{
    private static readonly DateTime At = new(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Unscoped_revisions_are_read_by_name_and_hash_and_a_duplicate_hash_is_forgotten()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var store = new ReviewWorkflowOverlayStore(db);
        var stored = Revision("pr-review", "h1", null);
        db.ReviewWorkflowRevisions.AddRange(stored, Revision("pr-review", "h2", ReviewWorkflowScope.Instance), Revision("other", "h3", null));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        (await store.UnscopedRevisionsNamedAsync("pr-review", default)).Select(r => (r.Name, r.Hash)).ShouldBe([("pr-review", "h1")]);
        (await store.UnscopedGraphJsonAsync("h1", default)).ShouldBe("""{"a": 1}""");
        (await store.UnscopedGraphJsonAsync("h2", default)).ShouldBeNull("a scoped revision is not the embedded default");
        (await store.UnscopedRevisionIdAsync("h1", default)).ShouldBe(stored.Id);
        (await store.UnscopedRevisionIdAsync("h2", default)).ShouldBeNull();
        db.ChangeTracker.Entries().ShouldBeEmpty();

        var duplicate = Revision("pr-review", "h1", null);
        await store.AddRevisionOrForgetAsync(duplicate, default);
        db.Entry(duplicate).State.ShouldBe(EntityState.Detached);
        var fresh = Revision("pr-review", "h4", null);
        await store.AddRevisionOrForgetAsync(fresh, default);
        (await store.UnscopedRevisionIdAsync("h4", default)).ShouldBe(fresh.Id);
    }

    [Test]
    public async Task Overlay_pins_are_read_newest_first_tracked_and_an_accepted_pin_writes_its_outbox_event()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var store = new ReviewWorkflowOverlayStore(db);
        var older = Pin(IReviewWorkflowOverlayStore.Pending, "t1", At);
        var newer = Pin(IReviewWorkflowOverlayStore.Pending, "t2", At.AddMinutes(1));
        var foreign = Pin(IReviewWorkflowOverlayStore.Pending, "t1", At.AddMinutes(2));
        foreign.SourceName = "prompts-a";
        db.ReviewSourcePinEvents.AddRange(older, newer, foreign);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        (await store.NewestPendingAsync(default))!.Id.ShouldBe(newer.Id);
        (await store.PendingForToShaAsync("t1", default))!.Id.ShouldBe(older.Id);
        (await store.PendingForToShaAsync("t9", default)).ShouldBeNull();
        var found = await store.FindPinAsync("c", "f", "t2", default);
        found!.Id.ShouldBe(newer.Id);
        db.Entry(found).State.ShouldBe(EntityState.Unchanged);

        var accepted = Pin("Accepted", "t2", At.AddMinutes(3));
        store.RemovePin(found);
        store.AddPin(accepted);
        store.EnqueuePinMoved(accepted);
        await new EfUnitOfWork(db).SaveAsync(default);
        db.ChangeTracker.Clear();

        (await db.ReviewSourcePinEvents.AnyAsync(p => p.Id == newer.Id)).ShouldBeFalse();
        (await db.ReviewSourcePinEvents.AnyAsync(p => p.Id == accepted.Id)).ShouldBeTrue();
        var outbox = await db.ReviewOutboxEvents.SingleAsync();
        outbox.Type.ShouldBe("review.source.pin_moved");
        outbox.PartitionKey.ShouldBe("review:source:" + IReviewWorkflowOverlayStore.SourceName);
    }

    private static ReviewWorkflowRevision Revision(string name, string hash, ReviewWorkflowScope? scope) => new()
    {
        Id = Guid.NewGuid(), Name = name, Hash = hash, GraphJson = """{"a": 1}""", Scope = scope, CreatedAt = At,
        RepositoryKey = scope == ReviewWorkflowScope.Repository ? "github|1" : null,
    };

    private static ReviewSourcePinEvent Pin(string action, string toSha, DateTime at) => new()
    {
        Id = Guid.NewGuid(), SourceName = IReviewWorkflowOverlayStore.SourceName, Action = action, ConfigSha = "c", FromSha = "f", ToSha = toSha,
        Actor = "a", At = at,
    };
}
