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

    /// <summary>
    /// CARD-2140 S3b-1 (b). A direct slot task's canonical branch is moved to its pushed tip only when its slot is released,
    /// so until then the minted base is all the canonical repository has. A card sibling holding an unreleased direct slot
    /// makes a <c>-BaseTask</c> on it and automatic selection wait, before any Git read; a released sibling and a fresh
    /// worktree from the target do not wait.
    /// </summary>
    [Test]
    public async Task C2140_Direct_slot_sibling_waits_until_its_slot_is_released()
    {
        var cardId = Guid.NewGuid();
        var sibling = new AgentTask
        {
            Id = Guid.NewGuid(), CardId = cardId, Workspace = WorkspaceMode.Worktree, Status = AgentTaskStatus.Succeeded,
            RunnerId = null, RepoPath = "/repo", WorktreeBranch = "feat/card-task-21400001",
            WorktreePath = "/slots/worktrees/ws-01", RemoteWorktreePath = "/slots/worktrees/ws-01",
            RemoteWorkspaceSlotId = "ws-01", RemoteWorkspaceSlotGeneration = 1,
        };
        AgentTask Requesting(RequestedWorktreeBaseMode mode) => new()
        {
            Id = Guid.NewGuid(), CardId = cardId, Workspace = WorkspaceMode.Worktree, RepoPath = "/repo",
            RequestedWorktreeBaseMode = mode,
            RequestedWorktreeBaseTaskId = mode == RequestedWorktreeBaseMode.Task ? sibling.Id : null,
        };
        var store = new FakeStore("master") { SiblingRows = [sibling] };

        foreach (var mode in new[] { RequestedWorktreeBaseMode.Task, RequestedWorktreeBaseMode.Auto })
        {
            var waiting = await Resolver(store).ResolveAsync(Requesting(mode), default);
            waiting.Decision.ShouldBe(CardWorktreeBaseDecision.WaitForLand, mode.ToString());
            waiting.Reason.ShouldBe("direct_slot_branch_unsettled", mode.ToString());
        }

        // Fresh from the target never uses a sibling's branch, and a released sibling's canonical branch names its pushed
        // work: neither waits (both go on to Git, which this fake does not have).
        async Task<CardWorktreeBaseDecision?> DecisionAsync(RequestedWorktreeBaseMode mode)
        {
            try { return (await Resolver(store).ResolveAsync(Requesting(mode), default)).Decision; }
            catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
        }
        (await DecisionAsync(RequestedWorktreeBaseMode.Target)).ShouldNotBe(CardWorktreeBaseDecision.WaitForLand);
        sibling.RemoteWorkspaceSlotReleasedAt = DateTime.UtcNow;
        sibling.WorktreePath = WindowsSlotCheckout.Released(sibling.Id);
        (await DecisionAsync(RequestedWorktreeBaseMode.Task)).ShouldNotBe(CardWorktreeBaseDecision.WaitForLand);
    }

    /// <summary>
    /// Review 84f428f4 D-3. A direct task canceled before its first lease, or after a re-arm, keeps the pending sentinel for
    /// ever, but its canonical branch is already its source: an explicit <c>-BaseTask</c> on it does not wait. A pending task
    /// that can still lease (Queued) does.
    /// </summary>
    [Test]
    public async Task C2140_Finished_direct_pending_sibling_does_not_wait()
    {
        var cardId = Guid.NewGuid();
        var siblingId = Guid.NewGuid();
        var sibling = new AgentTask
        {
            Id = siblingId, CardId = cardId, Workspace = WorkspaceMode.Worktree, Status = AgentTaskStatus.Queued,
            RunnerId = null, RepoPath = "/repo", WorktreeBranch = "feat/card-task-21400002",
            WorktreePath = WindowsSlotCheckout.Pending(siblingId),
        };
        var requesting = new AgentTask
        {
            Id = Guid.NewGuid(), CardId = cardId, Workspace = WorkspaceMode.Worktree, RepoPath = "/repo",
            RequestedWorktreeBaseMode = RequestedWorktreeBaseMode.Task, RequestedWorktreeBaseTaskId = siblingId,
        };
        var store = new FakeStore("master") { SiblingRows = [sibling] };
        var waiting = await Resolver(store).ResolveAsync(requesting, default);
        waiting.Decision.ShouldBe(CardWorktreeBaseDecision.WaitForLand);
        waiting.Reason.ShouldBe("direct_slot_branch_unsettled");

        sibling.Status = AgentTaskStatus.Canceled;
        CardWorktreeBaseDecision? decision;
        try { decision = (await Resolver(store).ResolveAsync(requesting, default)).Decision; }
        catch (Exception ex) when (ex is not OperationCanceledException) { decision = null; }
        decision.ShouldNotBe(CardWorktreeBaseDecision.WaitForLand, "a canceled pending task never leases, so its branch is settled");
    }

    // Git is never reached: neither task is a card worktree.
    private static AgentTaskWorktreeBaseResolver Resolver(FakeStore store) =>
        new(store, git: null!, Options.Create(new GitSettings { DefaultBranch = "trunk" }));

    private sealed class FakeStore(string? baseBranch) : IAgentTaskWorktreeBaseResolverStore
    {
        public List<Guid> Projects { get; } = [];

        public List<AgentTask>? SiblingRows { get; init; }

        public ICardSiblingInventoryStore Siblings => SiblingRows is { } rows
            ? new FakeInventory(rows) : throw new InvalidOperationException("The inventory is not read.");

        public Task<string?> FindProjectBaseBranchAsync(Guid projectId, CancellationToken token)
        {
            Projects.Add(projectId);
            return Task.FromResult(baseBranch);
        }

        public Task<bool> HasOpenWriterAsync(AgentTask task, AgentTask row, CancellationToken token) =>
            throw new InvalidOperationException("No source is inspected.");
    }

    /// <summary>CARD-2140: the card's sibling rows, with no pending land, landed event or sync debt.</summary>
    private sealed class FakeInventory(List<AgentTask> rows) : ICardSiblingInventoryStore
    {
        public Task<List<CardSiblingPendingRow>> ListPendingAsync(Guid taskId, Guid? cardId, bool warningsOnly, int take,
            CancellationToken ct) => Task.FromResult(new List<CardSiblingPendingRow>());
        public Task<Dictionary<Guid, string>> MapOriginalSourceShasAsync(Guid[] operationIds, CancellationToken ct) =>
            Task.FromResult(new Dictionary<Guid, string>());
        public Task<List<AgentTask>> ListSiblingsAsync(Guid taskId, Guid? cardId, bool warningsOnly, int take, CancellationToken ct) =>
            Task.FromResult(rows.Where(t => t.Id != taskId && t.CardId == cardId).ToList());
        public Task<Dictionary<Guid, AgentTaskLandRequest>> MapRequestsAsync(Guid[] requestIds, CancellationToken ct) =>
            Task.FromResult(new Dictionary<Guid, AgentTaskLandRequest>());
        public Task<List<Guid>> ListLandedAsync(Guid[] taskIds, CancellationToken ct) => Task.FromResult(new List<Guid>());
        public Task<List<AgentTaskSyncDebt>> ListUnpaidSyncDebtsAsync(Guid[] taskIds, CancellationToken ct) =>
            Task.FromResult(new List<AgentTaskSyncDebt>());
    }
}
