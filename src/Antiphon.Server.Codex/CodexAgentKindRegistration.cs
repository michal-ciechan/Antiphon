using Antiphon.Server.Infrastructure.Agents.Pty;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Herdr/Codex extraction slice 13b: fills the static default registries
/// (<see cref="AgentKindIntegrations.Default"/> and <see cref="AgentKindIntegrations.RunnerDefault"/>)
/// with the Codex integration, which the Core and Runners layers can no longer name. Before slice 13b
/// <c>AgentKindIntegrations.Default</c> held <see cref="CodexAgentKindIntegration"/> (launch only, no
/// adapter) and the adapter factory's fallback held <see cref="CodexRunnerAgentKindIntegration"/>; the
/// same two forms are registered here. Called by the server's module initializer and composition root
/// and by a module initializer in each test assembly that builds services by hand. Idempotent.
/// Owner: docs/agent-kinds.md "Codex boundary".
/// </summary>
public static class CodexAgentKindRegistration
{
    private static readonly CodexAgentKindIntegration Launch = new();
    private static readonly CodexRunnerAgentKindIntegration Runner = new();

    public static void RegisterDefaults() => AgentKindIntegrations.RegisterDefaults([Launch], [Runner]);
}
