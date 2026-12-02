using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// The agent-kind integration boundary (owner decision 2026-12-01): the way non-integration server
/// code reaches the behaviour that belongs to one agent kind, so that a kind's integration (Codex
/// first) can move into its own project. One implementation per kind that has kind-specific
/// behaviour in the operations covered here; every other kind gets the neutral default from
/// <see cref="IAgentKindIntegrations.For"/>. <see cref="AgentKind"/> itself stays generic plumbing
/// (routing, settings, display).
/// <para>Covers today: A, adapter creation (<see cref="CreateAdapter"/>) and the startup-failure
/// reason merge (<see cref="MergeStartupFailureReason"/>); B, launch composition
/// (<see cref="ComposeLaunch"/>, <see cref="InstructionArgs"/>, <see cref="LaunchEffort"/>,
/// <see cref="RequiresProviderKeyName"/>).
/// <c>CodexBoundaryGuardTests</c> rejects new direct references to Codex types. Owner:
/// docs/agent-kinds.md "Codex boundary".</para>
/// </summary>
public interface IAgentKindIntegration
{
    /// <summary>The agent kind this integration serves.</summary>
    AgentKind Kind { get; }

    // A: adapter creation and startup failure.

    /// <summary>
    /// The protocol adapter for a session of this kind, or null when this integration does not
    /// create one (the factory then uses its own arm for the kind).
    /// </summary>
    IAgentProtocolAdapter? CreateAdapter(AgentAdapterContext context);

    /// <summary>
    /// The session failure reason after an adapter reported a startup-failure
    /// <paramref name="outcome"/> (<see cref="IAgentProtocolAdapter.StartupFailureOutcome"/>):
    /// keeps the existing sentence and appends the outcome once.
    /// </summary>
    string MergeStartupFailureReason(string? existing, string outcome, int? exitCode);

    // B: launch composition.

    /// <summary>The kind's own launch arguments and flags for one launch.</summary>
    AgentKindLaunchContribution ComposeLaunch(AgentKindLaunchContext context);

    /// <summary>
    /// The argv that carries composed standing instructions on this kind's own channel, or null
    /// when the caller's default channel applies.
    /// </summary>
    IReadOnlyList<string>? InstructionArgs(string instructions);

    /// <summary>The effort string this kind's launch argv carries at <paramref name="level"/>, or null when the integration does not set one.</summary>
    string? LaunchEffort(AgentModelLevel level);

    /// <summary>True when a provider endpoint for this kind must name an API key variable.</summary>
    bool RequiresProviderKeyName { get; }
}

/// <summary>Resolves the integration for an agent kind.</summary>
public interface IAgentKindIntegrations
{
    /// <summary>The integration for <paramref name="kind"/>, or the neutral default.</summary>
    IAgentKindIntegration For(AgentKind kind);
}

/// <summary>What the adapter factory passes to <see cref="IAgentKindIntegration.CreateAdapter"/>.</summary>
public sealed record AgentAdapterContext(
    ISessionRunnerClient Client,
    IOptions<AgentRegistrySettings> Registry,
    IOptions<SupervisionSettings>? Supervision,
    ILoggerFactory? LoggerFactory,
    IOptions<GrokRulesSettings>? GrokRules);

/// <summary>The launch facts an integration composes from.</summary>
public sealed record AgentKindLaunchContext(AgentModelLevel ModelLevel);

/// <summary>
/// A kind's part of a launch: <see cref="Args"/> go where the caller puts kind flags;
/// <see cref="OmitsSessionName"/> means the CLI takes no <c>--name</c>;
/// <see cref="TakesComposedInstructions"/> means the kind launches with the composed instruction
/// bundle (delivered through <see cref="IAgentKindIntegration.InstructionArgs"/>).
/// </summary>
public sealed record AgentKindLaunchContribution(
    IReadOnlyList<string> Args,
    bool OmitsSessionName,
    bool TakesComposedInstructions)
{
    /// <summary>No kind-specific launch behaviour.</summary>
    public static readonly AgentKindLaunchContribution None = new(Array.Empty<string>(), false, false);
}
