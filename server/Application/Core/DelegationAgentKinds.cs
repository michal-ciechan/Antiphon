using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

internal static class DelegationAgentKinds
{
    internal static readonly IReadOnlyList<AgentKind> DelegatableKinds =
        [AgentKind.ClaudeCode, AgentKind.Grok, AgentKind.Codex];
}
