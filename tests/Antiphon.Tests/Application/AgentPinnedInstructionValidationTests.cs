using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers;
using Antiphon.Tests.TestHelpers.Ports;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class AgentPinnedInstructionValidationTests
{
    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("x")]
    public async Task V02_empty_and_short_text(string? text)
    {
        var world = new World();
        var agent = world.Agent;
        if (string.IsNullOrEmpty(text))
        {
            await Should.ThrowAsync<ValidationException>(() =>
                world.Service.CaptureAsync(
                    agent.Id,
                    new CapturePinnedInstructionRequest(Guid.NewGuid(), 0, text!),
                    world.Operator,
                    CancellationToken.None));
            world.Store.Pins.Snapshot().Count(p => p.AgentId == agent.Id).ShouldBe(0);
            return;
        }

        var captured = await world.Service.CaptureAsync(
            agent.Id,
            new CapturePinnedInstructionRequest(Guid.NewGuid(), 0, text),
            world.Operator,
            CancellationToken.None);
        captured.Set.Pins[0].Text.ShouldBe("x");
    }

    [Test]
    public async Task V02_length_and_control_and_provenance_boundaries()
    {
        var world = new World();
        var agent = world.Agent;
        var ok = new string('a', 500);
        (await world.Service.CaptureAsync(
            agent.Id,
            new CapturePinnedInstructionRequest(Guid.NewGuid(), 0, ok),
            world.Operator,
            CancellationToken.None)).Set.Pins[0].Text.Length.ShouldBe(500);

        await Should.ThrowAsync<ValidationException>(() =>
            world.Service.CaptureAsync(
                agent.Id,
                new CapturePinnedInstructionRequest(Guid.NewGuid(), 1, new string('a', 501)),
                world.Operator,
                CancellationToken.None));
        await Should.ThrowAsync<ValidationException>(() =>
            world.Service.CaptureAsync(
                agent.Id,
                new CapturePinnedInstructionRequest(Guid.NewGuid(), 1, "ok\0"),
                world.Operator,
                CancellationToken.None));
        await Should.ThrowAsync<ValidationException>(() =>
            world.Service.CaptureAsync(
                agent.Id,
                new CapturePinnedInstructionRequest(Guid.NewGuid(), 1, "ok\x1b"),
                world.Operator,
                CancellationToken.None));
        await Should.ThrowAsync<ValidationException>(() =>
            world.Service.CaptureAsync(
                agent.Id,
                new CapturePinnedInstructionRequest(Guid.NewGuid(), 1, "ok", new string('n', 65), "k"),
                world.Operator,
                CancellationToken.None));
        await Should.ThrowAsync<ValidationException>(() =>
            world.Service.CaptureAsync(
                agent.Id,
                new CapturePinnedInstructionRequest(Guid.NewGuid(), 1, "ok", "n", new string('k', 201)),
                world.Operator,
                CancellationToken.None));
        await Should.ThrowAsync<ValidationException>(() =>
            world.Service.CaptureAsync(
                agent.Id,
                new CapturePinnedInstructionRequest(Guid.NewGuid(), 1, "ok", SourceRef: new string('r', 201)),
                world.Operator,
                CancellationToken.None));

        world.Store.Pins.Snapshot().Count(p => p.AgentId == agent.Id).ShouldBe(1);
        world.Store.States.Snapshot().Single(s => s.AgentId == agent.Id).Revision.ShouldBe(1);
    }

    private sealed class World
    {
        public World()
        {
            var unitOfWork = new InMemoryDatabase().OpenUnitOfWork();
            Store = new InMemoryAgentPinnedInstructionStore(unitOfWork);
            Store.Agents.Insert(Agent);
            Service = new AgentPinnedInstructionService(Store, unitOfWork, new InMemoryRowLocks(unitOfWork),
                new MockEventBus(), TimeProvider.System, new NoOpAgentPinnedInstructionReconciler());
        }

        public Agent Agent { get; } = new()
        {
            Id = Guid.NewGuid(),
            Name = "pin-validation",
            Slug = "pin-validation",
            Kind = AgentKind.ClaudeCode,
            WorkingDirectory = @"D:\src\pins",
        };

        public PinPrincipal Operator { get; } = PinPrincipal.Operator(Guid.NewGuid());
        public InMemoryAgentPinnedInstructionStore Store { get; }
        public AgentPinnedInstructionService Service { get; }
    }
}
