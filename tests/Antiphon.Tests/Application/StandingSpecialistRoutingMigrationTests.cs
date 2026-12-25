using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
public class StandingSpecialistRoutingMigrationTests
{
    [Test]
    [Arguments("routing")]
    [Arguments("pair")]
    [Arguments("physical")]
    public async Task Card0415_V25_real_unique_indexes_refuse_duplicate_owner_pair_or_active_seat(string duplicate)
    {
        await using var h = await StandingSpecialistRoutingHttpTests.Harness.CreateAsync();
        await h.PutAsync(null, h.Pairs);
        await using var db = h.Context();
        var now = DateTime.UtcNow;
        if (duplicate == "routing")
            db.StandingSpecialistRoutings.Add(new StandingSpecialistRouting { Id = Guid.NewGuid(), AgentId = h.AgentId,
                CandidatesJson = "[]", CreatedAt = now, UpdatedAt = now });
        else
            db.StandingSpecialistCandidateStates.Add(new StandingSpecialistCandidateState { Id = Guid.NewGuid(),
                AgentId = h.AgentId, AgentKind = AgentKind.ClaudeCode,
                ModelLevel = duplicate == "pair" ? AgentModelLevel.High : AgentModelLevel.Low,
                PhysicalAgentId = duplicate == "physical" ? h.AgentId : null, Enabled = true,
                DeclaredAt = now, UpdatedAt = now });
        var exception = await Should.ThrowAsync<DbUpdateException>(() => db.SaveChangesAsync());
        var postgres = exception.InnerException.ShouldBeOfType<PostgresException>();
        postgres.SqlState.ShouldBe(PostgresErrorCodes.UniqueViolation);
        postgres.ConstraintName.ShouldStartWith(duplicate == "routing" ? "IX_StandingSpecialistRoutings_AgentId"
            : duplicate == "physical" ? "IX_StandingSpecialistCandidateStates_PhysicalAgentId"
            : "IX_StandingSpecialistCandidateStates_AgentId_AgentKind_ModelLe");
    }
}
