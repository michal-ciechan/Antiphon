using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

/// <summary>
/// GitHub #97: <c>ReviewViewerIdentities</c> round-trips, two casings are one row, and <c>Down</c> drops only that table.
/// <c>Down</c> is read and not executed.
/// </summary>
[Category("Integration")]
public sealed class ReviewViewerIdentitySchemaTests
{
    [Test]
    public async Task Review_viewer_identities_round_trip_and_collapse_case()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString));
        var applied = await db.Database.GetAppliedMigrationsAsync();
        applied.ShouldContain(id => id.Contains("_AddReviewViewerIdentities", StringComparison.Ordinal));

        var columns = await db.Database.SqlQueryRaw<string>("""
            SELECT table_name || ':' || column_name || ':' || data_type || ':' || is_nullable AS "Value"
            FROM information_schema.columns
            WHERE table_schema = current_schema()
              AND table_name = 'ReviewViewerIdentities'
            """).ToListAsync();
        columns.ShouldContain("ReviewViewerIdentities:Identity:character varying:NO");
        columns.ShouldContain("ReviewViewerIdentities:Host:character varying:NO");
        columns.ShouldContain("ReviewViewerIdentities:Login:character varying:NO");
        columns.ShouldContain("ReviewViewerIdentities:UpdatedAt:timestamp with time zone:NO");

        var store = new ReviewViewerIdentityStore(db);
        var now = DateTimeOffset.Parse("2026-12-10T00:00:00Z");
        store.Upsert("First.Last", "GitHub", "flast-mine", now);
        store.Upsert("first.last", "github", "flast-two", now.AddMinutes(1));
        var rows = await db.ReviewViewerIdentities.AsNoTracking().ToListAsync();
        rows.Count.ShouldBe(1);
        (rows[0].Identity, rows[0].Host, rows[0].Login).ShouldBe(("first.last", "github", "flast-two"));

        store.Delete("first.last", "github");
        (await db.ReviewViewerIdentities.CountAsync()).ShouldBe(0);

        var assembly = db.GetService<IMigrationsAssembly>();
        var id = assembly.Migrations.Keys.Single(key => key.EndsWith("_AddReviewViewerIdentities", StringComparison.Ordinal));
        var migration = assembly.CreateMigration(assembly.Migrations[id], db.Database.ProviderName!);
        var down = migration.DownOperations;
        down.Count.ShouldBe(1);
        down.Single().ShouldBeOfType<DropTableOperation>().Name.ShouldBe("ReviewViewerIdentities");
    }
}
