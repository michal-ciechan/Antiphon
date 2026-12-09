using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// CARD-1729 Phase 9, round (d) batch g03: the agent store's row lock and the specialist disqualify update.
/// </summary>
[Category("Integration")]
public sealed class Phase9AgentStoreTests
{
    [Test]
    public async Task Agent_row_lock_waits_and_disqualify_keeps_a_quarantined_row()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        var at = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        var agent = Agent("owner", at);
        var quarantined = Candidate(agent.Id, AgentKind.ClaudeCode, StandingSpecialistCandidateStatus.Quarantined, at);
        var qualified = Candidate(agent.Id, AgentKind.Codex, StandingSpecialistCandidateStatus.Qualified, at);
        await using (var seed = new AppDbContext(options))
        {
            seed.AddRange(agent, quarantined, qualified);
            await seed.SaveChangesAsync();
        }

        await using var held = new AppDbContext(options);
        await using var waiting = new AppDbContext(options);
        var heldStore = new AgentStore(held);
        var first = await new EfUnitOfWork(held).BeginAsync(CancellationToken.None, joinExisting: false);
        (await heldStore.LockAgentTrackedAsync(agent.Id, CancellationToken.None))!.Id.ShouldBe(agent.Id);
        var rowWait = new AgentStore(waiting).LockAgentTrackedAsync(agent.Id, CancellationToken.None);
        await Task.Delay(300);
        rowWait.IsCompleted.ShouldBeFalse("SELECT * FOR UPDATE waits for the first transaction");

        await heldStore.DisqualifySpecialistCandidatesAsync(agent.Id, CancellationToken.None);
        await first.CommitAsync(CancellationToken.None);
        (await rowWait)!.Id.ShouldBe(agent.Id);
        await first.DisposeAsync();

        await using var verify = new AppDbContext(options);
        var rows = await verify.StandingSpecialistCandidateStates.AsNoTracking()
            .Where(c => c.PhysicalAgentId == agent.Id)
            .ToListAsync();
        rows.Single(c => c.Id == quarantined.Id).Status.ShouldBe(StandingSpecialistCandidateStatus.Quarantined);
        rows.Single(c => c.Id == quarantined.Id).QualifiedAt.ShouldBeNull();
        rows.Single(c => c.Id == qualified.Id).Status.ShouldBe(StandingSpecialistCandidateStatus.Unqualified);
        rows.Single(c => c.Id == qualified.Id).QualifiedAt.ShouldBeNull();
    }

    private static Agent Agent(string name, DateTime created) => new()
    {
        Id = Guid.NewGuid(),
        Name = name + Guid.NewGuid().ToString("N")[..6],
        Slug = name + Guid.NewGuid().ToString("N")[..6],
        CreatedAt = created,
    };

    private static StandingSpecialistCandidateState Candidate(
        Guid agentId, AgentKind kind, StandingSpecialistCandidateStatus status, DateTime at) => new()
    {
        Id = Guid.NewGuid(),
        AgentId = agentId,
        AgentKind = kind,
        PhysicalAgentId = agentId,
        Status = status,
        QualifiedAt = at,
        DeclaredAt = at,
        UpdatedAt = at,
    };
}
