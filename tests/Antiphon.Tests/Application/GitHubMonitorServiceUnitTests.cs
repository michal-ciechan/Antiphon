using System.Reflection;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.GitHub;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="GitHubMonitorService"/>'s poll over an in-memory <see cref="IGitHubMonitorStore"/> (CARD-1729 Phase 9):
/// the store comes from the poll's own scope, every active workflow whose repository URL names a GitHub owner and
/// repository has its recent executions read, and the rest are skipped. Phase9GitHubMonitorStoreTests covers the two
/// queries on PostgreSQL.
/// </summary>
[Category("Unit")]
public sealed class GitHubMonitorServiceUnitTests
{
    [Test]
    public async Task Each_github_workflow_has_its_executions_read_and_other_repositories_are_skipped()
    {
        var store = new FakeStore();
        var github = Workflow("https://github.com/acme/widgets.git");
        var ssh = Workflow("git@github.com:acme/gadgets.git");
        var foreign = Workflow("https://example.test/acme/other.git");
        var blank = Workflow("");
        store.Workflows.AddRange([github, foreign, ssh, blank]);
        store.Executions[github.Id] = [Execution(github.Id, "tag-1"), Execution(github.Id, null)];
        await using var provider = Provider(store, out var scopes);

        await Monitor(provider).PollAllActivePullRequestsAsync(default);

        store.WorkflowReads.ShouldBe(1);
        store.ExecutionReads.ShouldBe([github.Id, ssh.Id]);
        scopes.Created.ShouldBe(1);
    }

    [Test]
    public async Task Each_poll_resolves_the_store_from_a_new_scope()
    {
        var store = new FakeStore();
        await using var provider = Provider(store, out var scopes);
        var monitor = Monitor(provider);

        await monitor.PollAllActivePullRequestsAsync(default);
        await monitor.PollAllActivePullRequestsAsync(default);

        store.WorkflowReads.ShouldBe(2);
        store.ExecutionReads.ShouldBeEmpty();
        scopes.Created.ShouldBe(2);
    }

    private static GitHubMonitorService Monitor(IServiceProvider provider) =>
        new(provider.GetRequiredService<IServiceScopeFactory>(), Options.Create(new GithubSettings { Enabled = true }),
            Options.Create(new GitSettings()), NullLogger<GitHubMonitorService>.Instance);

    private static ServiceProvider Provider(FakeStore store, out ScopeCount scopes)
    {
        var count = new ScopeCount();
        scopes = count;
        var services = new ServiceCollection();
        services.AddScoped<IGitHubMonitorStore>(_ =>
        {
            count.Created++;
            return store;
        });
        services.AddScoped(_ => DispatchProxy.Create<IGitHubService, UnusedProxy>());
        services.AddScoped<IEventBus, MockEventBus>();
        return services.BuildServiceProvider();
    }

    private static Workflow Workflow(string repositoryUrl)
    {
        var project = new Project { Id = Guid.NewGuid(), GitRepositoryUrl = repositoryUrl, GitHubIntegrationEnabled = true };
        return new Workflow
        {
            Id = Guid.NewGuid(), ProjectId = project.Id, Project = project, Status = WorkflowStatus.Running,
        };
    }

    private static StageExecution Execution(Guid workflowId, string? tag) => new()
    {
        Id = Guid.NewGuid(), WorkflowId = workflowId, StageId = Guid.NewGuid(), Status = StageStatus.Completed,
        CompletedAt = DateTime.UtcNow, GitTagName = tag,
    };

    private sealed class ScopeCount
    {
        public int Created { get; set; }
    }

    private sealed class FakeStore : IGitHubMonitorStore
    {
        public List<Workflow> Workflows { get; } = [];
        public Dictionary<Guid, List<StageExecution>> Executions { get; } = [];
        public int WorkflowReads { get; private set; }
        public List<Guid> ExecutionReads { get; } = [];

        public Task<List<Workflow>> ListActiveWorkflowsAsync(CancellationToken ct)
        {
            WorkflowReads++;
            return Task.FromResult(Workflows.ToList());
        }

        public Task<List<StageExecution>> ListRecentCompletedExecutionsAsync(Guid workflowId, CancellationToken ct)
        {
            ExecutionReads.Add(workflowId);
            return Task.FromResult(Executions.GetValueOrDefault(workflowId)?.ToList() ?? []);
        }
    }

    /// <summary>The poll only passes the GitHub client along; any call would be a change in behaviour.</summary>
    public class UnusedProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            throw new InvalidOperationException($"The poll must not call {targetMethod?.Name}.");
    }
}
