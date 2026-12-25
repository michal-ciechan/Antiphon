using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9ProviderEndpointSettingsStoreTests
{
    [Test]
    public async Task The_key_read_matches_global_and_own_project_keys_by_exact_name()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var (boardId, _) = await Phase9Rows.BoardWithCardAsync(db, "CARD-0001");
        var projectId = await db.Boards.Where(b => b.Id == boardId).Select(b => b.ProjectId).SingleAsync();
        var (otherBoard, _) = await Phase9Rows.BoardWithCardAsync(db, "CARD-0002");
        var otherProject = await db.Boards.Where(b => b.Id == otherBoard).Select(b => b.ProjectId).SingleAsync();
        db.ApiKeys.AddRange(Key("GLOBAL_KEY", null), Key("OWN_KEY", projectId), Key("OTHER_KEY", otherProject),
            Key("own_key", null));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new ProviderEndpointSettingsStore(db);

        (await store.ReadPresentKeyNamesAsync(["GLOBAL_KEY", "OWN_KEY", "OTHER_KEY", "ABSENT"], projectId, default)).Order()
            .ShouldBe(["GLOBAL_KEY", "OWN_KEY"]);
        (await store.ReadPresentKeyNamesAsync(["GLOBAL_KEY", "OWN_KEY"], null, default)).ShouldBe(["GLOBAL_KEY"],
            "without a project only global keys count");
        (await store.ReadPresentKeyNamesAsync(["OWN_KEY"], otherProject, default)).ShouldBeEmpty("names are case-sensitive");
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }

    private static ApiKey Key(string name, Guid? projectId) => new()
    {
        Id = Guid.NewGuid(), Name = name, ProjectId = projectId, Ciphertext = "x", ProtectionVersion = "v1",
        CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
    };
}
