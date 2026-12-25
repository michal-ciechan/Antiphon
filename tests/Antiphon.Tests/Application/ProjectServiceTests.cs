using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>CARD-0032 S2 — git URL is optional when a local path is given.</summary>
[Category("Unit")]
public class ProjectServiceTests
{
    [Test]
    public async Task git_url_is_optional_when_local_repository_path_is_set()
    {
        var (service, store) = CreateService();
        var created = await service.CreateAsync(
            new CreateProjectRequest(
                $"Local {Guid.NewGuid():N}",
                GitRepositoryUrl: "",
                ConstitutionPath: null,
                GitHubIntegrationEnabled: false,
                NotificationsEnabled: false,
                LocalRepositoryPath: @"D:\src\local-only",
                BaseBranch: "master"),
            CancellationToken.None);

        store.Projects.Single().Id.ShouldBe(created.Id);
        created.GitRepositoryUrl.ShouldBe("");
        created.LocalRepositoryPath.ShouldBe(@"D:\src\local-only");
    }

    [Test]
    public async Task git_url_is_still_required_without_a_local_path()
    {
        var (service, store) = CreateService();
        var ex = await Should.ThrowAsync<ValidationException>(() =>
            service.CreateAsync(
                new CreateProjectRequest(
                    $"Remote {Guid.NewGuid():N}",
                    GitRepositoryUrl: "",
                    ConstitutionPath: null,
                    GitHubIntegrationEnabled: false,
                    NotificationsEnabled: false,
                    LocalRepositoryPath: null,
                    BaseBranch: "master"),
                CancellationToken.None));
        ex.Errors.ShouldContainKey("gitRepositoryUrl");
        store.Projects.ShouldBeEmpty();
    }

    private static (ProjectService Service, CreationStore Store) CreateService()
    {
        var work = new InMemoryDatabase().OpenUnitOfWork();
        var store = new CreationStore(work);
        return (new ProjectService(store, new CreationRuntime(), work, null!,
            Options.Create(new GithubSettings()), NullLogger<ProjectService>.Instance), store);
    }

    private sealed class CreationStore : IProjectStore
    {
        public List<Project> Projects { get; } = [];
        private readonly List<Project> _pending = [];

        public CreationStore(InMemoryUnitOfWork work)
        {
            work.Participate(() =>
            {
                Projects.AddRange(_pending);
                _pending.Clear();
            }, _pending.Clear);
        }

        public void Add(Project project) => _pending.Add(project);

        public Task<List<Project>> ListAsync(bool includeArchived, CancellationToken ct) => throw new NotSupportedException();
        public Task<Project?> FindAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<Project?> FindSnapshotAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<PipelineDefinition?> FindPipelineAsync(Guid selected, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<Board>> ListBoardsAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task ReloadAsync(Project project, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class CreationRuntime : IProjectRuntimeStore
    {
        public Task<PipelineResolutionDto?> ResolvePipelineAsync(Project project, CancellationToken ct) =>
            Task.FromResult<PipelineResolutionDto?>(null);

        public Task<ProjectImpactCounts> MeasureAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task DeleteCascadeAsync(Guid id, DateTime now, CancellationToken ct) => throw new NotSupportedException();
        public Task EnsureArchiveableAsync(Project project, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> MissingKeyWarningsAsync(
            Guid id, IReadOnlyDictionary<string, ProviderEndpointDto> endpoints, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
