using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9ApiKeyStoreTests
{
    [Test]
    public async Task Refused_global_duplicate_keeps_the_database_error_and_rolls_back_its_audit()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var writer = new AppDbContext(options);
        await using var observer = new AppDbContext(options);
        var store = new ApiKeyStore(writer);
        var name = "shared-key";
        var first = MakeKey();
        var firstAudit = MakeAudit();
        store.Add(first);
        store.AddAudit(firstAudit);
        (await store.SavePutAsync(default)).ShouldBeNull();

        var duplicate = MakeKey();
        var refusedAudit = MakeAudit();
        store.Add(duplicate);
        store.AddAudit(refusedAudit);
        var failure = (await store.SavePutAsync(default)).ShouldBeOfType<DbUpdateException>();
        failure.InnerException.ShouldBeOfType<PostgresException>().SqlState.ShouldBe(PostgresErrorCodes.UniqueViolation);

        var readStore = new ApiKeyStore(observer);
        (await readStore.ListScopeAsync(null, default)).ShouldHaveSingleItem().Id.ShouldBe(first.Id);
        (await observer.AuditRecords.AnyAsync(a => a.Id == firstAudit.Id)).ShouldBeTrue();
        (await observer.AuditRecords.AnyAsync(a => a.Id == refusedAudit.Id)).ShouldBeFalse();

        ApiKey MakeKey() => new()
        {
            Id = Guid.NewGuid(), Name = name, Ciphertext = "fixture-ciphertext",
            ProtectionVersion = "v1", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };

        AuditRecord MakeAudit() => new() { Id = Guid.NewGuid(), Summary = name, CreatedAt = DateTime.UtcNow };
    }
}
