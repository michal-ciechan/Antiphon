using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9BootPromptDeliveryHistoryStoreTests
{
    [Test]
    public async Task History_reads_the_prefix_from_the_queue_time_and_a_local_removal_drops_an_added_entry_and_deletes_a_loaded_one()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var queuedAt = new DateTime(2026, 12, 7, 15, 0, 0, DateTimeKind.Utc);
        var prefix = $"boot-prompt queue={Guid.NewGuid():D} ";
        AuditRecord Audit(DateTime at, string summary, AuditEventType type = AuditEventType.BootPromptDelivery) => new()
        {
            Id = Guid.NewGuid(), EventType = type, CreatedAt = at, Summary = summary,
        };
        var store = new BootPromptDeliveryHistoryStore(db);
        store.AddAudit(Audit(queuedAt.AddMinutes(2), prefix + "second"));
        store.AddAudit(Audit(queuedAt, prefix + "first"));
        store.AddAudit(Audit(queuedAt.AddMinutes(-1), prefix + "before the queue"));
        store.AddAudit(Audit(queuedAt, "boot-prompt queue=other first"));
        store.AddAudit(Audit(queuedAt, prefix + "other type", AuditEventType.StageStarted));
        await new EfUnitOfWork(db).SaveAsync(default);
        db.ChangeTracker.Clear();

        var history = await store.ListHistoryAsync(prefix, queuedAt, default);
        history.Select(h => (h.CreatedAt, h.Summary)).ShouldBe([(queuedAt, prefix + "first"), (queuedAt.AddMinutes(2), prefix + "second")]);
        db.ChangeTracker.Entries().ShouldBeEmpty();

        var written = await db.AuditRecords.SingleAsync(a => a.Summary == prefix + "first");
        store.AddAudit(Audit(queuedAt.AddMinutes(3), prefix + "unwritten attempt"));
        store.RemoveLocalAudit(prefix + "unwritten");
        store.RemoveLocalAudit(prefix + "first");
        db.Entry(written).State.ShouldBe(EntityState.Deleted);
        db.ChangeTracker.Entries<AuditRecord>().Count(e => e.State == EntityState.Added).ShouldBe(0);
    }
}
