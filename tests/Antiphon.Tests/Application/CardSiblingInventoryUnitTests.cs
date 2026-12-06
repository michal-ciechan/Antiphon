using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="CardSiblingInventory"/> over an in-memory <see cref="ICardSiblingInventoryStore"/> (CARD-1729 Phase 9): the
/// reads take the inventory's row bound plus one and report overflow past it; a pending land carries its operation's
/// original source sha; a warnings-only read never reads sync debts; an unpaid debt counts only for the row's attempt,
/// local branch and a full sha, newest first. Phase9CardSiblingInventoryStoreTests covers the queries on PostgreSQL;
/// the git-backed behaviour stays in DispatchSiblingInspectionTests.
/// </summary>
[Category("Unit")]
public sealed class CardSiblingInventoryUnitTests
{
    private static readonly DateTime At = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
    private static readonly string ShaA = new('a', 40);

    [Test]
    public async Task Reads_take_the_row_bound_plus_one_and_report_overflow()
    {
        var store = new FakeStore();
        var task = Sibling(Guid.NewGuid());
        using var inspection = Inspection(maxRows: 2);
        for (var i = 0; i < 3; i++) store.Siblings.Add(Sibling(task.CardId));
        var request = new AgentTaskLandRequest { Id = Guid.NewGuid(), LandingOperationId = Guid.NewGuid() };
        store.Pending.Add(new CardSiblingPendingRow(store.Siblings[0], request));
        store.Originals[request.LandingOperationId!.Value] = ShaA;

        var snapshot = await new CardSiblingInventory(store).ReadAsync(task, warningsOnly: true, inspection, default);

        store.Takes.ShouldBe([3, 3]);
        snapshot.Overflow.ShouldBeTrue();
        snapshot.PendingOverflow.ShouldBeFalse();
        snapshot.PendingLands.Single().OriginalSourceSha.ShouldBe(ShaA);
        store.Calls.ShouldNotContain("debts");
        store.Calls.ShouldBe(["pending", "originals", "siblings", "requests", "landed"]);
    }

    [Test]
    public async Task An_unpaid_debt_counts_only_for_the_attempt_branch_and_a_full_sha()
    {
        var store = new FakeStore();
        var task = Sibling(Guid.NewGuid());
        var sibling = Sibling(task.CardId);
        store.Siblings.Add(sibling);
        using var inspection = Inspection(maxRows: 8);
        var good = Debt(sibling, 1, "refs/heads/" + sibling.WorktreeBranch, ShaA, At);
        var newer = Debt(sibling, 1, "refs/heads/" + sibling.WorktreeBranch, new string('b', 40), At.AddMinutes(1));
        store.Debts.AddRange([good, newer, Debt(sibling, 2, good.FullRef, ShaA, At.AddMinutes(2)),
            Debt(sibling, 1, "refs/heads/other", ShaA, At.AddMinutes(3)), Debt(sibling, 1, good.FullRef, "abc", At.AddMinutes(4))]);

        var snapshot = await new CardSiblingInventory(store).ReadAsync(task, warningsOnly: false, inspection, default);

        snapshot.SyncDebts[sibling.Id].ShouldBeSameAs(newer);
        store.Calls[^1].ShouldBe("debts");
        store.DebtIds.ShouldBe([sibling.Id]);
    }

    private static WorktreeBaseInspection Inspection(int maxRows) => new(null!, "/repo",
        new GitSettings { WorktreeBaseMaxCandidates = 1, WorktreeBaseMaxInventoryRows = maxRows },
        new FakeTimeProvider(At), new GitProcessGate(), default);

    private static AgentTask Sibling(Guid? cardId) => new()
    {
        Id = Guid.NewGuid(), CardId = cardId, Attempt = 1, Workspace = WorkspaceMode.Worktree,
        WorktreeBranch = "feat/" + Guid.NewGuid().ToString("N")[..8], Status = AgentTaskStatus.Succeeded,
    };

    private static AgentTaskSyncDebt Debt(AgentTask task, int attempt, string fullRef, string sha, DateTime created) => new()
    {
        Id = Guid.NewGuid(), TaskId = task.Id, Attempt = attempt, FullRef = fullRef, SourceSha = sha,
        State = AgentTaskSyncDebtState.Pending, CreatedAt = created,
    };

    private sealed class FakeStore : ICardSiblingInventoryStore
    {
        public List<AgentTask> Siblings { get; } = [];
        public List<CardSiblingPendingRow> Pending { get; } = [];
        public Dictionary<Guid, string> Originals { get; } = [];
        public List<AgentTaskSyncDebt> Debts { get; } = [];
        public List<string> Calls { get; } = [];
        public List<int> Takes { get; } = [];
        public Guid[] DebtIds { get; private set; } = [];

        public Task<List<CardSiblingPendingRow>> ListPendingAsync(Guid taskId, Guid? cardId, bool warningsOnly, int take,
            CancellationToken ct)
        {
            Calls.Add("pending");
            Takes.Add(take);
            return System.Threading.Tasks.Task.FromResult(Pending.Take(take).ToList());
        }

        public Task<Dictionary<Guid, string>> MapOriginalSourceShasAsync(Guid[] operationIds, CancellationToken ct)
        {
            Calls.Add("originals");
            return System.Threading.Tasks.Task.FromResult(
                Originals.Where(o => operationIds.Contains(o.Key)).ToDictionary(o => o.Key, o => o.Value));
        }

        public Task<List<AgentTask>> ListSiblingsAsync(Guid taskId, Guid? cardId, bool warningsOnly, int take,
            CancellationToken ct)
        {
            Calls.Add("siblings");
            Takes.Add(take);
            return System.Threading.Tasks.Task.FromResult(Siblings.Take(take).ToList());
        }

        public Task<Dictionary<Guid, AgentTaskLandRequest>> MapRequestsAsync(Guid[] requestIds, CancellationToken ct)
        {
            Calls.Add("requests");
            return System.Threading.Tasks.Task.FromResult(new Dictionary<Guid, AgentTaskLandRequest>());
        }

        public Task<List<Guid>> ListLandedAsync(Guid[] taskIds, CancellationToken ct)
        {
            Calls.Add("landed");
            return System.Threading.Tasks.Task.FromResult(new List<Guid>());
        }

        public Task<List<AgentTaskSyncDebt>> ListUnpaidSyncDebtsAsync(Guid[] taskIds, CancellationToken ct)
        {
            Calls.Add("debts");
            DebtIds = taskIds;
            return System.Threading.Tasks.Task.FromResult(Debts.Where(d => taskIds.Contains(d.TaskId)).ToList());
        }
    }
}
