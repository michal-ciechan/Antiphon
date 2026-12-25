using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

[Category("Integration")]
public sealed class ReviewRunTemplateSnapshotSchemaTests
{
    [Test]
    public async Task Migrated_review_run_column_round_trips_through_app_db_context()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString));
        (await db.Database.GetAppliedMigrationsAsync()).ShouldContain("20261203211612_AddReviewRunTemplateSnapshot");
        var type = await db.Database.SqlQueryRaw<string>("""
            SELECT data_type AS "Value" FROM information_schema.columns
            WHERE table_schema = current_schema() AND table_name = 'ReviewRuns' AND column_name = 'TemplateSnapshotJson'
            """).SingleAsync();
        type.ShouldBe("text");

        var id = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var run = new ReviewRun
        {
            Id = id, Subject = new ReviewSubject { Id = Guid.NewGuid(), CreatedAt = now },
            StartedAt = now, UpdatedAt = now,
        };
        db.ReviewRuns.Add(run);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        (await db.ReviewRuns.SingleAsync(row => row.Id == id)).TemplateSnapshotJson.ShouldBeNull();

        const string snapshot = """{"templates":{"verify":{"text":"{{run.round}}","source":"repo"}}}""";
        await db.ReviewRuns.Where(row => row.Id == id)
            .ExecuteUpdateAsync(write => write.SetProperty(row => row.TemplateSnapshotJson, snapshot));
        db.ChangeTracker.Clear();
        (await db.ReviewRuns.SingleAsync(row => row.Id == id)).TemplateSnapshotJson.ShouldBe(snapshot);
    }
}
