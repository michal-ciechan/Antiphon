using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class SpecialistTaskRunnerDecisionTests
{
    [Test]
    public Task Hold_appearing_after_ensure_is_rechecked() => Hold_appearing_after_ensure_is_recheckedCase();

    internal static async Task Hold_appearing_after_ensure_is_recheckedCase()
    {
        var clock = new FakeTimeProvider();
        var availability = new SpecialistTaskRunnerDeadlineTests.SwitchingAvailability();
        var (runner, store) = CreateRunner(clock, availability);
        var result = await runner.RunWithPolicyAsync(Spec, "title", "goal", 3,
            _ =>
            {
                availability.Held = true;
                return Task.FromResult<Agent?>(store.Seat);
            },
            new(clock.GetUtcNow().AddSeconds(45)), default);
        result.Outcome.ShouldBe(SpecialistRunOutcome.Held);
        result.RunTaskId.ShouldBeNull();
        availability.Calls.ShouldBe(2);
        store.Tasks.Snapshot().ShouldBeEmpty();
    }

    [Test]
    public Task Expired_ensure_return_does_not_create_work() => Expired_ensure_return_does_not_create_workCase();

    internal static async Task Expired_ensure_return_does_not_create_workCase()
    {
        var clock = new FakeTimeProvider();
        var (runner, store) = CreateRunner(clock, new SpecialistTaskRunnerDeadlineTests.SwitchingAvailability());
        var result = await runner.RunWithPolicyAsync(Spec, "title", "goal", 3,
            _ =>
            {
                clock.Advance(TimeSpan.FromSeconds(45));
                return Task.FromResult<Agent?>(store.Seat);
            },
            new(clock.GetUtcNow().AddSeconds(45)), default);
        result.Outcome.ShouldBe(SpecialistRunOutcome.Expired);
        result.RunTaskId.ShouldBeNull();
        result.ExpiryPhase.ShouldBe("provision");
        store.Tasks.Snapshot().ShouldBeEmpty();
    }

    private static readonly SpecialistSpec Spec = new(AgentTaskRole.Distill, "distill", "", "", "", "", "",
        AgentIncidentKind.CheckInterpreterUnavailable, "Distill");

    private static (SpecialistTaskRunner Runner, DecisionStore Store) CreateRunner(
        TimeProvider clock, IModelAvailability availability)
    {
        var db = new InMemoryDatabase();
        var unitOfWork = db.OpenUnitOfWork();
        var store = new DecisionStore(unitOfWork);
        return (new SpecialistTaskRunner(store, unitOfWork, new InMemorySetBasedWriter(db), clock,
            NullLogger.Instance, modelAvailability: availability), store);
    }

    internal sealed class DecisionStore : ISpecialistTaskStore
    {
        private AgentTask? _pending;

        public DecisionStore(InMemoryUnitOfWork unitOfWork, Agent? seat = null)
        {
            Seat = seat ?? new Agent
            {
                Id = Guid.NewGuid(), Name = "Distill", Slug = Spec.Slug, Kind = AgentKind.ClaudeCode,
                ModelLevel = AgentModelLevel.Low, WorkingDirectory = "",
            };
            Tasks = unitOfWork.Database.Table(new InMemoryRows<AgentTask>(t => t.Id), t => t.Id);
            unitOfWork.Participate(() =>
            {
                if (_pending is { } task) Tasks.Insert(task);
                _pending = null;
            }, () => _pending = null);
        }

        public Agent Seat { get; }

        public InMemoryRows<AgentTask> Tasks { get; }

        public Task<Agent?> FindAgentBySlugAsync(string slug, CancellationToken ct) =>
            Task.FromResult<Agent?>(slug == Seat.Slug ? Seat : null);

        public Task<Agent?> FindAgentAsync(Guid? id, CancellationToken ct) =>
            Task.FromResult<Agent?>(id == Seat.Id ? Seat : null);

        public Task<AgentTask?> FindTaskAsync(Guid id, CancellationToken ct) =>
            Task.FromResult(Tasks.FirstOrDefault(t => t.Id == id));

        public Task<int> CountPendingAsync(Guid agentId, AgentTaskRole role, CancellationToken ct) =>
            Task.FromResult(Tasks.Snapshot().Count(t => t.AgentId == agentId && t.Role == role
                && t.Status is AgentTaskStatus.Queued or AgentTaskStatus.Dispatched or AgentTaskStatus.Working));

        public Task<AgentSession?> FindSessionAsync(Guid id, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<bool> ClosesSeatAsync(Guid agentId, CancellationToken ct) =>
            throw new NotSupportedException();

        public void AddRun(AgentTask task, AgentTaskEvent created) => _pending = task;
        public void DetachRun(AgentTask task, AgentTaskEvent created) => _pending = null;

        public Task<bool> HasIncidentSinceAsync(Guid agentId, AgentIncidentKind kind, DateTime since, CancellationToken ct) =>
            throw new NotSupportedException();

        public void AddIncident(AgentIncident incident) => throw new NotSupportedException();
    }
}
