using System.Runtime.CompilerServices;
using Antiphon.Server.Application.Services;

namespace Antiphon.Server.Composition;

/// <summary>
/// Herdr/Codex extraction slice 13b (docs/agent-kinds.md "Codex boundary"): the Core static default
/// registries (<see cref="AgentKindIntegrations.Default"/>, <see cref="AgentKindIntegrations.RunnerDefault"/>)
/// can no longer name the Codex integration, so the server assembly fills them before any of its
/// code runs. Every Application static and hand-built fallback that reads them lives in this
/// assembly, so the module initializer runs before their first read, in the server process and in
/// every test assembly that builds them by hand. <see cref="AntiphonComposition.AddAntiphonRunners"/>
/// registers again (idempotent), so the composition root states the dependency explicitly.
/// </summary>
internal static class AgentKindDefaultsRegistration
{
    [ModuleInitializer]
    internal static void Register() => CodexAgentKindRegistration.RegisterDefaults();
}
