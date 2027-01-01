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

    [Test]
    public async Task Check_run_keeps_the_first_valid_reading_line()
    {
        var db = new InMemoryDatabase();
        var unitOfWork = db.OpenUnitOfWork();
        var seat = new Agent
        {
            Id = Guid.NewGuid(), Name = "check", Slug = CheckSpec.Slug, Kind = AgentKind.ClaudeCode,
            ModelLevel = AgentModelLevel.Low, WorkingDirectory = "",
        };
        var inner = new InMemorySpecialistTaskStore(unitOfWork, seat);
        var reading = "On track: the parser work is still in progress.";
        var whole = reading
            + "\nThis concludes the final comprehensive session of Antiphon CHECK bundle interpretations.\n"
            + "[antiphon-report:aaaaaaaa done]\n[antiphon-task:bbbbbbbb]\n";
        var runner = new SpecialistTaskRunner(new SettlingStore(inner, whole), unitOfWork, new InMemorySetBasedWriter(db),
            TimeProvider.System, NullLogger.Instance);

        var check = await runner.RunAsync(CheckSpec, "title", "goal", TimeSpan.FromSeconds(5), 3,
            _ => Task.FromResult<Agent?>(seat), CancellationToken.None);
        check.Outcome.ShouldBe(SpecialistRunOutcome.Succeeded);
        check.Result.ShouldBe(reading);

        var distill = await runner.RunAsync(Spec, "title", "goal", TimeSpan.FromSeconds(5), 3,
            _ => Task.FromResult<Agent?>(seat), CancellationToken.None);
        distill.Outcome.ShouldBe(SpecialistRunOutcome.Succeeded);
        distill.Result.ShouldBe(whole);
    }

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

    private static readonly SpecialistSpec CheckSpec = new(AgentTaskRole.Check, "check", "", "", "", "", "",
        AgentIncidentKind.CheckInterpreterUnavailable, "check interpreter");

    /// <summary>The queued run is settled on the first read, so the poll does not wait.</summary>
    private sealed class SettlingStore(InMemorySpecialistTaskStore inner, string result) : ISpecialistTaskStore
    {
        public Task<Agent?> FindAgentBySlugAsync(string slug, CancellationToken ct) => inner.FindAgentBySlugAsync(slug, ct);
        public Task<Agent?> FindAgentAsync(Guid? id, CancellationToken ct) => inner.FindAgentAsync(id, ct);

        public Task<AgentTask?> FindTaskAsync(Guid id, CancellationToken ct)
        {
            var row = inner.Tasks.FirstOrDefault(t => t.Id == id);
            if (row is { Status: AgentTaskStatus.Queued })
            {
                row.Status = AgentTaskStatus.Succeeded;
                row.Result = result;
                row.CostUsd = 0.01m;
            }
            return Task.FromResult(row);
        }

        public Task<int> CountPendingAsync(Guid agentId, AgentTaskRole role, CancellationToken ct) =>
            inner.CountPendingAsync(agentId, role, ct);
        public Task<bool> ClosesSeatAsync(Guid agentId, CancellationToken ct) => Task.FromResult(false);
        public Task<AgentSession?> FindSessionAsync(Guid id, CancellationToken ct) => inner.FindSessionAsync(id, ct);
        public void AddRun(AgentTask task, AgentTaskEvent created) => inner.AddRun(task, created);
        public void DetachRun(AgentTask task, AgentTaskEvent created) => inner.DetachRun(task, created);
        public Task<bool> HasIncidentSinceAsync(Guid agentId, AgentIncidentKind kind, DateTime since, CancellationToken ct) =>
            Task.FromResult(false);
        public void AddIncident(AgentIncident incident) { }
    }

    private static (SpecialistTaskRunner Runner, InMemorySpecialistTaskStore Store) CreateRunner(
        TimeProvider clock, IModelAvailability availability)
    {
        var db = new InMemoryDatabase();
        var unitOfWork = db.OpenUnitOfWork();
        var store = new InMemorySpecialistTaskStore(unitOfWork, new Agent
        {
            Id = Guid.NewGuid(), Name = "Distill", Slug = Spec.Slug, Kind = AgentKind.ClaudeCode,
            ModelLevel = AgentModelLevel.Low, WorkingDirectory = "",
        });
        return (new SpecialistTaskRunner(store, unitOfWork, new InMemorySetBasedWriter(db), clock,
            NullLogger.Instance, modelAvailability: availability), store);
    }
}
