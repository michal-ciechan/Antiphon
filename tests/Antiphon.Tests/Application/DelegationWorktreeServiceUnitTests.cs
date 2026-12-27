using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="DelegationWorktreeService"/>'s three reads over an in-memory <see cref="IDelegationWorktreeStore"/>
/// (CARD-1729 Phase 9): the configured default prefers the project's base branch, then the git settings, then master, and
/// reads nothing for a task without a project or a service without a store; a card branch name reads the card's
/// identifier; and the preflight is skipped for a parked task. AgentTaskDispatchBaseGuardTests and
/// WorktreeBaseSelectionTests keep the git-backed cases; Phase9DelegationWorktreeStoreTests covers the reads.
/// </summary>
[Category("Unit")]
public sealed class DelegationWorktreeServiceUnitTests
{
    [Test]
    public async Task The_configured_default_prefers_the_project_then_git_settings_then_master()
    {
        var store = new FakeStore();
        var project = Guid.NewGuid();
        var bare = Guid.NewGuid();
        store.Branches[project] = "trunk";
        store.Branches[bare] = null;
        var task = new AgentTask { Id = Guid.NewGuid(), ProjectId = project };

        (await Service(store, defaultBranch: "main").ChooseConfiguredDefaultAsync(task, default)).ShouldBe("trunk");
        task.ProjectId = bare;
        (await Service(store, defaultBranch: "main").ChooseConfiguredDefaultAsync(task, default)).ShouldBe("main");
        (await Service(store).ChooseConfiguredDefaultAsync(task, default)).ShouldBe("master");
        store.Calls.ShouldBe(["project:" + project, "project:" + bare, "project:" + bare]);

        task.ProjectId = null;
        (await Service(store, defaultBranch: "main").ChooseConfiguredDefaultAsync(task, default)).ShouldBe("main");
        task.ProjectId = project;
        (await Service(null, defaultBranch: "main").ChooseConfiguredDefaultAsync(task, default)).ShouldBe("main");
        store.Calls.Count.ShouldBe(3);
    }

    [Test]
    public async Task A_card_branch_name_reads_the_card_identifier_and_falls_back_without_one()
    {
        var store = new FakeStore();
        var card = Guid.NewGuid();
        store.Identifiers[card] = "CARD-1729";
        var task = Queued(card);

        (await Service(store, cardBranches: true).MintBranchAsync(task, default))
            .ShouldBe("feat/card-1729-code-" + task.Id.ToString("N")[..8]);
        store.Calls.ShouldBe(["card:" + card]);

        var missing = Queued(Guid.NewGuid());
        (await Service(store, cardBranches: true).MintBranchAsync(missing, default)).ShouldBe(DelegateBranchLegacy(missing));
        (await Service(null, cardBranches: true).MintBranchAsync(task, default)).ShouldBe(DelegateBranchLegacy(task));
        (await Service(store, cardBranches: false).MintBranchAsync(task, default)).ShouldBe(DelegateBranchLegacy(task));
        store.Calls.Count.ShouldBe(2);
    }

    [Test]
    public async Task A_parked_task_gets_no_preflight_and_an_unparked_one_gets_its_card_branch()
    {
        var store = new FakeStore();
        var card = Guid.NewGuid();
        store.Identifiers[card] = "CARD-1729";
        var parked = Queued(card);
        store.Parked.Add(parked.Id);
        var root = Path.Combine(Path.GetTempPath(), "c1729-z09-" + Guid.NewGuid().ToString("N"));

        (await Service(store, cardBranches: true, root: root).PreflightAsync(parked, default)).ShouldBeNull();
        store.Calls.ShouldBe(["park:" + parked.Id]);

        var ready = Queued(card);
        var preflight = (await Service(store, cardBranches: true, root: root).PreflightAsync(ready, default)).ShouldNotBeNull();
        preflight.Branch.ShouldBe("feat/card-1729-code-" + ready.Id.ToString("N")[..8]);
        preflight.WorktreePath.ShouldBe(Path.Combine(root, "card-task-" + ready.Id.ToString("N")[..8]));
        store.Calls.ShouldBe(["park:" + parked.Id, "park:" + ready.Id, "card:" + card]);
        Directory.Exists(root).ShouldBeFalse();
    }

    private static string DelegateBranchLegacy(AgentTask task) => "feat/card-task-" + task.Id.ToString("N")[..8];

    private static AgentTask Queued(Guid cardId) => new()
    {
        Id = Guid.NewGuid(), CardId = cardId, Role = AgentTaskRole.Code, Kind = AgentTaskKind.Worker,
        Workspace = WorkspaceMode.Worktree, Status = AgentTaskStatus.Queued,
    };

    private static DelegationWorktreeService Service(FakeStore? store, string? defaultBranch = null, bool cardBranches = false,
        string? root = null) =>
        new(null!, null!, NullLogger<DelegationWorktreeService>.Instance, null!,
            gitSettings: Options.Create(new GitSettings { DefaultBranch = defaultBranch!, WorktreeBasePath = root! }),
            store: store,
            delegationSettings: Options.Create(new DelegationSettings { CardBranchNames = cardBranches }));

    private sealed class FakeStore : IDelegationWorktreeStore
    {
        public Dictionary<Guid, string?> Branches { get; } = [];
        public Dictionary<Guid, string> Identifiers { get; } = [];
        public HashSet<Guid> Parked { get; } = [];
        public List<string> Calls { get; } = [];

        public Task<string?> FindProjectBaseBranchAsync(Guid projectId, CancellationToken ct)
        {
            Calls.Add("project:" + projectId);
            return Task.FromResult(Branches.GetValueOrDefault(projectId));
        }

        public Task<string?> FindCardIdentifierAsync(Guid cardId, CancellationToken ct)
        {
            Calls.Add("card:" + cardId);
            return Task.FromResult<string?>(Identifiers.GetValueOrDefault(cardId));
        }

        public Task<bool> IsParkedAsync(Guid taskId, CancellationToken ct)
        {
            Calls.Add("park:" + taskId);
            return Task.FromResult(Parked.Contains(taskId));
        }

        public Task<Guid?> FindOtherBranchOwnerAsync(Guid taskId, string branch, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
