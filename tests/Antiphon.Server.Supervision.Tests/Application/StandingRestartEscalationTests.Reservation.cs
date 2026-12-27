using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.Agents;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

public partial class StandingRestartEscalationTests
{
    [Test]
    public Task C510_S2_three_failed_resumes_reserve_fresh_only_once() => ReserveOnceAsync(false);

    [Test]
    public Task Fixed_instruction_check_opt_in_keeps_the_single_fresh_reservation_limit() => ReserveOnceAsync(true);

    private async Task ReserveOnceAsync(bool check)
    {
        var root = AgentSupervisionHarness.NewTempRoot();
        var resumes = Enumerable.Range(1, 3).Select(_ => new FakeAgentProtocolAdapter()).ToArray();
        var fresh = new FakeAgentProtocolAdapter();
        try
        {
            Guid agentId;
            Guid oldId;
            Guid newId;
            var settings = new SupervisionSettings();
            await using (var h = AgentSupervisionHarness.BuildHarness(root,
                [new FakeAgentProtocolAdapter(), .. resumes, fresh], settings, definitionKind: "ClaudeCode"))
            {
                var agent = await AgentSupervisionHarness.CreateAlwaysOnAgentAsync(h, root);
                agentId = agent.Id;
                if (check)
                {
                    var context = h.Scope.ServiceProvider.GetRequiredService<AppDbContext>();
                    var seat = (await context.Agents.FindAsync(agentId))!;
                    seat.Slug = CheckInterpreterProvisioner.DefaultSlug;
                    await context.SaveChangesAsync();
                    new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["FixedInstructionAgentIds:0"] = agentId.ToString("D")
                    }).Build().Bind(settings);
                }
                oldId = Guid.Parse((await h.Control.StartAsync(agent.Id, new(), default)).PersistentSessionId!);
                await h.LaunchQueue.WaitForIdleAsync(TimeSpan.FromSeconds(15), default);
                await SessionExitObservation.ObserveMatchingAsync(h.Provider.GetRequiredService<AgentSessionRuntime>(),
                    oldId, 1, AgentExitReason.ProcessExited, AgentSupervisionHarness.CreateContext);
                await h.Supervisor().TickAsync(default);
                (await ReadAsync(agentId)).AutomaticResumeFailures.ShouldBe(0);
                for (var n = 1; n <= 3; n++)
                {
                    h.Clock.Advance(TimeSpan.FromSeconds(5 * Math.Pow(2, n) + 1));
                    await h.Supervisor().TickAsync(default);
                    await h.LaunchQueue.WaitForIdleAsync(TimeSpan.FromSeconds(15), default);
                    await SessionExitObservation.ObserveMatchingAsync(h.Provider.GetRequiredService<AgentSessionRuntime>(),
                        oldId, 1, AgentExitReason.ProcessExited, AgentSupervisionHarness.CreateContext);
                    await h.Supervisor().TickAsync(default);
                    resumes[n - 1].StartedSessionId.ShouldBe(oldId);
                    resumes[n - 1].StartedArgs.ShouldContain("--resume");
                    (await ReadAsync(agentId)).AutomaticResumeFailures.ShouldBe(n);
                }
                h.Clock.Advance(TimeSpan.FromSeconds(81));
                await h.Supervisor().TickAsync(default);
                await h.LaunchQueue.WaitForIdleAsync(TimeSpan.FromSeconds(15), default);
                await using var db = AgentSupervisionHarness.CreateContext();
                newId = Guid.Parse((await db.Agents.FindAsync(agentId))!.PersistentSessionId!);
                newId.ShouldNotBe(oldId, "the fourth recovery must reserve a new conversation");
                fresh.StartedSessionId.ShouldBe(newId);
                fresh.StartedArgs.ShouldNotContain("--resume");
                (await db.AgentSessions.FindAsync(oldId)).ShouldNotBeNull();
                (await db.AgentSessions.FindAsync(newId))!.StandingAgentId.ShouldBe(agentId);
                var state = await ReadAsync(agentId);
                state.AutomaticFreshConsumed.ShouldBeTrue();
                state.AutomaticResumeFailures.ShouldBe(3, "queued fresh is not health");
                await SessionExitObservation.ObserveMatchingAsync(h.Provider.GetRequiredService<AgentSessionRuntime>(),
                    newId, 1, AgentExitReason.ProcessExited, AgentSupervisionHarness.CreateContext);
            }
            // The failed Fresh must not re-arm when the provider and scoped services restart.
            await using var rebuilt = AgentSupervisionHarness.BuildHarness(root, [], definitionKind: "ClaudeCode");
            await rebuilt.Supervisor().TickAsync(default);
            rebuilt.Clock.Advance(TimeSpan.FromDays(1));
            await rebuilt.Supervisor().TickAsync(default);
            await using var verify = AgentSupervisionHarness.CreateContext();
            (await verify.Agents.FindAsync(agentId))!.PersistentSessionId.ShouldBe(newId.ToString("D"));
            (await verify.AgentSessions.CountAsync(s => s.StandingAgentId == agentId)).ShouldBe(2);
            var held = await ReadAsync(agentId);
            held.AutomaticFreshConsumed.ShouldBeTrue();
            held.ContinuityReason.ShouldBe(StandingContinuityReason.RepeatedResumeFailure);
            held.NextRestartAt.ShouldBeNull();
        }
        finally { await AgentSupervisionHarness.CleanupAsync(root); }
    }
}
