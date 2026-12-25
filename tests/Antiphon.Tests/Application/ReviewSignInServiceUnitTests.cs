using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="ReviewSignInService"/> over an in-memory <see cref="IReviewSignInStore"/> (CARD-1729 Phase 9): an
/// allowed login is decided without reading the reviewed repositories, and anyone else is checked against the
/// repositories the store reports (trimmed, deduplicated case-insensitively, malformed names dropped) and granted
/// the ones where the code host proves the permission. Phase9ReviewSignInStoreTests covers the query.
/// </summary>
[Category("Unit")]
public sealed class ReviewSignInServiceUnitTests
{
    private static readonly Uri Issuer = new("https://github.com/");

    [Test]
    public async Task An_allowed_login_is_decided_without_reading_the_reviewed_repositories()
    {
        var store = new FakeStore([]);
        var settings = new ReviewSettings();
        settings.Auth.AllowedLogins.Add("@octo");

        var decision = await Service(store, settings, new FakeAccess([])).DecideAsync(User("octo"), default);

        decision.ShouldBe(new ReviewSignInDecision(true, true, []));
        store.Reads.ShouldBe(0);
    }

    [Test]
    public async Task Another_login_is_granted_the_reviewed_repositories_the_code_host_proves()
    {
        var store = new FakeStore([" org/one ", "ORG/ONE", "org/two", "malformed", "org/"]);
        var access = new FakeAccess(new Dictionary<string, string> { ["org/one"] = "write", ["org/two"] = "read" });

        var decision = await Service(store, new ReviewSettings(), access).DecideAsync(User("someone"), default);

        var one = Identity(1).Key;
        decision.ShouldBe(new ReviewSignInDecision(true, false, [one], [one]), new DecisionComparer());
        access.Checked.ShouldBe(["org/one", "org/two"]);
        store.Reads.ShouldBe(1);
    }

    private static ReviewSignInService Service(FakeStore store, ReviewSettings settings, FakeAccess access) => new(
        Options.Create(settings), Options.Create(new ReviewPollingSettings()), Options.Create(new ReviewAgentSettings()),
        Options.Create(new ReviewCodeHostSettings()), store, access, NullLogger<ReviewSignInService>.Instance);

    private static GitHubSignInUser User(string login) => new(7, login, null, Issuer);

    private static CodeHostRepositoryIdentity Identity(long id) => new(Issuer, id);

    private sealed class DecisionComparer : IEqualityComparer<ReviewSignInDecision>
    {
        public bool Equals(ReviewSignInDecision? x, ReviewSignInDecision? y) =>
            x is not null && y is not null && x.Allowed == y.Allowed && x.AllRepos == y.AllRepos
            && x.RepositoryKeys.SequenceEqual(y.RepositoryKeys)
            && (x.WritableRepositoryKeys ?? []).SequenceEqual(y.WritableRepositoryKeys ?? []);

        public int GetHashCode(ReviewSignInDecision obj) => obj.Allowed.GetHashCode();
    }

    private sealed class FakeStore(List<string> repos) : IReviewSignInStore
    {
        public int Reads { get; private set; }

        public Task<List<string>> ListReviewedGitHubReposAsync(CancellationToken ct)
        {
            Reads++;
            return Task.FromResult(repos.ToList());
        }
    }

    private sealed class FakeAccess(Dictionary<string, string> permissions) : IReviewRepoAccess
    {
        public List<string> Checked { get; } = [];

        public Task<ReviewRepositoryPermission?> GetPermissionAsync(string repo, GitHubSignInUser user, CancellationToken ct)
        {
            Checked.Add(repo);
            return Task.FromResult(permissions.TryGetValue(repo, out var permission)
                ? new ReviewRepositoryPermission(Identity(repo == "org/one" ? 1 : 2), permission)
                : null);
        }
    }
}
