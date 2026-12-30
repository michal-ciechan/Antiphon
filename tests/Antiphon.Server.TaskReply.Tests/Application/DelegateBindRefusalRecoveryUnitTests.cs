using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="DelegateBindRefusalRecovery.ReadHeldDoneReportAsync"/> over an in-memory
/// <see cref="IDelegateBindRefusalRecoveryStore"/> (CARD-1729 Phase 9): a task that is not runner-bound reads nothing;
/// a runner-bound task reads once with its dispatch time and report-token prefix and returns the newest text whose last
/// line is its done token. The delivery-watchdog and dead-session classes keep the runner cases on PostgreSQL;
/// Phase9DelegateBindRefusalRecoveryStoreTests covers the query.
/// </summary>
[Category("Unit")]
public sealed class DelegateBindRefusalRecoveryUnitTests
{
    private static readonly DateTime At = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task A_task_that_is_not_runner_bound_reads_nothing()
    {
        var store = new FakeStore();
        var task = NewTask(runnerId: null);

        (await DelegateBindRefusalRecovery.ReadHeldDoneReportAsync(store, task, Guid.NewGuid(), default)).ShouldBeNull();

        store.Calls.ShouldBeEmpty();
    }

    [Test]
    public async Task A_runner_bound_task_returns_the_newest_done_report()
    {
        var task = NewTask(runnerId: "server2");
        var sessionId = Guid.NewGuid();
        var done = $"All finished.\n{DelegationReportFormatter.ReportToken(task.Id, "done")}";
        var store = new FakeStore
        {
            Texts =
            [
                $"Still going {DelegationReportFormatter.ReportToken(task.Id, "done")} then more",
                $"Stuck.\n{DelegationReportFormatter.ReportToken(task.Id, "blocked")}",
                done,
                $"Earlier.\n{DelegationReportFormatter.ReportToken(task.Id, "done")}",
            ],
        };

        (await DelegateBindRefusalRecovery.ReadHeldDoneReportAsync(store, task, sessionId, default)).ShouldBe(done);

        store.Calls.ShouldBe([$"{sessionId}|{At:O}|[antiphon-report:{DelegationReportFormatter.Short(task.Id)}"]);
    }

    private static AgentTask NewTask(string? runnerId) => new()
    {
        Id = Guid.NewGuid(), Workspace = WorkspaceMode.Worktree, RunnerId = runnerId, Role = AgentTaskRole.Code,
        DispatchedAt = At,
    };

    private sealed class FakeStore : IDelegateBindRefusalRecoveryStore
    {
        public List<string> Texts { get; init; } = [];
        public List<string> Calls { get; } = [];

        public Task<List<string>> ListAssistantTextsContainingAsync(Guid sessionId, DateTime? dispatchedAt, string token,
            CancellationToken ct)
        {
            Calls.Add($"{sessionId}|{dispatchedAt:O}|{token}");
            return Task.FromResult(Texts.ToList());
        }
    }
}
