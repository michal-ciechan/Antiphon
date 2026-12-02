using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Infrastructure.Agents.Pty;

/// <summary>
/// The Codex integration as production composition registers it: the Core launch composition plus
/// the runner adapter (<see cref="RunnerCodexAdapter"/>), created exactly as the adapter factory's
/// Codex arm created it. Owner: docs/agent-kinds.md "Codex boundary".
/// </summary>
public sealed class CodexRunnerAgentKindIntegration : CodexAgentKindIntegration
{
    /// <summary>The runner registry: the adapter factory's fallback when none is injected.</summary>
    public static IAgentKindIntegrations Registry { get; } = new AgentKindIntegrations([new CodexRunnerAgentKindIntegration()]);

    public override IAgentProtocolAdapter CreateAdapter(AgentAdapterContext context) => new RunnerCodexAdapter(
        context.Client, context.Registry,
        context.LoggerFactory?.CreateLogger<RunnerCodexAdapter>());
}
