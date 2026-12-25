using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9WorktreeHealthStoreTests
{
    [Test]
    public async Task Open_finding_is_tracked_staged_adds_are_not_found_and_one_save_commits_both()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        var start = new DateTime(2026, 9, 3, 12, 0, 0, DateTimeKind.Utc);
        var open = Finding("feat/card-task-aaaaaaaa", WorktreeHealthShape.RegisteredNoTask, start.AddMinutes(2));
        var cleared = Finding("feat/card-task-aaaaaaaa", WorktreeHealthShape.RegisteredNoTask, start);
        cleared.ClearedAt = start.AddMinutes(1);
        var older = Finding("feat/card-task-bbbbbbbb", WorktreeHealthShape.LockedMissing, start.AddMinutes(1));
        await using (var seed = new AppDbContext(options))
        {
            seed.WorktreeHealthFindings.AddRange(open, cleared, older);
            await seed.SaveChangesAsync();
        }

        await using var db = new AppDbContext(options);
        var store = new WorktreeHealthStore(db);
        var tracked = (await store.FindOpenAsync(@"C:\repo", "feat/card-task-aaaaaaaa", WorktreeHealthShape.RegisteredNoTask, default))
            .ShouldNotBeNull();
        tracked.Id.ShouldBe(open.Id, "the cleared row with the same key is not the open finding");
        var staged = Finding("feat/card-task-cccccccc", WorktreeHealthShape.DanglingBranchNoTask, start.AddMinutes(3));
        store.Add(staged);
        (await store.FindOpenAsync(@"C:\repo", staged.Branch, staged.Shape, default))
            .ShouldBeNull("FindOpenAsync reads stored rows, not staged ones");
        (await store.LoadUnclearedAsync(default)).ShouldContain(tracked, "the identity map returns the same instance");

        tracked.LastSeenAt = start.AddMinutes(10);
        await new EfUnitOfWork(db).SaveAsync(default);

        await using var verify = new AppDbContext(options);
        var live = await new WorktreeHealthStore(verify).LoadLiveAsync(default);
        live.Select(f => f.Id).ShouldBe([older.Id, open.Id, staged.Id], "uncleared only, oldest first");
        live.Single(f => f.Id == open.Id).LastSeenAt.ShouldBe(start.AddMinutes(10));
        verify.ChangeTracker.Entries().ShouldBeEmpty("LoadLiveAsync does not track");
    }

    private static WorktreeHealthFinding Finding(string branch, WorktreeHealthShape shape, DateTime firstSeen) => new()
    {
        Id = Guid.NewGuid(),
        RepoPath = @"C:\repo",
        Branch = branch,
        Path = @"C:\trees\" + branch.Replace('/', '-'),
        Shape = shape,
        Detail = "fixture",
        FirstSeenAt = firstSeen,
        LastSeenAt = firstSeen,
    };
}
