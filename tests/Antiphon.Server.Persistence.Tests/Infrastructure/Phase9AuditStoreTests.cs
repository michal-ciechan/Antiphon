using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9AuditStoreTests
{
    [Test]
    public async Task Batch_archives_only_the_oldest_eligible_content_and_preserves_cost()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var store = new AuditStore(db);
        var cutoff = DateTime.UtcNow.Date;
        var oldest = Add(cutoff.AddDays(-2));
        var next = Add(cutoff.AddDays(-1));
        var boundary = Add(cutoff);
        await new EfUnitOfWork(db).SaveAsync(default);

        (await store.ArchiveFullContentBatchAsync(cutoff, 1, default)).ShouldBe(1);
        var rows = await db.AuditRecords.AsNoTracking().ToDictionaryAsync(row => row.Id);
        rows[oldest].FullContent.ShouldBeNull();
        rows[next].FullContent.ShouldBe("{}");
        rows[boundary].FullContent.ShouldBe("{}");
        rows[oldest].CostUsd.ShouldBe(1.25m);

        Guid Add(DateTime created)
        {
            var id = Guid.NewGuid();
            store.Add(new AuditRecord
            {
                Id = id, EventType = AuditEventType.LlmCall, Summary = "archive fixture",
                CreatedAt = created, CostUsd = 1.25m, FullContent = "{}",
            });
            return id;
        }
    }
}
