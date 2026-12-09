using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// CARD-1729 Phase 9: <see cref="ReviewFinalPromptStore"/>, the final-prompt view's pack and change-request reads, against PostgreSQL.
/// The change requests are filtered by run when one is named, else by repo, newest first; every read leaves the tracker empty.
/// </summary>
[Category("Integration")]
public sealed class Phase9ReviewFinalPromptStoreTests
{
    private static readonly DateTime Now = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Packs_are_read_by_run_and_change_requests_by_run_or_repo_newest_first()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var run = Run(db, 1);
        var other = Run(db, 2);
        db.ReviewContextPacks.AddRange(Pack(run, "a"), Pack(run, "b"), Pack(other, "a"));
        db.ReviewPromptChangeRequests.AddRange(
            Change(run.Id, "org/one", "old", Now.AddMinutes(-2)),
            Change(run.Id, "org/one", "new", Now.AddMinutes(-1)),
            Change(null, "org/one", "preview", Now),
            Change(other.Id, "org/two", "other", Now));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new ReviewFinalPromptStore(db);

        (await store.ContextPacksAsync(run.Id, default)).Select(p => p.GroupKey).Order().ShouldBe(["a", "b"]);
        (await store.ContextPacksAsync(Guid.NewGuid(), default)).ShouldBeEmpty();
        (await store.ChangeRequestsAsync(run.Id, "org/two", default)).Select(r => r.Request).ShouldBe(["new", "old"]);
        (await store.ChangeRequestsAsync(null, "org/one", default)).Select(r => r.Request).ShouldBe(["preview", "new", "old"]);
        (await store.ChangeRequestsAsync(null, "org/none", default)).ShouldBeEmpty();
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }

    [Test]
    public async Task At_most_fifty_change_requests_are_read()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        db.ReviewPromptChangeRequests.AddRange(Enumerable.Range(0, 51).Select(i => Change(null, "org/many", $"r{i}", Now.AddMinutes(i))));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var read = await new ReviewFinalPromptStore(db).ChangeRequestsAsync(null, "org/many", default);

        read.Count.ShouldBe(50);
        (read[0].Request, read[^1].Request).ShouldBe(("r50", "r1"));
    }

    internal static ReviewRun Run(AppDbContext db, int pr)
    {
        var subject = Phase9ReviewSignInStoreTests.Subject(ReviewHost.GitHub, "org/one", pr);
        var run = new ReviewRun
        {
            Id = Guid.NewGuid(), SubjectId = subject.Id, Subject = subject, Status = ReviewRunStatus.Closed, Stage = ReviewStage.Done,
            StartedAt = Now, UpdatedAt = Now, GitHubPrNumber = pr,
        };
        db.ReviewRuns.Add(run);
        return run;
    }

    private static ReviewContextPack Pack(ReviewRun run, string group) => new()
    {
        Id = Guid.NewGuid(), RunId = run.Id, Iteration = 1, GroupKey = group, Hash = "h", PrefixHash = "p", Content = "c", CreatedAt = Now,
    };

    internal static ReviewPromptChangeRequest Change(Guid? runId, string repo, string request, DateTime at) => new()
    {
        Id = Guid.NewGuid(), RunId = runId, Host = ReviewHost.GitHub, Repo = repo, Target = "reviewer-brief", Request = request,
        RequestedBy = "octocat", Status = "proposed", CreatedAt = at, UpdatedAt = at,
    };
}
