using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="CostTrackingService"/> over an in-memory <see cref="ICostTrackingStore"/> and a counting
/// <see cref="IUnitOfWork"/> (CARD-1729 Phase 9): a recorded cost adds one entry carrying every argument and saves once;
/// the summaries and the page pass their arguments to the store unchanged. Phase9CostTrackingStoreTests covers the
/// queries on PostgreSQL.
/// </summary>
[Category("Unit")]
public sealed class CostTrackingServiceUnitTests
{
    [Test]
    public async Task Recording_a_cost_adds_one_entry_and_saves_once()
    {
        var store = new FakeStore();
        var work = new CountingWork();
        var (workflow, stage, execution, audit) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var before = DateTime.UtcNow;

        var entry = await new CostTrackingService(store, work)
            .RecordCostAsync(workflow, stage, execution, audit, "m1", 10, 2, 0.5m, 1234, default);

        store.Added.ShouldHaveSingleItem().ShouldBeSameAs(entry);
        (entry.WorkflowId, entry.StageId, entry.StageExecutionId, entry.AuditRecordId, entry.ModelName)
            .ShouldBe((workflow, stage, (Guid?)execution, (Guid?)audit, "m1"));
        (entry.TokensIn, entry.TokensOut, entry.CostUsd, entry.DurationMs).ShouldBe((10L, 2L, 0.5m, 1234L));
        entry.Id.ShouldNotBe(Guid.Empty);
        entry.CreatedAt.ShouldBeGreaterThanOrEqualTo(before);
        work.Saves.ShouldBe(1);
    }

    [Test]
    public async Task Summaries_and_the_page_pass_their_arguments_through()
    {
        var store = new FakeStore();
        var service = new CostTrackingService(store, new CountingWork());
        var (workflow, stage) = (Guid.NewGuid(), Guid.NewGuid());
        var from = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

        (await service.GetWorkflowCostSummaryAsync(workflow, default)).ShouldBeSameAs(store.Summary);
        (await service.GetStageCostSummaryAsync(stage, default)).ShouldBeSameAs(store.Summary);
        (await service.QueryAsync(workflow, null, from, null, 5, 20, default)).ShouldBeSameAs(store.Page);

        store.Calls.ShouldBe(["workflow:" + workflow, "stage:" + stage, $"query:{workflow}||{from:O}||5|20"]);
    }

    private sealed class FakeStore : ICostTrackingStore
    {
        public List<CostLedgerEntry> Added { get; } = [];
        public List<string> Calls { get; } = [];
        public CostSummaryDto Summary { get; } = new(1m, 2, 3, 4, 0, []);
        public List<CostLedgerEntryDto> Page { get; } = [];

        public void AddEntry(CostLedgerEntry entry) => Added.Add(entry);

        public Task<CostSummaryDto> GetWorkflowSummaryAsync(Guid workflowId, CancellationToken ct)
        {
            Calls.Add("workflow:" + workflowId);
            return Task.FromResult(Summary);
        }

        public Task<CostSummaryDto> GetStageSummaryAsync(Guid stageId, CancellationToken ct)
        {
            Calls.Add("stage:" + stageId);
            return Task.FromResult(Summary);
        }

        public Task<List<CostLedgerEntryDto>> QueryAsync(Guid? workflowId, Guid? stageId, DateTime? from, DateTime? to,
            int skip, int take, CancellationToken ct)
        {
            Calls.Add($"query:{workflowId}|{stageId}|{from:O}|{to:O}|{skip}|{take}");
            return Task.FromResult(Page);
        }
    }

    private sealed class CountingWork : IUnitOfWork
    {
        public int Saves { get; private set; }
        public bool InTransaction => false;
        public Task<ITransactionScope> BeginAsync(CancellationToken ct, System.Data.IsolationLevel? isolation = null,
            bool joinExisting = true) => throw new NotSupportedException();
        public Task SaveAsync(CancellationToken ct)
        {
            Saves++;
            return Task.CompletedTask;
        }
        public Task<SaveOutcome> TrySaveAsync(CancellationToken ct, bool captureConcurrencyConflict = true) =>
            throw new NotSupportedException();
        public void Discard() => throw new NotSupportedException();
    }
}
