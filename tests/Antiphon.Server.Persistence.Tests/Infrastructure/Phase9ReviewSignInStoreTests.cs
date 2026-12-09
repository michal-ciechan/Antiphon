using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9ReviewSignInStoreTests
{
    private static readonly DateTime Now = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Reviewed_repositories_are_the_distinct_github_subject_repos_untracked()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        db.ReviewSubjects.AddRange(
            Subject(ReviewHost.GitHub, "org/one", 1), Subject(ReviewHost.GitHub, "org/one", 2),
            Subject(ReviewHost.GitHub, "org/two", 3), Subject(ReviewHost.Local, "local/repo", null));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        (await new ReviewSignInStore(db).ListReviewedGitHubReposAsync(default)).Order().ShouldBe(["org/one", "org/two"]);
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }

    internal static ReviewSubject Subject(ReviewHost host, string repo, int? number) => new()
    {
        Id = Guid.NewGuid(), Host = host, Repo = repo, PrNumber = number, Title = "t", AuthorLogin = "octocat",
        OpenedByLogin = "octocat", BaseRef = "main", HeadRef = "feat", BaseSha = new string('a', 40),
        HeadSha = new string('b', 40), CreatedAt = Now,
    };
}
