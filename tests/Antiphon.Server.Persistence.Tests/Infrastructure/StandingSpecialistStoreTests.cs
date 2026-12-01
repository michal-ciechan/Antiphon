using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// CARD-1729 Phase 9: the EF <see cref="StandingSpecialistStore"/> against Postgres. The provisioner tests run on the
/// in-memory fake; this pins the queries and writes the fake mirrors: an ordinal slug match, the self-owned seat, a
/// tracked row that <c>SaveAsync</c> commits, and the unique slug index the fake also enforces.
/// </summary>
[Category("Integration")]
public sealed class StandingSpecialistStoreTests
{
    [Test]
    public async Task Finds_add_and_save_round_trip_through_Postgres()
    {
        // The seat-owner query is global, so the test owns an isolated clone of the migrated template.
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        var now = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        var seat = Agent("seat-owner", now);
        seat.StandingSpecialistOwnerId = seat.Id;
        seat.StandingSpecialistRole = AgentTaskRole.Check;
        var borrowed = Agent("seat-borrower", now);
        borrowed.StandingSpecialistOwnerId = seat.Id;
        borrowed.StandingSpecialistRole = AgentTaskRole.Diagnose;

        await using (var db = new AppDbContext(options))
        {
            var store = new StandingSpecialistStore(db);
            await store.AddAsync(seat, CancellationToken.None);
            await store.AddAsync(borrowed, CancellationToken.None);
        }

        await using (var db = new AppDbContext(options))
        {
            var store = new StandingSpecialistStore(db);
            (await store.FindBySlugAsync("SEAT-OWNER", CancellationToken.None)).ShouldBeNull("slug equality is ordinal");
            var found = await store.FindBySlugAsync("seat-owner", CancellationToken.None);
            found.ShouldNotBeNull().Id.ShouldBe(seat.Id);
            (await store.FindSeatOwnerAsync(AgentTaskRole.Check, CancellationToken.None)).ShouldBeSameAs(found,
                "a find returns the context's tracked row");
            (await store.FindSeatOwnerAsync(AgentTaskRole.Diagnose, CancellationToken.None))
                .ShouldBeNull("a row that names another owner is not that role's seat");

            found.SystemPromptAppend = "contract v2";
            await store.SaveAsync(found, CancellationToken.None);
        }

        await using (var db = new AppDbContext(options))
        {
            (await db.Agents.AsNoTracking().SingleAsync(a => a.Id == seat.Id)).SystemPromptAppend.ShouldBe("contract v2");
            var store = new StandingSpecialistStore(db);
            await Should.ThrowAsync<DbUpdateException>(() =>
                store.AddAsync(Agent("seat-owner", now), CancellationToken.None));
        }
    }

    private static Agent Agent(string slug, DateTime now) => new()
    {
        Id = Guid.NewGuid(),
        Name = slug,
        Slug = slug,
        WorkingDirectory = Path.GetTempPath(),
        Details = "CARD-1729 Phase 9",
        Status = AgentStatus.Idle,
        ModelLevel = AgentModelLevel.Low,
        AlwaysOn = true,
        CreatedAt = now,
        UpdatedAt = now,
    };
}
