using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="AgentTaskWorktreeBaseResolver"/> over an in-memory <see cref="IAgentTaskWorktreeBaseResolverStore"/>
/// (CARD-1729 Phase 9): a task with no merge target falls back to its project's base branch (the configured default
/// when the project has none), and a task that is not a card worktree answers Target without the sibling inventory.
/// AgentTaskWorktreeBaseResolverTests covers the selection on PostgreSQL and Git, and
/// Phase9AgentTaskWorktreeBaseResolverStoreTests the queries.
/// </summary>
[Category("Unit")]
public sealed class AgentTaskWorktreeBaseResolverUnitTests
{
    [Test]
    public async Task A_shared_task_falls_back_to_its_projects_base_branch_without_the_inventory()
    {
        var projectId = Guid.NewGuid();
        var store = new FakeStore("develop");
        var task = new AgentTask { Id = Guid.NewGuid(), ProjectId = projectId, Workspace = WorkspaceMode.Shared };

        var selection = await Resolver(store).ResolveAsync(task, default);

        (selection.Decision, selection.FallbackRef).ShouldBe((CardWorktreeBaseDecision.Target, "develop"));
        store.Projects.ShouldBe([projectId]);
    }

    [Test]
    public async Task A_project_without_a_base_branch_and_a_pinned_target_use_the_configured_default_and_the_target()
    {
        var store = new FakeStore(null);
        var unbased = new AgentTask { Id = Guid.NewGuid(), ProjectId = Guid.NewGuid(), Workspace = WorkspaceMode.Shared };
        (await Resolver(store).ResolveAsync(unbased, default)).FallbackRef.ShouldBe("trunk");

        var pinned = new AgentTask
        {
            Id = Guid.NewGuid(), ProjectId = Guid.NewGuid(), Workspace = WorkspaceMode.Shared, MergeTargetRef = "release",
        };
        (await Resolver(store).ResolveAsync(pinned, default)).FallbackRef.ShouldBe("release");
        store.Projects.Count.ShouldBe(1);
    }

    // Git is never reached: neither task is a card worktree.
    private static AgentTaskWorktreeBaseResolver Resolver(FakeStore store) =>
        new(store, git: null!, Options.Create(new GitSettings { DefaultBranch = "trunk" }));

    private sealed class FakeStore(string? baseBranch) : IAgentTaskWorktreeBaseResolverStore
    {
        public List<Guid> Projects { get; } = [];

        public ICardSiblingInventoryStore Siblings => throw new InvalidOperationException("The inventory is not read.");

        public Task<string?> FindProjectBaseBranchAsync(Guid projectId, CancellationToken token)
        {
            Projects.Add(projectId);
            return Task.FromResult(baseBranch);
        }

        public Task<bool> HasOpenWriterAsync(AgentTask task, AgentTask row, CancellationToken token) =>
            throw new InvalidOperationException("No source is inspected.");
    }
}
