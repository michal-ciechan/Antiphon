using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9StandingSpecialistSeatPolicyStoreTests
{
    [Test]
    public async Task Seat_policy_reads_pair_the_owner_and_seat_and_only_the_enabled_relation_untracked()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var now = DateTime.UtcNow;
        var owner = Agent("owner");
        var seat = Agent("seat");
        var other = Agent("other");
        db.Agents.AddRange(owner, seat, other);
        db.AgentSupervisionStates.AddRange(
            new AgentSupervisionState { AgentId = owner.Id, Suspended = true },
            new AgentSupervisionState { AgentId = seat.Id },
            new AgentSupervisionState { AgentId = other.Id });
        db.StandingSpecialistRoutings.Add(new StandingSpecialistRouting
        {
            Id = Guid.NewGuid(), AgentId = owner.Id, Enabled = false, CandidatesJson = "[]",
        });
        var enabled = Candidate(owner.Id, seat.Id, enabled: true, now);
        var disabled = Candidate(owner.Id, other.Id, enabled: false, now);
        disabled.ModelLevel = AgentModelLevel.Low;
        db.StandingSpecialistCandidateStates.AddRange(enabled, disabled);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var store = new StandingSpecialistSeatPolicyStore(db);
        (await store.FindAgentAsync(owner.Id, default)).ShouldNotBeNull().Name.ShouldBe(owner.Name);
        (await store.FindAgentAsync(Guid.NewGuid(), default)).ShouldBeNull();
        (await store.ListSupervisionStatesAsync(owner.Id, seat.Id, default)).Select(s => s.AgentId)
            .OrderBy(id => id == seat.Id).ShouldBe([owner.Id, seat.Id]);
        (await store.FindRoutingAsync(owner.Id, default)).ShouldNotBeNull().Enabled.ShouldBeFalse();
        (await store.FindRoutingAsync(seat.Id, default)).ShouldBeNull();
        (await store.FindEnabledCandidateAsync(owner.Id, seat.Id, default)).ShouldNotBeNull().Id.ShouldBe(enabled.Id);
        (await store.FindEnabledCandidateAsync(owner.Id, other.Id, default)).ShouldBeNull("a disabled relation is no candidate");
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }

    private static Agent Agent(string name) => new()
    {
        Id = Guid.NewGuid(), Name = name + Guid.NewGuid().ToString("N")[..6], Slug = name + Guid.NewGuid().ToString("N")[..6],
    };

    private static StandingSpecialistCandidateState Candidate(Guid ownerId, Guid seatId, bool enabled, DateTime now) => new()
    {
        Id = Guid.NewGuid(), AgentId = ownerId, PhysicalAgentId = seatId,
        AgentKind = AgentKind.ClaudeCode, ModelLevel = AgentModelLevel.Medium,
        Enabled = enabled, DeclaredAt = now, UpdatedAt = now,
    };
}
