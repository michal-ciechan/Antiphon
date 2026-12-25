using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

/// <summary>Which readiness check an interactive launch runs before its row goes Running (GitHub #74, #187).</summary>
public enum LaunchReadinessCheck
{
    /// <summary>The first-launch screen (<c>IAgentProtocolAdapter.WaitForReadyAsync</c>): an empty composer on a new conversation.</summary>
    FirstLaunchScreen,

    /// <summary>
    /// A resumed conversation's screen (<c>IAgentProtocolAdapter.WaitForResumedReadyAsync</c>): its history and
    /// composer are on screen. It never shows the first-launch screen, so waiting for that only times out.
    /// </summary>
    ResumedConversation,

    /// <summary>No readiness wait: the launch goes Running once the process has started.</summary>
    None,
}

/// <summary>
/// GitHub #187: readiness is decided per agent kind and backend. A fresh launch, and any launch on the pty-host
/// backend, waits for the first-launch screen as before. A strict resume (<see cref="AgentSessionResumeMode.Resume"/>)
/// in a Herdr pane reopens a conversation that shows its history and composer instead:
/// <list type="bullet">
/// <item><description>Claude: no wait (GitHub #74, verified live). A Herdr Claude pane cannot prove input custody,
/// so the composer probe the first-launch wait types cannot run there either.</description></item>
/// <item><description>Grok: the resumed-conversation probe (a composer on screen, settled), not the first-launch
/// dashboard, which wants an empty conversation at a captured size (seen live: resumed AlwaysOn Grok seats timed
/// out and their panes were killed).</description></item>
/// <item><description>Every other kind, Codex included: the first-launch screen until its Herdr resume screen has
/// been measured.</description></item>
/// </list>
/// </summary>
public static class LaunchReadinessPolicy
{
    public static LaunchReadinessCheck For(AgentKind kind, SessionBackend backend, AgentSessionResumeMode? resumeMode)
    {
        if (resumeMode != AgentSessionResumeMode.Resume || backend != SessionBackend.Herdr)
            return LaunchReadinessCheck.FirstLaunchScreen;

        return kind switch
        {
            AgentKind.ClaudeCode => LaunchReadinessCheck.None,
            AgentKind.Grok => LaunchReadinessCheck.ResumedConversation,
            _ => LaunchReadinessCheck.FirstLaunchScreen,
        };
    }
}
