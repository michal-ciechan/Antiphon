using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// Standing Check seat start refusals over the in-memory <see cref="IStandingSpecialistSeatPolicyStore"/> (CARD-1729
/// Phase 9). The reconciliation, edit and delete cases stay on PostgreSQL in <see cref="StandingSpecialistSeatTests"/>.
/// </summary>
[Category("Unit")]
public sealed class StandingSpecialistSeatPolicyUnitTests
{
    [Test]
    [Arguments("feature")]
    [Arguments("routing")]
    [Arguments("suspended")]
    [Arguments("liveness")]
    public async Task Card0415_V22_start_intent_respects_current_owner_barriers(string barrier)
    {
        var settings = new DelegationSettings { CheckInterpreterAgentSlug = "primary-" + Guid.NewGuid().ToString("N") };
        var store = new InMemoryStandingSpecialistSeatPolicyStore();
        var owner = Owner(settings);
        store.Agents.Add(owner);
        (await StandingSpecialistSeatPolicy.StartRefusalAsync(store, owner, settings, true, CancellationToken.None)).ShouldBeNull();
        if (barrier == "feature") settings.CheckInterpreterEnabled = false;
        else if (barrier == "routing") store.Routings.Add(new() { Id = Guid.NewGuid(), AgentId = owner.Id, Enabled = false });
        else store.SupervisionStates.Add(new() { AgentId = owner.Id,
            Suspended = barrier == "suspended", LivenessLatchedAt = barrier == "liveness" ? DateTime.UtcNow : null });
        (await StandingSpecialistSeatPolicy.StartRefusalAsync(store, owner, settings, true, CancellationToken.None)).ShouldNotBeNull();
    }

    private static Agent Owner(DelegationSettings settings)
    {
        var owner = new Agent
        {
            Id = Guid.NewGuid(),
            Name = "check",
            Kind = AgentKind.ClaudeCode,
            ModelLevel = AgentModelLevel.Low,
            Slug = settings.CheckInterpreterAgentSlug,
            StandingSpecialistRole = AgentTaskRole.Check,
            AlwaysOn = true,
        };
        owner.StandingSpecialistOwnerId = owner.Id;
        return owner;
    }
}
