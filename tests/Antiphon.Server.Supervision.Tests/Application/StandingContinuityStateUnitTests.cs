using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// Standing continuity holds over the in-memory <see cref="IStandingContinuityStore"/> (CARD-1729 Phase 9). The hold's
/// survival across pruning, recreation and AlwaysOn changes stays on PostgreSQL in
/// <see cref="StandingContinuityAttentionTests"/>.
/// </summary>
[Category("Unit")]
public sealed class StandingContinuityStateUnitTests
{
    /// <summary>CARD-2781: the short text names every thing to compare and still fits the 199-character digest with its link.</summary>
    [Test]
    [Arguments(false, "runner, agent kind and working directory")]
    [Arguments(true, "runner, kind and working directory")]
    public void Incompatible_target_guidance_names_the_runner_within_the_digest(bool herdrHeld, string compared)
    {
        var state = new AgentSupervisionState
        {
            ContinuityHeldAt = DateTime.UnixEpoch, ContinuityReason = StandingContinuityReason.TargetIncompatible,
            HerdrFailureHeldAt = herdrHeld ? DateTime.UnixEpoch : null,
        };

        var guidance = Antiphon.Server.Application.Core.StandingRecovery.ContinuityGuidance(state);

        guidance.ShouldContain(compared);
        Antiphon.Server.Application.Core.StandingRecovery.AlertDetail(Guid.NewGuid(), guidance).Length.ShouldBeLessThan(200);
    }

    [Test]
    public async Task C561_hold_detail_is_clipped_to_the_evidence_column()
    {
        var (store, state) = Create(TimeProvider.System);
        var agentId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();

        await state.HoldAsync(agentId, sessionId, StandingContinuityReason.RepeatedResumeFailure, new string('d', 2000), default);

        var row = store.States.ShouldHaveSingleItem();
        row.ContinuityEvidence!.Length.ShouldBe(1000);
        row.ContinuityEvidence.ShouldEndWith("…");
        row.ContinuityEvidence.ShouldStartWith("Standing conversation");
        row.ContinuityEvidence.ShouldContain("RepeatedResumeFailure");
        var held = store.Incidents.ShouldHaveSingleItem();
        held.Kind.ShouldBe(AgentIncidentKind.StandingContinuityHeld);
        held.Message.ShouldBe(row.ContinuityEvidence);
        var heldAt = row.ContinuityHeldAt;

        await state.HoldAsync(agentId, sessionId, StandingContinuityReason.RepeatedResumeFailure, "short-detail", default);

        store.States.ShouldHaveSingleItem().ContinuityHeldAt.ShouldBe(heldAt);
        store.Incidents.Count.ShouldBe(1, "the same hold again writes no second incident");
    }

    [Test]
    public async Task A_changed_hold_keeps_its_first_time_records_one_incident_per_change_and_clears_the_restart()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.Zero));
        var (store, state) = Create(clock);
        var agentId = Guid.NewGuid();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        store.States.Add(new AgentSupervisionState { AgentId = agentId, NextRestartAt = clock.GetUtcNow().UtcDateTime.AddMinutes(5) });

        await state.HoldAsync(agentId, first, StandingContinuityReason.NativeSessionMissing, default);
        clock.Advance(TimeSpan.FromMinutes(3));
        await state.HoldAsync(agentId, second, StandingContinuityReason.TargetMissing, default);

        var row = store.States.ShouldHaveSingleItem();
        row.ContinuityHeldAt.ShouldBe(new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc));
        row.ContinuitySessionId.ShouldBe(second);
        row.ContinuityReason.ShouldBe(StandingContinuityReason.TargetMissing);
        row.NextRestartAt.ShouldBeNull();
        row.UpdatedAt.ShouldBe(new DateTime(2026, 12, 1, 8, 3, 0, DateTimeKind.Utc));
        store.Incidents.Select(i => i.SessionId).ShouldBe([first, second]);
        store.Saves.ShouldBe(2, "each hold is one save");

        StandingContinuityState.Clear(row);
        row.ContinuityHeldAt.ShouldBeNull();
        row.ContinuitySessionId.ShouldBeNull();
        row.ContinuityReason.ShouldBeNull();
        row.ContinuityEvidence.ShouldBeNull();
    }

    private static (InMemoryStandingContinuityStore Store, StandingContinuityState State) Create(TimeProvider clock)
    {
        var work = new InMemoryDatabase().OpenUnitOfWork();
        var store = new InMemoryStandingContinuityStore(work);
        return (store, new StandingContinuityState(store, work, clock));
    }
}
