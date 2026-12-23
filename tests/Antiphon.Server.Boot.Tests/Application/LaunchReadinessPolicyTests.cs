using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Enums;
using Shouldly;

namespace Antiphon.Tests.Application;

/// <summary>GitHub #187: which readiness check a launch runs, per agent kind, backend and resume mode.</summary>
[Category("Unit")]
public class LaunchReadinessPolicyTests
{
    [Test]
    [Arguments(AgentKind.ClaudeCode, LaunchReadinessCheck.None)]
    [Arguments(AgentKind.Grok, LaunchReadinessCheck.ResumedConversation)]
    [Arguments(AgentKind.Codex, LaunchReadinessCheck.FirstLaunchScreen)]
    public void Herdr_resume_is_decided_per_kind(AgentKind kind, LaunchReadinessCheck expected) =>
        LaunchReadinessPolicy.For(kind, SessionBackend.Herdr, AgentSessionResumeMode.Resume).ShouldBe(expected);

    [Test]
    public void Every_other_launch_waits_for_the_first_launch_screen()
    {
        AgentSessionResumeMode?[] modes = [null, AgentSessionResumeMode.Resume, AgentSessionResumeMode.Continue, AgentSessionResumeMode.New];
        foreach (var kind in Enum.GetValues<AgentKind>())
        foreach (var backend in Enum.GetValues<SessionBackend>())
        foreach (var mode in modes)
        {
            if (backend == SessionBackend.Herdr && mode == AgentSessionResumeMode.Resume)
                continue;
            LaunchReadinessPolicy.For(kind, backend, mode)
                .ShouldBe(LaunchReadinessCheck.FirstLaunchScreen, $"{kind}/{backend}/{mode?.ToString() ?? "fresh"}");
        }
    }
}
