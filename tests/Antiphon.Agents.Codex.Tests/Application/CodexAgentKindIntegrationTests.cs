using Antiphon.Agents.Pty;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.Pty;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// Codex boundary (docs/agent-kinds.md "Codex boundary"): the Codex integration composes exactly the
/// argv the launch composer and the dispatcher spelled out before the boundary, and the registry
/// gives every other kind the neutral default.
/// </summary>
[Category("Unit")]
public class CodexAgentKindIntegrationTests
{
    [Test]
    [Arguments(AgentModelLevel.Frontier)]
    [Arguments(AgentModelLevel.High)]
    [Arguments(AgentModelLevel.Medium)]
    [Arguments(AgentModelLevel.Low)]
    public void ComposeLaunch_is_the_effort_paste_burst_and_update_check_overrides(AgentModelLevel level)
    {
        var contribution = AgentKindIntegrations.Default.For(AgentKind.Codex).ComposeLaunch(new AgentKindLaunchContext(level));

        contribution.Args.ShouldBe(
        [
            "-c", "model_reasoning_effort=" + CodexLaunchArgs.ReasoningEffort(level),
            "-c", "disable_paste_burst=true",
            "-c", CodexLaunchArgs.DisableUpdateCheck,
        ]);
        contribution.OmitsSessionName.ShouldBeTrue();
        contribution.TakesComposedInstructions.ShouldBeTrue();
    }

    [Test]
    public void InstructionArgs_ride_developer_instructions_and_effort_and_key_name_are_codex_facts()
    {
        var codex = AgentKindIntegrations.Default.For(AgentKind.Codex);

        codex.InstructionArgs("line one\nline \"two\"").ShouldBe(["-c", "developer_instructions=line one\nline \"two\""]);
        codex.LaunchEffort(AgentModelLevel.Frontier).ShouldBe("xhigh");
        codex.RequiresProviderKeyName.ShouldBeTrue();
        codex.MergeStartupFailureReason("Process exited.", "Codex could not load the account.", 1)
            .ShouldBe(CodexAccountBootstrap.MergeFailureReason("Process exited.", "Codex could not load the account.", 1));
    }

    [Test]
    [Arguments(AgentKind.ClaudeCode)]
    [Arguments(AgentKind.Grok)]
    [Arguments(AgentKind.OpenCode)]
    [Arguments(AgentKind.Raw)]
    public void Other_kinds_get_the_neutral_default(AgentKind kind)
    {
        var neutral = AgentKindIntegrations.Default.For(kind);

        neutral.ShouldBeOfType<NeutralAgentKindIntegration>();
        neutral.Kind.ShouldBe(kind);
        neutral.ComposeLaunch(new AgentKindLaunchContext(AgentModelLevel.High)).ShouldBeSameAs(AgentKindLaunchContribution.None);
        neutral.InstructionArgs("x").ShouldBeNull();
        neutral.LaunchEffort(AgentModelLevel.High).ShouldBeNull();
        neutral.RequiresProviderKeyName.ShouldBeFalse();
    }

    [Test]
    public void The_launch_only_default_creates_no_adapter_and_the_runner_form_is_what_the_factory_falls_back_to()
    {
        AgentKindIntegrations.Default.For(AgentKind.Codex).ShouldBeOfType<CodexAgentKindIntegration>();
        CodexRunnerAgentKindIntegration.Registry.For(AgentKind.Codex).ShouldBeOfType<CodexRunnerAgentKindIntegration>();
        Should.Throw<InvalidOperationException>(() =>
            new AgentKindIntegrations([new CodexAgentKindIntegration(), new CodexRunnerAgentKindIntegration()]));
    }
}
