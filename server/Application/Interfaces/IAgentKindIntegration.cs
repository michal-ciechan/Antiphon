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
/// I, CLI-version display (<see cref="CliVersionDisplayError"/>, <see cref="CliVersionDisplayStale"/>)
/// and the runner CLI-version line (<see cref="RunnerVersionLine"/>);
/// C, the model ladder (<see cref="LevelModel"/>, <see cref="MinimumCliVersionForModel"/>,
/// <see cref="PinsWarmModel"/>); D, admission and capability (<see cref="RunnerAdmission"/>,
/// <see cref="SupportsPinnedInstructions"/>, <see cref="TuiRunnerProfile"/>); L, specialist seats
/// and routing (<see cref="Specialist"/>); E, sign-in preflight and credential custody on a runner
/// (<see cref="RunnerAuthProvider"/>, <see cref="RunnerAuthProbeEnabled"/>,
/// <see cref="RunnerSignInRequired"/>, <see cref="RunnerRefusedCredentialEnvNames"/>,
/// <see cref="RunnerHome"/>); G, the transcript format of an attached Herdr pane
/// (<see cref="TranscriptFormat"/>).
/// <c>CodexBoundaryAnalyzer</c> (src/Antiphon.Analyzers) fails the build on new direct references to Codex types and new
/// branches on <c>AgentKind.Codex</c>. Owner: docs/agent-kinds.md "Codex boundary".</para>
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

    // C: model ladder.

    /// <summary>
    /// The model this kind's own ladder names for <paramref name="level"/>, or null when the
    /// integration has no ladder (the caller's own arm for the kind then applies:
    /// <c>ModelLevelAliases.For</c>/<c>ForLaunch</c>).
    /// </summary>
    string? LevelModel(AgentModelLevel level);

    /// <summary>
    /// The minimum CLI version the explicit model <paramref name="model"/> needs on this kind, or
    /// null when none is recorded (or the integration records no floors).
    /// </summary>
    CodexCliVersion? MinimumCliVersionForModel(string? model);

    /// <summary>
    /// True when a pool launch at <paramref name="level"/> stamps its ladder model on the session
    /// (<c>EffectiveModelId</c>) and warm reuse at that level requires a live session carrying
    /// exactly that stamp, so a process started on a previous ladder is never reused.
    /// </summary>
    bool PinsWarmModel(AgentModelLevel level);

    // D: admission and capability.

    /// <summary>How a session runner admits tasks of this kind beyond the generic runner kinds.</summary>
    AgentKindRunnerAdmission RunnerAdmission { get; }

    /// <summary>
    /// True when this kind takes pinned and named standing instructions (the generic kinds that do
    /// are answered by their callers).
    /// </summary>
    bool SupportsPinnedInstructions { get; }

    /// <summary>
    /// This kind's TUI runner catalogue row (<c>AgentTuiRunnerCatalog.Get</c>), or null when the
    /// catalogue's own arm for the kind applies.
    /// </summary>
    AgentTuiRunnerProfile? TuiRunnerProfile(IReadOnlyList<string>? profileArguments);

    // L: specialist seats and routing.

    /// <summary>Where this kind stands as a standing-specialist candidate.</summary>
    AgentKindSpecialistSupport Specialist { get; }

    // E: sign-in preflight and credential custody on a runner.

    /// <summary>
    /// The provider a runner-bound create/retry of this kind asks the selected runner about
    /// (<c>GetProviderAuthAsync</c>) before admitting it, or null when this kind has no runner
    /// sign-in preflight here.
    /// </summary>
    string? RunnerAuthProvider { get; }

    /// <summary>Whether <paramref name="entry"/> enables this kind's runner sign-in probe.</summary>
    bool RunnerAuthProbeEnabled(PhoneHomeRunnerEntry entry);

    /// <summary>
    /// The 409 <c>provider_sign_in_required</c> refusal when runner <paramref name="runnerId"/>
    /// reports this kind's provider signed out, or null when this kind has no runner preflight.
    /// </summary>
    Antiphon.Server.Application.Exceptions.ProviderSignInRequiredException? RunnerSignInRequired(
        PhoneHomeRunnerEntry entry, string runnerId);

    /// <summary>
    /// Credential environment names a runner-bound launch of this kind refuses by name, whatever
    /// the value (<c>PhoneHomeLaunchPolicy.Project</c>); empty when none.
    /// </summary>
    IReadOnlyList<string> RunnerRefusedCredentialEnvNames { get; }

    /// <summary>
    /// The kind's own home variable a runner-bound launch sets to the runner's store (every other
    /// spelling of the name is removed first), or null when the kind has none.
    /// </summary>
    AgentKindRunnerHome? RunnerHome(PhoneHomeRunnerEntry entry);

    // G: transcript.

    /// <summary>
    /// The transcript format (<c>TranscriptFormats</c>) an attached Herdr pane of this kind
    /// reports, or null when the caller's own arm for the kind applies.
    /// </summary>
    string? TranscriptFormat { get; }

    /// <summary>True when this kind's transcript reader omits progress even on a successful pull.</summary>
    bool OmitsReaderProgress => false;

    // I: runner CLI-version line.

    /// <summary>
    /// The display name and version-line pattern a runner's version output is parsed with for the
    /// TUI profile, or null when the caller's own arm for the kind applies.
    /// </summary>
    AgentKindRunnerVersionLine? RunnerVersionLine { get; }
}

/// <summary>A kind's home variable on a runner and the runner-side path it is set to.</summary>
public sealed record AgentKindRunnerHome(string Variable, string Path);

/// <summary>
/// A kind's runner CLI-version line: <see cref="Pattern"/> matches the whole line and captures
/// <c>version</c> (or <c>suffixVersion</c>); the profile shows <c>"{DisplayName} {version}"</c>.
/// </summary>
public sealed record AgentKindRunnerVersionLine(string DisplayName, System.Text.RegularExpressions.Regex Pattern);

/// <summary>
/// A kind's runner admission beyond the generic runner kinds (<c>PhoneHomeLaunchPolicy.IsAdmittedKind</c>):
/// <see cref="AdmitsWorkerTasks"/> places its delegated Worker tasks on a runner (never a named
/// agent); <see cref="WorkerTasksOnly"/> refuses any other task kind there;
/// <see cref="RefusesSourceLanding"/> refuses runner-side SourceLanding custody for it.
/// </summary>
public sealed record AgentKindRunnerAdmission(bool AdmitsWorkerTasks, bool WorkerTasksOnly, bool RefusesSourceLanding)
{
    /// <summary>Nothing beyond the generic runner rules.</summary>
    public static readonly AgentKindRunnerAdmission None = new(false, false, false);
}

/// <summary>
/// A kind's TUI runner catalogue content; <c>AgentTuiRunnerCatalog</c> adds the shared shape (model
/// argument, authentication modes, model rows, provider-endpoint descriptor).
/// </summary>
public sealed record AgentTuiRunnerProfile(
    string DisplayName,
    string Description,
    IReadOnlyList<string> ModelIdentifiers,
    IReadOnlyList<Antiphon.Server.Application.Dtos.AgentTuiCapabilityDto> Capabilities,
    string Guidance);

/// <summary>
/// A kind's standing-specialist standing: <see cref="IsCandidate"/> admits it as a routing candidate
/// and as a specialist-input kind beside Claude Code; <see cref="PendingDependencyReason"/>, when set,
/// holds every enabled candidate of the kind at PendingDependency with that reason;
/// <see cref="CheckLaunchRefusal"/>, when set, refuses arming a Check launch tool policy with that
/// message (<c>specialist_tool_policy_pending_dependency</c>).
/// </summary>
public sealed record AgentKindSpecialistSupport(bool IsCandidate, string? PendingDependencyReason, string? CheckLaunchRefusal)
{
    /// <summary>Not a specialist candidate.</summary>
    public static readonly AgentKindSpecialistSupport None = new(false, null, null);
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

    /// <summary>Positive evidence of a current, empty composer, including during a tool call.</summary>
    bool CanAcceptCorrection(string screen) => false;

    /// <summary>The composer on <paramref name="screen"/> is readable for certain and holds some text (CARD-2822).</summary>
    bool ComposerHoldsText(string screen) => false;

    /// <summary>The composer holds exactly <paramref name="body"/>, also with empty rows between its paragraphs (CARD-2836).</summary>
    bool ComposerShows(string screen, string body) => false;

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
