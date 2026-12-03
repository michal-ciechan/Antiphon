using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// The capability-row builders the TUI runner catalogue (<c>AgentTuiRunnerCatalog</c>) and an
/// agent-kind integration's <see cref="Interfaces.IAgentKindIntegration.TuiRunnerProfile"/> share,
/// so a kind's row is built the same way wherever it lives (docs/agent-kinds.md "Codex boundary").
/// </summary>
public static class AgentTuiCapabilities
{
    public const string RemoteControl = "remoteControl";

    // D2: structuredActivity is derived from ProviderContract.TurnCompletion so the TUI
    // row and the machinery cannot drift (the Grok Degraded reason was stale since CARD-0080 S2).
    public static AgentTuiCapabilityDto StructuredActivity(AgentKind kind)
    {
        var turn = ProviderContractCatalog.For(kind).TurnCompletion;
        return new AgentTuiCapabilityDto("structuredActivity", turn.State, turn.Reason);
    }

    public static AgentTuiCapabilityDto Supported(string name, string reason) =>
        new(name, AgentTuiCapabilityState.Supported, reason);

    public static AgentTuiCapabilityDto Unsupported(string name, string reason) =>
        new(name, AgentTuiCapabilityState.Unsupported, reason);

    public static AgentTuiCapabilityDto Unknown(string name, string reason) =>
        new(name, AgentTuiCapabilityState.Unknown, reason);

    public static bool ContainsArgument(IReadOnlyList<string>? arguments, string expected) =>
        arguments?.Any(argument => string.Equals(argument, expected, StringComparison.OrdinalIgnoreCase)) == true;
}
