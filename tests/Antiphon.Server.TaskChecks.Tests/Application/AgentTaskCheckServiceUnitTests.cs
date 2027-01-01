using System.Data;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="AgentTaskCheckService"/>'s static reads and the Blocked-interpretation remap over an in-memory
/// <see cref="IAgentTaskCheckStore"/> (CARD-1729 Phase 9): an unsettled or missing task is not superseded, a settled
/// one is with its completion time, and the remap saves once only when it changed a row. AgentTaskCheckSweepTests,
/// AgentTaskCheckInterpreterTests and AgentTaskCheckRemapTests cover the service on PostgreSQL, and
/// Phase9AgentTaskCheckStoreTests the queries.
/// </summary>
[Category("Unit")]
public sealed class AgentTaskCheckServiceUnitTests
{
    private static readonly DateTime Now = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Only_a_settled_task_is_superseded_and_carries_its_completion_time()
    {
        var store = new FakeStore();
        var working = Guid.NewGuid();
        var done = Guid.NewGuid();
        store.Settlements[working] = new AgentTaskCheckSettlementRow(AgentTaskStatus.Working, null);
        store.Settlements[done] = new AgentTaskCheckSettlementRow(AgentTaskStatus.Succeeded, Now);

        (await AgentTaskCheckService.EvaluateAsync(store, Guid.NewGuid(), default)).ShouldBeNull();
        (await AgentTaskCheckService.EvaluateAsync(store, working, default)).ShouldBeNull();
        var evaluated = await AgentTaskCheckService.EvaluateAsync(store, done, default);
        evaluated.HasValue.ShouldBeTrue();
        var settled = evaluated!.Value;
        (settled.Settled, settled.Status, settled.SettledAt).ShouldBe((true, AgentTaskStatus.Succeeded, Now));
    }

    [Test]
    public async Task The_remap_marks_each_row_succeeded_with_one_event_and_saves_only_when_it_changed_one()
    {
        var store = new FakeStore();
        var work = new FakeWork();
        var clock = new FakeTimeProvider(new DateTimeOffset(Now));

        (await AgentTaskCheckService.RemapBlockedInterpretationsAsync(store, work, clock, default)).ShouldBe(0);
        work.Saves.ShouldBe(0);

        var row = new AgentTask { Id = Guid.NewGuid(), Role = AgentTaskRole.Check, Status = AgentTaskStatus.Blocked, Result = "r" };
        var token = row.ConcurrencyToken;
        store.Blocked.Add(row);

        (await AgentTaskCheckService.RemapBlockedInterpretationsAsync(store, work, clock, default)).ShouldBe(1);

        (row.Status, row.ReportEvidence).ShouldBe((AgentTaskStatus.Succeeded, AgentTaskReportEvidence.Exempt));
        row.ConcurrencyToken.ShouldNotBe(token);
        var added = store.Events.ShouldHaveSingleItem();
        (added.AgentTaskId, added.Type, added.At).ShouldBe((row.Id, AgentTaskEventType.Completed, Now));
        work.Saves.ShouldBe(1);
    }

    private sealed class FakeWork : IUnitOfWork
    {
        public int Saves { get; private set; }
        public bool InTransaction => false;
        public Task<ITransactionScope> BeginAsync(CancellationToken ct, IsolationLevel? isolation = null, bool joinExisting = true) =>
            throw new InvalidOperationException("no transaction expected");
        public Task SaveAsync(CancellationToken ct)
        {
            Saves++;
            return Task.CompletedTask;
        }
        public Task<SaveOutcome> TrySaveAsync(CancellationToken ct, bool captureConcurrencyConflict = true) =>
            throw new InvalidOperationException("no TrySave expected");
        public void Discard() => throw new InvalidOperationException("no discard expected");
    }

    private sealed class FakeStore : IAgentTaskCheckStore
    {
        public Dictionary<Guid, AgentTaskCheckSettlementRow> Settlements { get; } = [];
        public List<AgentTask> Blocked { get; } = [];
        public List<AgentTaskEvent> Events { get; } = [];

        public ISpecialistTaskStore SpecialistTasks => throw Unexpected();
        public ISetBasedWriter Writer => throw Unexpected();

        public Task<AgentTaskCheckSettlementRow?> FindSettlementAsync(Guid taskId, CancellationToken ct) =>
            Task.FromResult(Settlements.GetValueOrDefault(taskId));

        public Task<List<AgentTask>> ListBlockedInterpretationsAsync(CancellationToken ct) => Task.FromResult(Blocked.ToList());

        public void AddEvent(AgentTaskEvent taskEvent) => Events.Add(taskEvent);

        public Task<AgentTask?> FindTaskAsync(Guid taskId, CancellationToken ct) => throw Unexpected();
        public Task<SpecialistRequest?> FindCheckRequestAsync(AgentTask task, int checkNumber, CancellationToken ct) => throw Unexpected();
        public Task<Guid> GetRequestOwnerAsync(Guid requestId, CancellationToken ct) => throw Unexpected();
        public Task<Guid?> FindRunSessionAsync(Guid runId, CancellationToken ct) => throw Unexpected();
        public Task<Guid?> FindAwaitingRecoveryAsync(Guid interpreterSession, CancellationToken ct) => throw Unexpected();
        public Task<int> TryWriteFactsSnapshotAsync(AgentTask task, string? previous, string snapshot, CancellationToken ct) => throw Unexpected();
        public Task<string?> ReadFactsSnapshotAsync(AgentTask task, CancellationToken ct) => throw Unexpected();
        public Task<bool> HasCompletionNoteAsync(Guid parentSessionId, Guid rootTaskId, CancellationToken ct) => throw Unexpected();
        public Task<List<SettledCheckTaskRow>> ListSettledWithCompletionNoteAsync(IReadOnlyCollection<Guid> taskIds, CancellationToken ct) => throw Unexpected();
        public Task<Guid?> FindCheckOwnerAsync(CancellationToken ct) => throw Unexpected();
        public Task<bool> HasEnabledRoutingAsync(Guid ownerId, CancellationToken ct) => throw Unexpected();
        public Task<bool> HasQualifiedCandidateAsync(Guid ownerId, CancellationToken ct) => throw Unexpected();

        private static InvalidOperationException Unexpected() => new("unexpected store call");
    }
}
