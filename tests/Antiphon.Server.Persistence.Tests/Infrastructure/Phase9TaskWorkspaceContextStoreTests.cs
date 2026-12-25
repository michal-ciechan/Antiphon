using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9TaskWorkspaceContextStoreTests
{
    [Test]
    public async Task Legacy_owner_query_matches_short_and_full_refs_and_excludes_the_current_owner()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var writer = new AppDbContext(options);
        await using var reader = new AppDbContext(options);
        const string shortRef = "feat/phase9";
        const string fullRef = "refs/heads/" + shortRef;
        var now = DateTime.UnixEpoch.AddDays(1);
        var current = Phase9Rows.Task(now);
        current.RepoPath = "/repo/current";
        current.WorktreeBranch = shortRef;
        var shortOwner = Phase9Rows.Task(now);
        shortOwner.RepoPath = "/repo/short";
        shortOwner.WorktreeBranch = shortRef;
        var fullOwner = Phase9Rows.Task(now);
        fullOwner.RepoPath = "/repo/full";
        fullOwner.WorktreeBranch = fullRef;
        writer.AgentTasks.AddRange(current, shortOwner, fullOwner);
        await writer.SaveChangesAsync();

        await using var transaction = await new EfUnitOfWork(reader).BeginAsync(default);
        (await new EfRowLocks(reader).LockAsync<AgentTask>(current.Id, default)).ShouldBeTrue();
        var store = new TaskWorkspaceContextStore(reader);
        (await store.RequireTaskAsync(current.Id, default)).Id.ShouldBe(current.Id);
        (await store.ReadLegacyOwnersAsync(current.Id, fullRef, default))
            .Select(owner => owner.RepoPath).ShouldBe(new[] { shortOwner.RepoPath, fullOwner.RepoPath }, ignoreOrder: true);
    }
}
