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
