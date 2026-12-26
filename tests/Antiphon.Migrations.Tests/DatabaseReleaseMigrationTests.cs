using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Migrations.Tests;

[Category("Integration")]
[MigrationTarget("20261226111427_AddDatabaseReleaseStamp")]
public sealed class DatabaseReleaseMigrationTests
{
    [Test]
    public async Task Migration_provides_storage_without_claiming_a_release_has_started(CancellationToken ct)
    {
        await using var schema = await MigrationDatabase.CloneTipAsync();
        await using var db = MigrationDatabase.Open(schema.ConnectionString);
        (await db.Database.SqlQueryRaw<bool>("""
            SELECT to_regclass('"DatabaseReleaseStamps"') IS NOT NULL AS "Value"
            """).SingleAsync(ct)).ShouldBeTrue();
        (await db.Database.SqlQueryRaw<int>("""
            SELECT count(*)::integer AS "Value" FROM "DatabaseReleaseStamps"
            """).SingleAsync(ct)).ShouldBe(0);
    }
}
