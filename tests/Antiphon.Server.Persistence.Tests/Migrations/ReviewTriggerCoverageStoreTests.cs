using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

[Category("Integration")]
public sealed class ReviewTriggerCoverageStoreTests
{
    [Test]
    public async Task Migration_round_trips_notes_groups_fallback_outcomes_and_prunes_old_notes()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString).ShareMigrationModels());
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261203214057_TrackReviewHostThreadResolution");
        await migrator.MigrateAsync();
        (await db.Database.GetAppliedMigrationsAsync()).ShouldContain(id => id.EndsWith("_AddReviewTriggerCoverageNotes"));

        var end = new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
        var older = end.AddDays(-31);
        var store = new ReviewTriggerCoverageStore(db);
        var note = new ReviewTriggerCoverageNote(Guid.NewGuid(), end, "fallback_poll", "pull_request", "future",
            "acme/widgets", 42, "unknown action", "delivery-42", JsonSerializer.SerializeToElement(new { changed = true }));
        await store.AddAsync(note, default);
        await store.AddAsync(note with { Id = Guid.NewGuid(), CreatedAt = end.AddMinutes(-1), Pr = 43, DeliveryId = "delivery-43",
            Details = JsonSerializer.SerializeToElement(new { changed = false }) }, default);
        await store.AddAsync(note with { Id = Guid.NewGuid(), CreatedAt = older, Kind = "unrecognised" }, default);
        db.ChangeTracker.Clear();

        var loaded = await db.ReviewTriggerCoverageNotes.SingleAsync(row => row.Id == note.Id);
        (loaded.CreatedAt, loaded.Kind, loaded.Repo, loaded.Pr, loaded.DeliveryId)
            .ShouldBe((note.CreatedAt, note.Kind, note.Repo, note.Pr, note.DeliveryId));
        using (var details = JsonDocument.Parse(loaded.Details))
            details.RootElement.GetProperty("changed").GetBoolean().ShouldBeTrue();
        var report = (await store.ReportAsync(older, "fallback_poll", default)).ShouldHaveSingleItem();
        (report.Count, report.FirstSeen, report.LastSeen, report.FallbackChangedShare)
            .ShouldBe((2, end.AddMinutes(-1), end, (double?)0.5));
        report.Samples.ShouldBe([new("delivery-42", 42), new("delivery-43", 43)]);
        (await store.PruneBatchAsync(end.AddDays(-30), default)).ShouldBe(1);
        (await store.ReportAsync(older, "unrecognised", default)).ShouldBeEmpty();
    }
}
