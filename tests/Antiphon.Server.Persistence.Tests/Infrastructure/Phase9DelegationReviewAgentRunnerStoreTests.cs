using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>CARD-1729 Phase 9: <see cref="DelegationReviewAgentRunnerStore"/>, the reviewer runner's project reads, against PostgreSQL.</summary>
[Category("Integration")]
public sealed class Phase9DelegationReviewAgentRunnerStoreTests
{
    [Test]
    public async Task A_project_is_found_by_id_and_the_live_list_leaves_archived_projects_out()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var live = Project("live", null);
        var archived = Project("archived", DateTime.UtcNow);
        db.Projects.AddRange(live, archived);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new DelegationReviewAgentRunnerStore(db);

        (await store.FindProjectAsync(archived.Id, default))!.Name.ShouldBe("archived");
        (await store.FindProjectAsync(Guid.NewGuid(), default)).ShouldBeNull();
        (await store.ListLiveProjectsAsync(default)).Select(p => p.Name).ShouldBe(["live"]);
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }

    private static Project Project(string name, DateTime? archivedAt) => new()
    {
        Id = Guid.NewGuid(), Name = name, GitRepositoryUrl = "https://example.test/" + name + ".git", ArchivedAt = archivedAt,
        CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
    };
}
