using System.Text.Json;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

/// <summary>
/// GitHub #174: after the migration the run's layer bundle stamp (<c>ReviewRuns.ConfigBundles</c>, jsonb, nullable) exists, a run
/// without one reads null, and a stamp written through the context reads back as the same JSON.
/// </summary>
[Category("Integration")]
public sealed class ReviewRunConfigBundlesSchemaTests
{
    [Test]
    public async Task Migrated_config_bundles_column_round_trips_through_app_db_context()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString));
        (await db.Database.GetAppliedMigrationsAsync()).ShouldContain("20261207020000_AddReviewRunConfigBundles");
        var column = await db.Database.SqlQueryRaw<string>("""
            SELECT data_type || ':' || is_nullable AS "Value" FROM information_schema.columns
            WHERE table_schema = current_schema() AND table_name = 'ReviewRuns' AND column_name = 'ConfigBundles'
            """).SingleAsync();
        column.ShouldBe("jsonb:YES");

        var now = DateTime.UtcNow;
        var plain = new ReviewRun { Id = Guid.NewGuid(), Subject = new ReviewSubject { Id = Guid.NewGuid(), CreatedAt = now }, StartedAt = now, UpdatedAt = now };
        const string stamp = """{"bundles":[{"kind":"team","name":"acme/payments","host":"GitHub","repo":"acme/review-config","path":"teams/payments","sha":"1111111111111111111111111111111111111111","pinned":true,"hash":"ab","files":3}],"team":"acme/payments","facets":[],"problems":[],"hash":"cd"}""";
        var stamped = new ReviewRun
        {
            Id = Guid.NewGuid(), Subject = new ReviewSubject { Id = Guid.NewGuid(), CreatedAt = now }, StartedAt = now, UpdatedAt = now,
            ConfigBundles = stamp,
        };
        db.ReviewRuns.AddRange(plain, stamped);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        (await db.ReviewRuns.SingleAsync(r => r.Id == plain.Id)).ConfigBundles.ShouldBeNull();
        var read = (await db.ReviewRuns.SingleAsync(r => r.Id == stamped.Id)).ConfigBundles.ShouldNotBeNull();
        JsonDocument.Parse(read).RootElement.GetProperty("bundles")[0].GetProperty("sha").GetString()
            .ShouldBe("1111111111111111111111111111111111111111");
        JsonDocument.Parse(read).RootElement.GetProperty("team").GetString().ShouldBe("acme/payments");
    }
}
