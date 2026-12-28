using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class SettlementSyncRecoveryUnitTests
{
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public Task C1136_RevokedRetirementKeepsHeldDebtAndReschedules(bool live) => AssertHeldRestampAsync(live);

    internal static async Task AssertHeldRestampAsync(bool live)
    {
        var directory = Directory.CreateTempSubdirectory("settlement-held-");
        try
        {
            var clock = new FakeTimeProvider();
            var now = clock.GetUtcNow().UtcDateTime;
            var task = new AgentTask { Id = Guid.NewGuid(), Status = AgentTaskStatus.Succeeded };
            var debt = new AgentTaskSyncDebt
            {
                Id = Guid.NewGuid(), TaskId = task.Id, State = AgentTaskSyncDebtState.Held,
                ReasonCode = RemoteSettlementSyncReasons.TipNotReported, Revision = 1, Attempts = 1,
                NextAttemptAt = now.AddHours(1), WorktreePath = live ? directory.FullName : Path.Combine(directory.FullName, "missing"),
            };
            var database = new InMemoryDatabase();
            var tasks = database.Table(new InMemoryRows<AgentTask>(t => t.Id), t => t.Id);
            tasks.Insert(task);
            var retirement = new TaskWorktreeRetirement
            {
                Id = Guid.NewGuid(), TaskId = task.Id, TaskAttempt = debt.Attempt,
                State = WorktreeRetirementState.Revoked, Active = false,
            };
            var store = new HeldDebtStore(database, debt, retirement);
            var work = database.OpenUnitOfWork();
            var service = new SettlementSyncRecoveryService(store, work, new InMemoryRowLocks(work),
                null!, null!, new MockEventBus(), clock, NullLogger<SettlementSyncRecoveryService>.Instance,
                Options.Create(new DelegationSettings()));

            (await service.SweepAsync(default)).ShouldBe(0);
            (await store.GetDebtAsync(debt.Id, default)).Revision.ShouldBe(debt.Revision);
            clock.Advance(TimeSpan.FromHours(1));
            (await service.SweepAsync(default)).ShouldBe(0);
            var saved = await store.GetDebtAsync(debt.Id, default);
            saved.State.ShouldBe(AgentTaskSyncDebtState.Held);
            saved.ReasonCode.ShouldBe(debt.ReasonCode);
            saved.Attempts.ShouldBe(debt.Attempts);
            saved.Revision.ShouldBe(debt.Revision + 1);
            saved.NextAttemptAt.ShouldBe(clock.GetUtcNow().UtcDateTime.AddHours(1));
            store.RetirementReads.ShouldBe(0);
            Directory.Exists(debt.WorktreePath).ShouldBe(live);
            var attention = SettlementSyncDebtAttention.Build(
                [saved], [task], clock.GetUtcNow().UtcDateTime, new DelegationSettings()).ShouldHaveSingleItem();
            attention.Severity.ShouldBe(AlertSeverity.Warning);
            attention.Kind.ShouldBe(AttentionKind.SessionDisagreement);
            attention.ConditionKey.ShouldBe("settlement-sync-debt:" + debt.Id.ToString("D"));
        }
        finally
        {
            directory.Delete();
        }
    }

    // This fixture models held debt and retirement rows. Pending or ready writes fail.
    private sealed class HeldDebtStore : ISettlementSyncRecoveryStore
    {
        private readonly InMemoryRows<AgentTaskSyncDebt> _rows;

        private readonly TaskWorktreeRetirement _retirement;

        public HeldDebtStore(InMemoryDatabase database, AgentTaskSyncDebt row, TaskWorktreeRetirement retirement)
        {
            _rows = database.Table(new InMemoryRows<AgentTaskSyncDebt>(d => d.Id), d => d.Id);
            _rows.Insert(row);
            _retirement = retirement;
        }

        public bool HasPendingChanges => false;
        public int RetirementReads { get; private set; }

        public Task<List<DueSettlementSyncDebt>> ListDueAsync(DateTime now, CancellationToken ct) =>
            Task.FromResult(_rows.Snapshot().Where(d => d.NextAttemptAt is null || d.NextAttemptAt <= now)
                .Select(d => new DueSettlementSyncDebt(d, [])).ToList());

        public Task<AgentTaskSyncDebt?> FindDebtAsync(Guid id, CancellationToken ct) =>
            Task.FromResult(_rows.FirstOrDefault(d => d.Id == id));

        public async Task<AgentTaskSyncDebt> GetDebtAsync(Guid id, CancellationToken ct) =>
            (await FindDebtAsync(id, ct)).ShouldNotBeNull();

        public Task<int> RescheduleHeldAsync(Guid id, long revision, DateTime recheck, DateTime due, CancellationToken ct) =>
            Task.FromResult(_rows.UpdateWhere(
                d => d.Id == id && d.Revision == revision && d.State == AgentTaskSyncDebtState.Held,
                d =>
                {
                    d.NextAttemptAt = recheck;
                    d.UpdatedAt = due;
                    d.Revision++;
                }));

        public Task<AgentTask?> FindTaskAsync(Guid taskId, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> HasRetirementAsync(Guid taskId, int attempt, CancellationToken ct)
        {
            RetirementReads++;
            return Task.FromResult(_retirement.TaskId == taskId && _retirement.TaskAttempt == attempt);
        }

        public Task<int> PaceClaimAsync(AgentTaskSyncDebt debt, DateTime next, DateTime due, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> BeginAttemptAsync(AgentTaskSyncDebt debt, DateTime next, DateTime now, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> SaveResultAsync(AgentTaskSyncDebt debt, AgentTaskSyncDebtState state, string reason,
        DateTime? next, DateTime? readyAt, string? confirmed, DateTime now, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> MarkTerminalAsync(AgentTaskSyncDebt debt, AgentTaskSyncDebtState state, string reason,
        DateTime? next, DateTime now, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> MarkExhaustedReadyAsync(Guid id, long revision, string sourceSha, DateTime due, CancellationToken ct) => throw new NotSupportedException();
    }
}
