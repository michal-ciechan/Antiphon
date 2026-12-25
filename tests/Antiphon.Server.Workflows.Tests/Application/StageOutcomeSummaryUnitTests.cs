using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class StageOutcomeSummaryUnitTests
{
    [Test]
    public async Task hit_rate_excludes_skipped_failed_and_unreported()
    {
        var task = Guid.NewGuid();
        var at = DateTime.UtcNow;
        var service = CreateService(
            Row(task, OrchestrationStage.Verify, StageOutcomeKind.Found, at),
            Row(Guid.NewGuid(), OrchestrationStage.Verify, StageOutcomeKind.Clean, at.AddSeconds(1)),
            Row(Guid.NewGuid(), OrchestrationStage.Verify, StageOutcomeKind.Skipped, at.AddSeconds(2)),
            Row(Guid.NewGuid(), OrchestrationStage.Verify, StageOutcomeKind.Failed, at.AddSeconds(3)),
            Row(Guid.NewGuid(), OrchestrationStage.Verify, StageOutcomeKind.Unreported, at.AddSeconds(4)));

        var dto = await service.ListAsync(null, null, "Verify", null, latestOnly: true, CancellationToken.None);

        var row = dto.Summary.ShouldHaveSingleItem();
        row.Runs.ShouldBe(5);
        row.Found.ShouldBe(1);
        row.Clean.ShouldBe(1);
        row.Skipped.ShouldBe(1);
        row.Failed.ShouldBe(1);
        row.Unreported.ShouldBe(1);
        row.HitPercent.ShouldBe(50.0m);
        dto.Rows.Count.ShouldBe(5);
    }

    [Test]
    public async Task latest_per_task_stage_keeps_the_override_only()
    {
        var task = Guid.NewGuid();
        var first = Row(task, OrchestrationStage.Review, StageOutcomeKind.Clean, DateTime.UtcNow.AddMinutes(-5),
            source: StageOutcomeSource.Delegate, cost: 7.48m);
        var overrideRow = Row(task, OrchestrationStage.Review, StageOutcomeKind.Found, DateTime.UtcNow,
            source: StageOutcomeSource.Orchestrator, cost: 0m, supersedes: first.Id);
        var service = CreateService(first, overrideRow);

        var latest = await service.ListAsync(null, null, null, null, latestOnly: true, CancellationToken.None);
        latest.Rows.ShouldHaveSingleItem();
        latest.Rows[0].Id.ShouldBe(overrideRow.Id);
        latest.Rows[0].Outcome.ShouldBe(StageOutcomeKind.Found);
        latest.Summary.ShouldHaveSingleItem().HitPercent.ShouldBe(100.0m);

        var all = await service.ListAsync(null, null, null, null, latestOnly: false, CancellationToken.None);
        all.Rows.Count.ShouldBe(2);
        all.Summary.ShouldHaveSingleItem().HitPercent.ShouldBe(50.0m);
    }

    [Test]
    public async Task usd_spent_includes_resolution_cost_and_usd_per_finding_is_null_when_none_found()
    {
        var rebase = Row(Guid.NewGuid(), OrchestrationStage.Rebase, StageOutcomeKind.Found, DateTime.UtcNow);
        rebase.ResolutionCostUsd = 2.51m;
        var service = CreateService(
            rebase,
            Row(Guid.NewGuid(), OrchestrationStage.Rebase, StageOutcomeKind.Clean, DateTime.UtcNow.AddSeconds(1)),
            Row(Guid.NewGuid(), OrchestrationStage.Verify, StageOutcomeKind.Clean, DateTime.UtcNow.AddSeconds(2)));

        var dto = await service.ListAsync(null, null, null, null, latestOnly: true, CancellationToken.None);
        var rebaseSummary = dto.Summary.Single(s => s.Stage == OrchestrationStage.Rebase);
        rebaseSummary.UsdSpent.ShouldBe(2.51m);
        rebaseSummary.UsdPerFinding.ShouldBe(2.51m);
        rebaseSummary.HitPercent.ShouldBe(50.0m);
        dto.Summary.Single(s => s.Stage == OrchestrationStage.Verify).UsdPerFinding.ShouldBeNull();
        dto.Summary.Single(s => s.Stage == OrchestrationStage.Verify).HitPercent.ShouldBe(0.0m);
    }

    [Test]
    public async Task an_unknown_stage_name_is_422()
    {
        var service = CreateService();
        var error = await Should.ThrowAsync<ValidationException>(() =>
            service.ListAsync(null, null, "PlanReview", null, true, CancellationToken.None));
        error.StatusCode.ShouldBe(422);
        error.Errors.ShouldContainKey("stage");
    }

    private static StageOutcome Row(
        Guid subject,
        OrchestrationStage stage,
        StageOutcomeKind outcome,
        DateTime at,
        StageOutcomeSource source = StageOutcomeSource.Server,
        decimal? cost = null,
        Guid? supersedes = null) => new()
    {
        Id = Guid.NewGuid(),
        Stage = stage,
        Outcome = outcome,
        Source = source,
        SubjectTaskId = subject,
        CostUsd = cost,
        DurationSeconds = 6,
        Detail = "",
        SupersedesId = supersedes,
        RecordedAt = DateTime.SpecifyKind(at, DateTimeKind.Utc),
    };

    private static StageOutcomeService CreateService(params StageOutcome[] rows)
    {
        var work = new InMemoryDatabase().OpenUnitOfWork();
        return new StageOutcomeService(new SummaryStore(rows), work, new InMemoryRowLocks(work));
    }

    private sealed class SummaryStore(IReadOnlyList<StageOutcome> rows) : IStageOutcomeStore
    {
        public Task<IReadOnlyList<StageOutcome>> ListAsync(DateTime? since, DateTime? until,
            OrchestrationStage? stage, Guid? cardId, bool activeOnly, CancellationToken ct)
        {
            var source = activeOnly ? StageOutcomeService.ActiveLeaves(rows) : rows;
            IReadOnlyList<StageOutcome> selected = source.Where(o =>
                    (since is null || o.RecordedAt >= since) && (until is null || o.RecordedAt <= until)
                    && (stage is null || o.Stage == stage) && (cardId is null || o.CardId == cardId))
                .OrderBy(o => o.RecordedAt).ThenBy(o => o.Id).ToList();
            return Task.FromResult(selected);
        }

        public Task<AgentTask?> FindTaskAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task ReloadTaskAsync(AgentTask task, CancellationToken ct) => throw new NotSupportedException();
        public Task<AgentTask?> ReadTaskAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<StageOutcome?> FindPredecessorAsync(Guid taskId, OrchestrationStage stage, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<StageOutcome?> FindMergeFindingAsync(Guid parentId, CancellationToken ct) => throw new NotSupportedException();
        public void AddFinding(StageOutcome outcome, AgentTaskEvent audit) => throw new NotSupportedException();
    }
}
