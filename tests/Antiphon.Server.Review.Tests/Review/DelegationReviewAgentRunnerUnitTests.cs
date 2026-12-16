using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// <see cref="DelegationReviewAgentRunner.ResolveProjectAsync"/> over an in-memory
/// <see cref="IDelegationReviewAgentRunnerStore"/> (CARD-1729 Phase 9): a <c>Review:Agents:Repos</c> row naming a project
/// id reads that project alone, and without one the live projects are matched by repository URL.
/// Phase9DelegationReviewAgentRunnerStoreTests covers the queries.
/// </summary>
[Category("Unit")]
public sealed class DelegationReviewAgentRunnerUnitTests
{
    [Test]
    public async Task A_configured_project_id_is_read_by_id_and_a_missing_one_is_refused()
    {
        var project = Project("mapped", "https://github.com/org/other.git");
        var store = new FakeStore([project]);
        var settings = new ReviewAgentSettings();
        settings.Repos.Add(new ReviewAgentRepo { Repo = "org/repo", ProjectId = project.Id });

        var (found, path) = await Runner(store).ResolveProjectAsync(Request("org/repo"), settings, default);

        found.ShouldBe(project);
        path.ShouldBe(project.LocalRepositoryPath);
        store.Calls.ShouldBe([$"find {project.Id}"]);
        settings.Repos[0].ProjectId = Guid.NewGuid();
        await Should.ThrowAsync<ReviewAgentRunnerException>(() => Runner(store).ResolveProjectAsync(Request("org/repo"), settings, default));
    }

    [Test]
    public async Task Without_a_row_the_live_project_whose_url_names_the_repo_is_chosen()
    {
        var other = Project("other", "https://github.com/org/other.git");
        var match = Project("match", "git@github.com:org/repo.git");
        var store = new FakeStore([other, match]);

        var (found, _) = await Runner(store).ResolveProjectAsync(Request("org/repo"), new ReviewAgentSettings(), default);

        found.ShouldBe(match);
        store.Calls.ShouldBe(["live"]);
    }

    private static DelegationReviewAgentRunner Runner(IDelegationReviewAgentRunnerStore store) =>
        new(store, null!, Options.Create(new ReviewAgentSettings()), TimeProvider.System, NullLogger<DelegationReviewAgentRunner>.Instance);

    private static ReviewAgentRequest Request(string repo) =>
        new(Guid.NewGuid(), 1, 1, "g1", "pack", "hash", [], repo, 1, new string('a', 40), 1);

    private static Project Project(string name, string url) => new()
    {
        Id = Guid.NewGuid(), Name = name, GitRepositoryUrl = url, LocalRepositoryPath = @"C:\src\" + name,
    };

    private sealed class FakeStore(List<Project> projects) : IDelegationReviewAgentRunnerStore
    {
        public List<string> Calls { get; } = [];

        public Task<Project?> FindProjectAsync(Guid id, CancellationToken ct)
        {
            Calls.Add($"find {id}");
            return Task.FromResult(projects.SingleOrDefault(p => p.Id == id));
        }

        public Task<List<Project>> ListLiveProjectsAsync(CancellationToken ct)
        {
            Calls.Add("live");
            return Task.FromResult(projects.ToList());
        }
    }
}
