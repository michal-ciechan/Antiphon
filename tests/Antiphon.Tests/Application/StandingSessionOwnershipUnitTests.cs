using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// Ownership proof decisions over the in-memory <see cref="IStandingSessionOwnershipStore"/> (CARD-1729 Phase 9).
/// The end-to-end start refusal stays on PostgreSQL in <see cref="StandingSessionOwnershipTests"/>.
/// </summary>
[Category("Unit")]
public sealed class StandingSessionOwnershipUnitTests
{
    [Test]
    public async Task A_stamp_wins_unless_another_agent_points_at_the_session()
    {
        var store = new InMemoryStandingSessionOwnershipStore();
        var owner = Guid.NewGuid();
        var session = Session(stamped: owner);
        var ownership = new StandingSessionOwnership(store);

        (await ownership.ResolveAsync(session, default)).ShouldBe((owner, "Stamped"));
        store.Pointers[session.Id.ToString("D")] = [new(owner, false)];
        (await ownership.ResolveAsync(session, default)).ShouldBe((owner, "Stamped"));
        store.Pointers[session.Id.ToString("D")].Add(new(Guid.NewGuid(), false));
        (await ownership.ResolveAsync(session, default)).ShouldBe((null, "Conflicting"));
        (await ownership.ResolveAsync(Session(stamped: owner, card: true), default)).ShouldBe((null, "Ineligible"));
    }

    [Test]
    public async Task Legacy_evidence_must_name_one_owner_and_no_pool_pointer()
    {
        var store = new InMemoryStandingSessionOwnershipStore();
        var owner = Guid.NewGuid();
        var session = Session(stamped: null);
        var ownership = new StandingSessionOwnership(store);

        (await ownership.ResolveAsync(session, default)).ShouldBe((null, "Unproven"));
        store.ExecutionOwners[session.Id] = [owner, owner];
        store.IncidentOwners[session.Id] = [owner];
        (await ownership.ResolveAsync(session, default)).ShouldBe((owner, "Legacy"));
        store.Pointers[session.Id.ToString("D")] = [new(owner, true)];
        (await ownership.ResolveAsync(session, default)).ShouldBe((null, "Unproven"), "a pool pointer never proves ownership");
        store.Pointers.Clear();
        store.IncidentOwners[session.Id].Add(Guid.NewGuid());
        (await ownership.ResolveAsync(session, default)).ShouldBe((null, "Conflicting"));
    }

    [Test]
    public async Task Require_refuses_another_agents_stamp_and_unproven_history()
    {
        var store = new InMemoryStandingSessionOwnershipStore();
        var agent = new Agent { Id = Guid.NewGuid(), Name = "standing" };
        var ownership = new StandingSessionOwnership(store);

        (await Should.ThrowAsync<ConflictException>(() => ownership.RequireAsync(agent, Session(Guid.NewGuid()), default)))
            .Code.ShouldBe("standing_resume_not_owned");
        (await Should.ThrowAsync<ConflictException>(() => ownership.RequireAsync(agent, Session(null), default)))
            .Code.ShouldBe("standing_resume_owner_unproven");
        await ownership.RequireAsync(agent, Session(agent.Id), default);
    }

    private static AgentSession Session(Guid? stamped, bool card = false) => new()
    {
        Id = Guid.NewGuid(),
        AgentKind = AgentKind.ClaudeCode,
        Status = SessionStatus.Stopped,
        StandingAgentId = stamped,
        CardId = card ? Guid.NewGuid() : null,
    };
}
