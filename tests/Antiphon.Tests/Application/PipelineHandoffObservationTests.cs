using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class PipelineHandoffObservationTests
{
    [Test]
    public Task UnexplainedWaitSurvivesLaterConsumedRecord() => UnexplainedWaitSurvivesLaterConsumedRecordCase();

    internal static async Task UnexplainedWaitSurvivesLaterConsumedRecordCase()
    {
        var fixture = new ObservationFixture();
        await fixture.RecordAsync("eligible", "ready", 0);
        fixture.Clock.Advance(TimeSpan.FromMinutes(15) + TimeSpan.FromMilliseconds(1));
        (await fixture.ReadAsync()).UnexplainedWaitRequiresInvestigation.ShouldBeTrue("unexplained-over-15m");
        await fixture.RecordAsync("consumed", "later record", 1);
        (await fixture.ReadAsync()).UnexplainedWaitRequiresInvestigation.ShouldBeTrue("later-consumed-record-keeps-investigation");
    }

    [Test]
    public Task OverdueNextObservationIsFlagged() => OverdueNextObservationIsFlaggedCase();

    internal static async Task OverdueNextObservationIsFlaggedCase()
    {
        var fixture = new ObservationFixture();
        await fixture.RecordAsync("dependency", "waiting on a blocker", 0);
        (await fixture.ReadAsync()).UnexplainedWaitRequiresInvestigation.ShouldBeFalse("future-observation");
        fixture.Clock.Advance(TimeSpan.FromMinutes(5));
        (await fixture.ReadAsync()).UnexplainedWaitRequiresInvestigation.ShouldBeFalse("exact-due-is-not-overdue");
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(1));
        (await fixture.ReadAsync()).UnexplainedWaitRequiresInvestigation.ShouldBeTrue("overdue-next-observation");
    }

    [Test]
    public Task ReeligibilityUsesLatestEligibility() => ReeligibilityUsesLatestEligibilityCase();

    internal static async Task ReeligibilityUsesLatestEligibilityCase()
    {
        var fixture = new ObservationFixture();
        var first = await fixture.RecordAsync("eligible", "first window", 0);
        fixture.Clock.Advance(TimeSpan.FromMinutes(10));
        await fixture.RecordAsync("dependency", "held", 1);
        fixture.Clock.Advance(TimeSpan.FromMinutes(10));
        var again = await fixture.RecordAsync("eligible", "second window", 2);
        var latest = again.Action.EligibleAt.ShouldNotBeNull();
        latest.ShouldBeGreaterThan(first.Action.EligibleAt!.Value, "held-then-eligible-starts-a-new-window");
        fixture.AttachChild(again.Action, latest.AddMinutes(1));
        (await fixture.ReadAsync()).RequestedWithinFiveMinutes.ShouldBe(true, "reeligibility-five-minute-window");
    }

    private sealed class ObservationFixture
    {
        private readonly ObservationStore _store;
        private readonly PipelineHandoffActionService _service;
        private readonly AgentTask _predecessor;
        private readonly AgentTaskEvent _settlement;

        public ObservationFixture()
        {
            var database = new InMemoryDatabase();
            var unitOfWork = database.OpenUnitOfWork();
            _store = new ObservationStore(unitOfWork);
            _service = new PipelineHandoffActionService(_store, unitOfWork, new InMemoryRowLocks(unitOfWork), Clock);
            var now = Clock.GetUtcNow().UtcDateTime;
            _predecessor = new AgentTask
            {
                Id = Guid.NewGuid(), Status = AgentTaskStatus.Succeeded, NextStage = PipelineHandoffKind.Plan,
                CompletedAt = now, Title = "predecessor", Goal = "predecessor", WorkingDirectory = "",
            };
            _settlement = new AgentTaskEvent
            {
                Id = Guid.NewGuid(), AgentTaskId = _predecessor.Id, Type = AgentTaskEventType.Completed, At = now,
            };
            _store.Tasks.Insert(_predecessor);
            _store.Events.Insert(_settlement);
        }

        public FakeTimeProvider Clock { get; } = new();

        public Task<PipelineHandoffActionDto> RecordAsync(string reason, string detail, long sequence) =>
            _service.RecordAsync(_predecessor.Id, new PipelineHandoffActionRequest(
                _predecessor.Attempt, _settlement.Id, AgentTaskRole.Plan, sequence, reason, detail,
                reason == "dependency" ? Clock.GetUtcNow().UtcDateTime.AddMinutes(5) : null), "operator", default);

        public async Task<PipelineHandoffActionDto> ReadAsync() =>
            (await _service.GetAsync(_predecessor.Id, default)).Single();

        public void AttachChild(PipelineHandoffAction action, DateTime createdAt)
        {
            var child = new AgentTask
            {
                Id = Guid.NewGuid(), Role = action.NextStage, CreatedAt = createdAt,
                Title = "child", Goal = "child", WorkingDirectory = "",
            };
            _store.Tasks.Insert(child);
            action.ChildTaskId = child.Id;
            _store.Actions.Update(action).ShouldBeTrue();
        }
    }

    // These cases use one scope and no workflow or delivery receipt. Unsupported lookups fail
    // the test so it cannot silently rely on behavior this fixture does not model.
    private sealed class ObservationStore : IPipelineHandoffActionStore
    {
        private PipelineHandoffAction? _tracked;
        private readonly List<PipelineHandoffObservation> _pending = [];
        private readonly InMemoryRows<PipelineHandoffObservation> _observations;

        public ObservationStore(InMemoryUnitOfWork unitOfWork)
        {
            var db = unitOfWork.Database;
            Tasks = db.Table(new InMemoryRows<AgentTask>(t => t.Id), t => t.Id);
            Events = db.Table(new InMemoryRows<AgentTaskEvent>(e => e.Id), e => e.Id);
            Actions = db.Table(new InMemoryRows<PipelineHandoffAction>(a => a.Id), a => a.Id);
            _observations = db.Table(new InMemoryRows<PipelineHandoffObservation>(o => o.Id), o => o.Id);
            unitOfWork.Participate(Flush, Discard);
        }

        public InMemoryRows<AgentTask> Tasks { get; }
        public InMemoryRows<AgentTaskEvent> Events { get; }
        public InMemoryRows<PipelineHandoffAction> Actions { get; }

        private void Flush()
        {
            if (_tracked is { } action && !Actions.Update(action)) Actions.Insert(action);
            foreach (var observation in _pending) _observations.Insert(observation);
            Discard();
        }

        private void Discard()
        {
            _tracked = null;
            _pending.Clear();
        }

        public Task<AgentTask?> FindTaskAsync(Guid id, CancellationToken ct) =>
            Task.FromResult(Tasks.FirstOrDefault(t => t.Id == id));

        public Task<AgentTask> ReadTaskAsync(Guid predecessorId, CancellationToken ct) =>
            Task.FromResult(Tasks.Snapshot().Single(t => t.Id == predecessorId));

        public Task<AgentTaskEvent?> FindSettlementAsync(Guid predecessorId, Guid eventId, DateTime? completedAt, CancellationToken ct) =>
            Task.FromResult(Events.FirstOrDefault(e => e.AgentTaskId == predecessorId && e.Id == eventId
                && e.At == completedAt && e.Type == AgentTaskEventType.Completed));

        public Task<string?> SuccessorFenceReasonAsync(AgentTask current, CancellationToken ct) =>
            current.CeilingHoldEpisodeId is null ? Task.FromResult<string?>(null) : throw new NotSupportedException();

        public Task<PipelineHandoffAction?> FindTrackedActionAsync(Guid predecessorId, PipelineHandoffActionRequest request, CancellationToken ct) =>
            Task.FromResult(_tracked = Actions.Snapshot().SingleOrDefault(a => a.PredecessorTaskId == predecessorId
                && a.Attempt == request.Attempt && a.SettlementEventId == request.SettlementEventId
                && a.NextStage == request.NextStage && a.WorkflowRunId == request.WorkflowRunId
                && a.PipelineDefinitionRevisionId == request.PipelineDefinitionRevisionId
                && a.CurrentStageId == request.CurrentStageId && a.WorkflowUpdatedAt == request.WorkflowUpdatedAt));

        public Task ReloadAsync(PipelineHandoffAction action, CancellationToken ct)
        {
            // The only writer is this scope, and its action was copied from storage immediately before locking.
            return Task.CompletedTask;
        }

        public async Task<PipelineHandoffObservation?> FindLatestObservationAsync(Guid actionId, CancellationToken ct) =>
            (await ListObservationsAsync(actionId, ct)).LastOrDefault();

        public void TrackNewAction(PipelineHandoffAction action) => _tracked = action;

        public void AddObservation(PipelineHandoffObservation observation) => _pending.Add(observation);

        public Task<bool> TaskExistsAsync(Guid predecessorId, CancellationToken ct) =>
            Task.FromResult(Tasks.Any(t => t.Id == predecessorId));

        public Task<List<PipelineHandoffAction>> ListActionsAsync(Guid predecessorId, CancellationToken ct) =>
            Task.FromResult(Actions.Snapshot().Where(a => a.PredecessorTaskId == predecessorId)
                .OrderBy(a => a.CreatedAt).ThenBy(a => a.Id).ToList());

        public Task<PipelineHandoffAction> ReadActionAsync(Guid actionId, CancellationToken ct) =>
            Task.FromResult(Actions.Snapshot().Single(a => a.Id == actionId));

        public Task<List<PipelineHandoffObservation>> ListObservationsAsync(Guid actionId, CancellationToken ct) =>
            Task.FromResult(_observations.Snapshot().Where(o => o.ActionId == actionId).OrderBy(o => o.Sequence).ToList());

        public Task<PipelineHandoffAction?> FindActionAsync(Guid predecessorId, Guid actionId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<PipelineHandoffAction> ReadTrackedActionAsync(Guid actionId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<long?> MaxSequenceAsync(Guid actionId, CancellationToken ct) => throw new NotSupportedException();

        public Task<Card?> FindCardAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();

        public Task<CardWorkflowRun?> FindWorkflowAsync(Guid runId, CancellationToken ct) => throw new NotSupportedException();

        public Task<AgentTaskLandNotification?> FindNotificationAsync(Guid id, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<SessionQueuedMessage?> FindQueueAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();

        public Task<DateTime> ReadGenerationAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();

        public Task<TranscriptEntry?> FindReceiptPromptAsync(Guid sessionId, AgentTaskLandNotification note,
            SessionQueuedMessage queue, long receiptSequence, CancellationToken ct) => throw new NotSupportedException();
    }
}
