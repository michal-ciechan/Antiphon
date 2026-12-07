using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>CARD-1729 Phase 9: <see cref="ReviewIntakeResolutionStore"/>, the "New review" reads, against PostgreSQL.</summary>
[Category("Integration")]
public sealed class Phase9ReviewIntakeResolutionStoreTests
{
    private static readonly DateTime Now = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Recent_runs_known_repos_and_the_run_of_a_change_are_read_untracked()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var older = Run(Phase9ReviewSignInStoreTests.Subject(ReviewHost.GitHub, "Org/Repo_X", 5), Now.AddHours(-2));
        var newer = Run(Phase9ReviewSignInStoreTests.Subject(ReviewHost.GitHub, "org/repo_x", 5), Now.AddHours(-1));
        var lookalike = Run(Phase9ReviewSignInStoreTests.Subject(ReviewHost.GitHub, "org/repoAx", 5), Now);
        var local = Run(Phase9ReviewSignInStoreTests.Subject(ReviewHost.Local, "C:/src/repo", null), Now.AddHours(-3));
        db.ReviewRuns.AddRange(older, newer, lookalike, local);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new ReviewIntakeResolutionStore(db);

        (await store.RecentRunsAsync(2, default)).Select(r => r.Repo).ShouldBe(["org/repoAx", "org/repo_x"]);
        (await store.KnownReposAsync(default)).ShouldBe(["Org/Repo_X", "org/repoAx", "org/repo_x"], ignoreOrder: true);
        (await store.FindRunAsync(new ReviewIntakeChange(ReviewHost.GitHub, "org/repo_x", 5, null), @"org/repo\_x", default)).ShouldBe(newer.Id);
        (await store.FindRunAsync(new ReviewIntakeChange(ReviewHost.GitHub, "org/repo_x", 6, null), @"org/repo\_x", default)).ShouldBeNull();
        (await store.FindRunAsync(new ReviewIntakeChange(ReviewHost.Local, "C:/src/repo", null, new string('b', 40)), "C:/src/repo", default))
            .ShouldBe(local.Id);
        (await store.FindRunAsync(new ReviewIntakeChange(ReviewHost.Local, "C:/src/repo", null, null), "C:/src/repo", default)).ShouldBeNull();
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }

    private static ReviewRun Run(ReviewSubject subject, DateTime updatedAt) => new()
    {
        Id = Guid.NewGuid(), SubjectId = subject.Id, Subject = subject, Status = ReviewRunStatus.Running, Stage = ReviewStage.Review,
        StartedAt = updatedAt, UpdatedAt = updatedAt,
    };
}
