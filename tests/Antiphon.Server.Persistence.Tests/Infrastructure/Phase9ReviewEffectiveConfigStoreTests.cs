using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// CARD-1729 Phase 9: <see cref="ReviewEffectiveConfigStore"/>, the effective configuration view's revision and subject reads,
/// against PostgreSQL. Each read is seeded with rows that pass and fail its filter; every read leaves the tracker empty.
/// </summary>
[Category("Integration")]
public sealed class Phase9ReviewEffectiveConfigStoreTests
{
    private static readonly DateTime Now = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Revisions_are_read_by_id_scope_prefix_and_hash_newest_first()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var instanceOld = Revision("instance-old", "h1", ReviewWorkflowScope.Instance, null, Now.AddMinutes(-3));
        var instanceNew = Revision("instance-new", "h2", ReviewWorkflowScope.Instance, null, Now.AddMinutes(-2));
        var repo = Revision("repo", "h3", ReviewWorkflowScope.Repository, "github|1", Now.AddMinutes(-5));
        var otherRepo = Revision("other-repo", "h4", ReviewWorkflowScope.Repository, "github|2", Now);
        var overlayOld = Revision("overlay a", "h5", null, null, Now.AddMinutes(-4));
        var overlayNew = Revision("overlay b", "h6", null, null, Now.AddMinutes(-1));
        var embedded = Revision("default", "h7", null, null, Now.AddMinutes(-6));
        db.ReviewWorkflowRevisions.AddRange(instanceOld, instanceNew, repo, otherRepo, overlayOld, overlayNew, embedded);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new ReviewEffectiveConfigStore(db);

        (await store.RunRevisionAsync(repo.Id, default)).ShouldBe(new ReviewEffectiveRunRevisionRow
        {
            Id = repo.Id, Name = "repo", Scope = ReviewWorkflowScope.Repository, GraphJson = "{}",
        });
        (await store.RunRevisionAsync(Guid.NewGuid(), default)).ShouldBeNull();
        (await store.NamedRevisionAsync(repo.Id, default)).ShouldBe(new ReviewEffectiveNamedRevisionRow
        {
            Id = repo.Id, Name = "repo", Hash = "h3", Scope = ReviewWorkflowScope.Repository, RepositoryKey = "github|1", GraphJson = "{}",
        });
        (await store.NamedRevisionAsync(Guid.NewGuid(), default)).ShouldBeNull();
        (await store.SavedRevisionAsync("github|1", default))!.Name.ShouldBe("repo");
        (await store.SavedRevisionAsync("github|9", default))!.Name.ShouldBe("instance-new");
        (await store.SavedRevisionAsync(null, default)).ShouldBe(new ReviewEffectiveSavedRevisionRow
        {
            Id = instanceNew.Id, Name = "instance-new", Hash = "h2", Scope = ReviewWorkflowScope.Instance, GraphJson = "{}",
        });
        (await store.LastGoodOverlayAsync("overlay ", default)).ShouldBe(new ReviewEffectiveGraphRow { Hash = "h6", GraphJson = "{}" });
        (await store.LastGoodOverlayAsync("none ", default)).ShouldBeNull();
        (await store.UnscopedRevisionIdAsync("h7", default)).ShouldBe(embedded.Id);
        (await store.UnscopedRevisionIdAsync("h3", default)).ShouldBeNull();
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }

    [Test]
    public async Task The_repository_key_is_the_newest_keyed_subject_of_the_repo_on_the_host()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var old = Phase9ReviewSignInStoreTests.Subject(ReviewHost.GitHub, "org/one", 1);
        old.ProviderRepositoryKey = "github|old";
        var newer = Phase9ReviewSignInStoreTests.Subject(ReviewHost.GitHub, "org/one", 2);
        newer.ProviderRepositoryKey = "github|new";
        newer.CreatedAt = old.CreatedAt.AddMinutes(1);
        var unkeyed = Phase9ReviewSignInStoreTests.Subject(ReviewHost.GitHub, "org/one", 3);
        unkeyed.CreatedAt = old.CreatedAt.AddMinutes(2);
        var local = Phase9ReviewSignInStoreTests.Subject(ReviewHost.Local, "org/one", 4);
        local.ProviderRepositoryKey = "local|one";
        local.CreatedAt = old.CreatedAt.AddMinutes(3);
        db.ReviewSubjects.AddRange(old, newer, unkeyed, local);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new ReviewEffectiveConfigStore(db);

        (await store.LatestRepositoryKeyAsync(new ReviewEffectiveSubjectRequest(ReviewHost.GitHub), "org/one", default)).ShouldBe("github|new");
        (await store.LatestRepositoryKeyAsync(new ReviewEffectiveSubjectRequest(ReviewHost.Local), "org/one", default)).ShouldBe("local|one");
        (await store.LatestRepositoryKeyAsync(new ReviewEffectiveSubjectRequest(ReviewHost.GitHub), "org/two", default)).ShouldBeNull();
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }

    private static ReviewWorkflowRevision Revision(string name, string hash, ReviewWorkflowScope? scope, string? repositoryKey, DateTime at) => new()
    {
        Id = Guid.NewGuid(), Name = name, Hash = hash, Scope = scope, RepositoryKey = repositoryKey, GraphJson = "{}", CreatedAt = at,
    };
}
