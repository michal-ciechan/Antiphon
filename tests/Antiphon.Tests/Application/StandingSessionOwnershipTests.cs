using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Antiphon.Tests.Agents;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
[NotInParallel]
public class StandingSessionOwnershipTests
{
    [Test]
    public void C561_model_and_migration_agree()
    {
        using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions());
        db.Database.HasPendingModelChanges().ShouldBeFalse();
    }

    [Test]
    public async Task Deleting_and_recreating_the_same_name_does_not_adopt_historical_ownership()
    {
        await using var f = new StandingRecoveryFixture(new FakeAgentProtocolAdapter());
        // The adapter never spawns this executable, but Start validates it before ownership.
        f.Harness.Provider.GetRequiredService<IOptionsMonitor<AgentRegistrySettings>>()
            .CurrentValue.Definitions["fake"].Exe = AgentControlServiceIntegrationTests.FixtureExecutable;
        await f.SeedAsync();
        await f.Harness.AgentService.DeleteAsync(f.Agent.Id, default);
        var replacement = await f.Harness.AgentService.CreateAsync(new CreateAgentRequest(f.Agent.Name, f.Root), default);
        replacement.Id.ShouldNotBe(f.Agent.Id);
        (await f.Harness.Control.GetSessionsAsync(replacement.Id, 25, null, default)).Items.ShouldBeEmpty();
        var refusal = await Should.ThrowAsync<ConflictException>(() => f.Harness.Control.StartAsync(replacement.Id,
            new StartAgentRequest(ResumeSessionId: f.A.Id), default));
        refusal.Code.ShouldBe("standing_resume_not_owned", refusal.ToString());
        await using var verify = f.Db();
        (await verify.AgentSessions.FindAsync(f.A.Id))!.StandingAgentId.ShouldBe(f.Agent.Id);
        (await verify.AgentSessions.FindAsync(f.B.Id))!.StandingAgentId.ShouldBe(f.Agent.Id);
        (await verify.Agents.FindAsync(replacement.Id))!.PersistentSessionId.ShouldBeNull();
    }

}
