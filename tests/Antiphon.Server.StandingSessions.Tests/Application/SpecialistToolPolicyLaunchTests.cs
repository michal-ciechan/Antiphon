using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Tests;
using Antiphon.Tests.Agents;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
[NotInParallel("MessageQueue")]
public class SpecialistToolPolicyLaunchTests
{
    [Test]
    [Arguments(true, true)]
    [Arguments(false, true)]
    [Arguments(false, false)]
    public async Task C2918_other_standing_Claude_contracts_deny_tools_but_a_slug_alone_does_not(
        bool distill, bool provisioned)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var h = await SystemPromptLaunchWorld.CreateHarnessAsync(true, new()
        {
            ConnectionString = schema.ConnectionString,
        });
        var seat = distill ? OutputDistillerProvisioner.Spec(h.Delegation) : DiagnoseProvisioner.Spec(h.Delegation);
        await using var db = h.CreateObserverContext();
        var agent = await db.Agents.SingleAsync(a => a.Id == h.AgentId);
        agent.Slug = seat.Slug;
        agent.SystemPromptAppend = provisioned ? seat.Contract : null;
        agent.PersistentSessionId = null;
        (await db.AgentSessions.SingleAsync(s => s.Id == h.SessionId)).Status = SessionStatus.Stopped;
        await db.SaveChangesAsync();
        await SystemPromptLaunchWorld.StartAsync(h, fresh: true);
        var adapter = SystemPromptLaunchWorld.Factory(h).Created.ShouldHaveSingleItem();
        adapter.StartedArgs.Contains("--disallowedTools=*").ShouldBe(provisioned);
        if (!provisioned)
            (await db.SessionQueuedMessages.Where(m => m.AgentSessionId == adapter.StartedSessionId)
                .Select(m => m.Body).ToListAsync()).ShouldBe([new AgentSessionSettings().BootProbeBody]);
    }

    [Test]
    public Task Card0415_V03_launch_refuses_failed_arming() =>
        Card0415_V03_actual_Check_start_requires_effective_provider_policy(
            AgentKind.ClaudeCode, true, "specialist_tool_policy_unavailable");

    [Test]
    [Arguments(AgentKind.ClaudeCode, false, null)]
    [Arguments(AgentKind.ClaudeCode, true, "specialist_tool_policy_unavailable")]
    [Arguments(AgentKind.Codex, false, "specialist_tool_policy_pending_dependency")]
    public async Task Card0415_V03_actual_Check_start_requires_effective_provider_policy(
        AgentKind effectiveKind, bool obstructPolicy, string? expectedCode)
    {
        var settings = new DelegationSettings { CheckInterpreterAgentSlug = $"c415-{Guid.NewGuid():N}" };
        await using var harness = await ClaudeDialogFixture.CreateBridgeAsync(new()
        {
            AlwaysOn = true,
            Delegation = settings,
            ConfigureServices = services =>
            {
                services.AddSingleton<IOptionsMonitor<AgentRegistrySettings>>(
                    new BridgeQueueHarness.OptionsMonitorStub<AgentRegistrySettings>(new()
                    {
                        DefaultDefinition = "fake",
                        Definitions = { ["fake"] = new AgentDefinition
                        {
                            Kind = effectiveKind.ToString(),
                            Exe = TestShell.ShellPath,
                        } },
                    }));
                services.AddSingleton<IAgentProtocolAdapterFactory>(sp =>
                    new RecordingFactory(sp.GetRequiredService<AgentSessionRuntime>()));
            },
        });
        string cwd;
        await using (var db = BridgeQueueHarness.CreateContext())
        {
            var agent = await db.Agents.SingleAsync(a => a.Id == harness.AgentId);
            agent.Slug = settings.CheckInterpreterAgentSlug;
            // An actual Check start is a provisioned seat: the typed owner relation, not the name.
            agent.StandingSpecialistRole = AgentTaskRole.Check;
            agent.StandingSpecialistOwnerId = agent.Id;
            agent.SystemPromptAppend = CheckInterpretation.Contract;
            cwd = agent.WorkingDirectory;
            (await db.AgentSessions.SingleAsync(s => s.Id == harness.SessionId)).Status = SessionStatus.Failed;
            await db.SaveChangesAsync();
        }
        if (obstructPolicy) File.WriteAllText(Path.Combine(cwd, ".claude"), "blocked directory");
        using var scope = harness.Provider.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<AgentControlService>();
        var factory = (RecordingFactory)harness.Provider.GetRequiredService<IAgentProtocolAdapterFactory>();

        if (expectedCode is not null)
        {
            var failure = await Should.ThrowAsync<ConflictException>(() => service.StartAsync(
                harness.AgentId, new StartAgentRequest(RemoteControl: false, Fresh: true), CancellationToken.None));
            failure.Code.ShouldBe(expectedCode);
            factory.Created.ShouldBeEmpty("refusal must precede launching a provider");
            await using var verify = BridgeQueueHarness.CreateContext();
            (await verify.AgentSessions.CountAsync(s => s.Cwd == cwd)).ShouldBe(1);
            return;
        }

        await service.StartAsync(harness.AgentId, new StartAgentRequest(RemoteControl: false, Fresh: true), CancellationToken.None);
        await harness.Provider.GetRequiredService<AgentSessionLaunchQueue>()
            .WaitForIdleAsync(TimeSpan.FromSeconds(30), CancellationToken.None);

        File.ReadAllText(Path.Combine(cwd, ".claude", "settings.json"))
            .ShouldBe(CheckInterpretation.DenyAllToolsSettingsJson(cwd));
        var adapter = factory.Created.ShouldHaveSingleItem();
        adapter.StartedArgs.ShouldContain("--append-system-prompt");
        adapter.StartedArgs.ShouldContain(a => a.Contains(CheckInterpretation.Contract));
        adapter.SubmittedBodies.ShouldBeEmpty();
    }

    private sealed class RecordingFactory(AgentSessionRuntime runtime) : IAgentProtocolAdapterFactory
    {
        public List<FakeAgentProtocolAdapter> Created { get; } = [];
        public IAgentProtocolAdapter Create(AgentKind kind)
        {
            var adapter = new FakeAgentProtocolAdapter { RegisterOnStart = runtime }.WithClaudeDialogObservation();
            Created.Add(adapter);
            return adapter;
        }
    }
}
