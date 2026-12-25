using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9StandingContinuityStoreTests
{
    [Test]
    public async Task The_supervision_row_is_read_tracked_and_one_save_commits_the_staged_rows()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        var held = Agent("held");
        var fresh = Agent("fresh");
        await using (var seed = new AppDbContext(options))
        {
            seed.Agents.AddRange(held, fresh);
            seed.AgentSupervisionStates.Add(new AgentSupervisionState { AgentId = held.Id, UpdatedAt = DateTime.UnixEpoch });
            await seed.SaveChangesAsync();
        }

        await using var db = new AppDbContext(options);
        var store = new StandingContinuityStore(db);
        var found = (await store.FindSupervisionStateAsync(held.Id, default)).ShouldNotBeNull();
        db.Entry(found).State.ShouldBe(EntityState.Unchanged, "the hold edits the row it read");
        (await store.FindSupervisionStateAsync(fresh.Id, default)).ShouldBeNull();

        found.ContinuityReason = StandingContinuityReason.TargetMissing;
        store.AddSupervisionState(new AgentSupervisionState { AgentId = fresh.Id, ContinuityReason = StandingContinuityReason.OwnershipUnproven });
        store.AddIncident(new AgentIncident
        {
            Id = Guid.NewGuid(), AgentId = fresh.Id, Kind = AgentIncidentKind.StandingContinuityHeld,
            Severity = AlertSeverity.Info, Message = "held", CreatedAt = DateTime.UnixEpoch,
        });
        await new EfUnitOfWork(db).SaveAsync(default);

        await using var verify = new AppDbContext(options);
        (await verify.AgentSupervisionStates.SingleAsync(s => s.AgentId == held.Id)).ContinuityReason
            .ShouldBe(StandingContinuityReason.TargetMissing);
        (await verify.AgentSupervisionStates.SingleAsync(s => s.AgentId == fresh.Id)).ContinuityReason
            .ShouldBe(StandingContinuityReason.OwnershipUnproven);
        (await verify.AgentIncidents.CountAsync(i => i.AgentId == fresh.Id)).ShouldBe(1);
    }

    private static Agent Agent(string name) => new()
    {
        Id = Guid.NewGuid(), Name = name + Guid.NewGuid().ToString("N")[..6], Slug = name + Guid.NewGuid().ToString("N")[..6],
    };
}
