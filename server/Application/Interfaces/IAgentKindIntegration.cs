using Antiphon.Server.Application.Services;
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
/// <see cref="RequiresProviderKeyName"/>) and the provider-endpoint projection
/// (<see cref="ProjectProviderEndpoint"/>); F, delivery evidence (<see cref="DeliveryEvidence"/>);
/// H, subscription-usage parsing (<see cref="CleanUsageScreen"/>, <see cref="ReadUsagePanel"/>);
/// I, CLI-version display (<see cref="CliVersionDisplayError"/>, <see cref="CliVersionDisplayStale"/>).
/// <c>CodexBoundaryGuardTests</c> rejects new direct references to Codex types and new branches on
/// <c>AgentKind.Codex</c>. Owner: docs/agent-kinds.md "Codex boundary".</para>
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

    /// <summary>
    /// This kind's projection of a provider endpoint (<c>ProviderEndpointProjection</c>):
    /// <paramref name="url"/> and the key placeholder (null for a URL-only endpoint) as environment
    /// entries and argv. Null when the projection's own arm for the kind applies.
    /// </summary>
    ProviderEndpointProjection.Projected? ProjectProviderEndpoint(string url, string? keyPlaceholder);

    // F: delivery evidence.

    /// <summary>The screen and pointer evidence delivery verification reads for this kind.</summary>
    IAgentKindDeliveryEvidence DeliveryEvidence { get; }

    // H: subscription-usage parsing.

    /// <summary>The usage panel's raw buffer as plain text (escapes stripped, words kept apart).</summary>
    string CleanUsageScreen(string? rawBuffer);

    /// <summary>
    /// This kind's usage panel read from the cleaned screen, or null when the integration does not
    /// read one or nothing matched (the parser then uses its own arm for the kind).
    /// </summary>
    AgentUsagePanel? ReadUsagePanel(string stripped);

    // I: CLI-version display.

    /// <summary>The public error string for a runner's CLI-version sample; display policy only.</summary>
    string? CliVersionDisplayError(RunnerCodexCliVersionDto? sample, DateTimeOffset now);

    /// <summary>Whether a runner's CLI-version sample is shown as stale; null when it is not judged.</summary>
    bool? CliVersionDisplayStale(RunnerCodexCliVersionDto? sample, DateTimeOffset now);
}

/// <summary>
/// The delivery-evidence member set of an agent-kind integration (group F): what
/// <c>SessionMessageQueueService</c> reads off a kind's screen while it verifies a delivery. The
/// service keeps every decision, timeout, re-Enter and log line; these members only answer the
/// kind-specific screen questions.
/// </summary>
public interface IAgentKindDeliveryEvidence
{
    /// <summary>
    /// True when a delegation task-brief pointer for this kind is delivered as a pointer: typed,
    /// whole-composer evidence, Enter, then a transcript receipt
    /// (<c>SessionMessageQueueService.CodexPointers.cs</c>).
    /// </summary>
    bool UsesPointerDelivery { get; }

    /// <summary>True when the composer on <paramref name="screen"/> shows the whole pointer <paramref name="body"/>.</summary>
    bool PointerComposerIsComplete(string screen, string body);

    /// <summary>How much of the pointer <paramref name="body"/> the composer on <paramref name="screen"/> already shows.</summary>
    int PointerComposerPrefixLength(string screen, string body);

    /// <summary>
    /// True when this kind's submit is judged from the composer frame (an emptied composer that
    /// settles, the deadline frame's head fragment) rather than from a sequence advance.
    /// </summary>
    bool JudgesSubmitFromComposer { get; }

    /// <summary>True when <paramref name="screen"/> shows this kind's Working indicator (an immediate, latched positive submit).</summary>
    bool IsWorking(string screen);

    /// <summary>The boot-wedge incident clause this kind adds for <paramref name="screen"/>, or null.</summary>
    string? BootWedgeHint(string screen);
}

/// <summary>
/// A kind's subscription-usage panel: the printed percentage and its polarity, the plan label and
/// the raw reset text, and the matches that bound the excerpt.
/// </summary>
public sealed record AgentUsagePanel(
    double Percent,
    bool PercentIsRemaining,
    string? PlanLabel,
    string? ResetsAtRaw,
    System.Text.RegularExpressions.Match Region,
    System.Text.RegularExpressions.Match? RegionEnd);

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
