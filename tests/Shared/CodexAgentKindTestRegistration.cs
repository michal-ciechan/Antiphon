using System.Runtime.CompilerServices;
using Antiphon.Server.Application.Services;

namespace Antiphon.Tests.Shared;

/// <summary>
/// Herdr/Codex extraction slice 13b (docs/agent-kinds.md "Codex boundary"): the Core static default
/// registries (<c>AgentKindIntegrations.Default</c> and <c>RunnerDefault</c>) are filled by the server's
/// composition, which hand-built services and direct calls to the Core statics
/// (<c>ProviderEndpointProjection</c>, <c>AgentProtocolAdapterFactory</c>'s fallback) do not run. This
/// module initializer registers the Codex integration before any test in the assembly runs, so those
/// harnesses see Codex exactly as before the move. Linked into every test assembly that builds them by
/// hand; registration is idempotent.
/// </summary>
internal static class CodexAgentKindTestRegistration
{
    [ModuleInitializer]
    internal static void Register() => CodexAgentKindRegistration.RegisterDefaults();
}
