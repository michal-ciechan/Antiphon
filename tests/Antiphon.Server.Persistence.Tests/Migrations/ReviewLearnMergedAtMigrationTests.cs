using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

/// <summary>
/// The migration that adds when and by whom a rule change was merged fills both for the ones merged before: the time of their last change, and
/// the person their provenance names (nobody when Antiphon merged it).
/// </summary>
[Category("Integration")]
public sealed class ReviewLearnMergedAtMigrationTests
{
    [Test]
    public async Task Changes_merged_before_keep_when_and_by_whom()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString).ShareMigrationModels());
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync();
        var at = new DateTime(2026, 12, 20, 8, 0, 0, DateTimeKind.Utc);
        ReviewLearnProposal Row(string status, string? merge) => new()
        {
            Id = Guid.NewGuid(), LearnRunId = Guid.NewGuid(), Trigger = "scheduled", Status = status, Kind = "context-note", Host = ReviewHost.GitHub,
            Repo = "acme/widgets", Repos = ["acme/widgets"], LayerKind = "repo", NormalizedKey = "k", RequestedBy = "scheduler", CreatedAt = at.AddDays(-1),
            UpdatedAt = at, ProvenanceJson = merge is null ? null : System.Text.Json.JsonSerializer.Serialize(new { merge }),
        };
        var person = Row("merged", "merged after dana-k approved the `LearnProposal` gate of learn proposal 1a2b3c4d (a person was needed: auto-merge is off)");
        var antiphon = Row("merged", "merged without a person by `antiphon` under rule `learn-auto-merge`");
        var gated = Row("gated", null);
        db.ReviewLearnProposals.AddRange(person, antiphon, gated);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await migrator.MigrateAsync("20261224003911_ReviewPrVisits");
        await migrator.MigrateAsync();

        var rows = await db.ReviewLearnProposals.AsNoTracking().ToDictionaryAsync(p => p.Id, p => (p.MergedAt, p.MergedBy));
        rows[person.Id].ShouldBe((at, "dana-k"));
        rows[antiphon.Id].ShouldBe((at, null));
        rows[gated.Id].ShouldBe((null, null));
    }
}
