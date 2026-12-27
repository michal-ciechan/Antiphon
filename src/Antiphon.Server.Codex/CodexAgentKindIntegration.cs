using System.Text.RegularExpressions;
using Antiphon.Agents.Pty;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// The Codex agent-kind integration (docs/agent-kinds.md "Codex boundary"). It delegates to the
/// existing Codex code (<see cref="CodexLaunchArgs"/>, <see cref="CodexAccountBootstrap"/>) with no
/// behaviour change. This Core form composes launches; it creates no adapter, because the runner
/// adapter lives in the Runners layer: <c>CodexRunnerAgentKindIntegration</c> adds that, and it is
/// the form production composition registers. The launch-only form backs
/// <see cref="AgentKindIntegrations.Default"/>, the fallback of hand-built services and statics,
/// once <see cref="CodexAgentKindRegistration.RegisterDefaults"/> has run (slice 13b: this file moved
/// from Core to <c>src/Antiphon.Server.Codex</c>, so Core can no longer construct it).
/// </summary>
public partial class CodexAgentKindIntegration : IAgentKindIntegration
{
    public AgentKind Kind => AgentKind.Codex;

    public virtual IAgentProtocolAdapter? CreateAdapter(AgentAdapterContext context) => null;

    public string MergeStartupFailureReason(string? existing, string outcome, int? exitCode) =>
        CodexAccountBootstrap.MergeFailureReason(existing, outcome, exitCode);

    /// <summary>
    /// Effort, paste-burst and update-check overrides, in that order. The effort is explicit because
    /// Codex's own default for the FRONTIER slug is <c>low</c> and the operator's config.toml would
    /// otherwise decide the tier's depth (CARD-0099 S3).
    /// </summary>
    public AgentKindLaunchContribution ComposeLaunch(AgentKindLaunchContext context) => new(
        [
            CodexLaunchArgs.ConfigFlag,
            CodexLaunchArgs.ReasoningEffortOverride(context.ModelLevel),
            CodexLaunchArgs.ConfigFlag,
            CodexLaunchArgs.DisablePasteBurst,
            CodexLaunchArgs.ConfigFlag,
            CodexLaunchArgs.DisableUpdateCheck,
        ],
        // No --name: Codex has no equivalent (`codex --help`, cli 0.147.0).
        OmitsSessionName: true,
        // The composed bundle rides a `-c developer_instructions=` override (InstructionArgs).
        TakesComposedInstructions: true);

    public IReadOnlyList<string> InstructionArgs(string instructions) =>
        [CodexLaunchArgs.ConfigFlag, CodexLaunchArgs.DeveloperInstructions(instructions)];

    public string LaunchEffort(AgentModelLevel level) => CodexLaunchArgs.ReasoningEffort(level);

    /// <summary>Codex's <c>env_key</c> must name a SET variable (plan D-5), so its endpoint must name a key.</summary>
    public bool RequiresProviderKeyName => true;

    /// <summary>
    /// Codex has no base-URL variable: the endpoint rides five <c>-c</c> overrides in the
    /// probe-confirmed form (<c>RealCliStubEnv.ForCodex</c>, quoted values included) and the key is
    /// always <see cref="ProviderEndpointProjection.CodexKeyVariable"/> (plan D-5). The URL was
    /// validated free of quotes, backslashes and whitespace. The key placeholder is non-null:
    /// <see cref="ProviderEndpointProjection.For"/> requires a key name for Codex and
    /// <see cref="ProviderEndpointProjection.Describe"/> passes a literal placeholder.
    /// </summary>
    public ProviderEndpointProjection.Projected ProjectProviderEndpoint(string url, string? keyPlaceholder)
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [ProviderEndpointProjection.CodexKeyVariable] = keyPlaceholder!,
        };
        var providerBase = url.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
            ? url
            : url + "/v1";
        const string id = ProviderEndpointProjection.CodexProviderId;
        string[] args =
        [
            CodexLaunchArgs.ConfigFlag, $"model_providers.{id}.name=\"{ProviderEndpointProjection.CodexProviderName}\"",
            CodexLaunchArgs.ConfigFlag, $"model_providers.{id}.base_url=\"{providerBase}\"",
            CodexLaunchArgs.ConfigFlag, $"model_providers.{id}.env_key=\"{ProviderEndpointProjection.CodexKeyVariable}\"",
            CodexLaunchArgs.ConfigFlag, $"model_providers.{id}.wire_api=\"responses\"",
            CodexLaunchArgs.ConfigFlag, $"model_provider={id}",
        ];
        return new ProviderEndpointProjection.Projected(env, args);
    }

    /// <summary>Pointer delivery, composer-judged submit, the Working indicator and the MCP-boot clause (<see cref="CodexDeliveryEvidence"/>).</summary>
    public IAgentKindDeliveryEvidence DeliveryEvidence => CodexDeliveryEvidence.Instance;

    public string CleanUsageScreen(string? rawBuffer) => CodexUsagePanel.Clean(rawBuffer);

    public AgentUsagePanel? ReadUsagePanel(string stripped) => CodexUsagePanel.Read(stripped);

    public string? CliVersionDisplayError(RunnerCodexCliVersionDto? sample, DateTimeOffset now) =>
        CodexCliObservation.DisplayError(sample, now);

    public bool? CliVersionDisplayStale(RunnerCodexCliVersionDto? sample, DateTimeOffset now) =>
        CodexCliObservation.DisplayStale(sample, now);

    /// <summary>Codex's ladder pins full slugs (<see cref="CodexModelLadder"/>).</summary>
    public string LevelModel(AgentModelLevel level) => CodexModelLadder.ModelFor(level);

    public CodexCliVersion? MinimumCliVersionForModel(string? model) => CodexModelLadder.MinimumCliVersion(model);

    /// <summary>
    /// A pre-upgrade Frontier process can survive a server restart, so a Frontier pool launch stamps
    /// its slug and warm reuse requires it: the new ladder cannot hand work to the previous model or
    /// an unstamped session.
    /// </summary>
    public bool PinsWarmModel(AgentModelLevel level) => level == AgentModelLevel.Frontier;

    /// <summary>
    /// CARD-0660/CARD-0710 D-10: Codex runs ordinary Worker tasks on a runner (never as a named
    /// agent), and runner-side SourceLanding custody is not part of its admission.
    /// </summary>
    public AgentKindRunnerAdmission RunnerAdmission { get; } =
        new(AdmitsWorkerTasks: true, WorkerTasksOnly: true, RefusesSourceLanding: true);

    /// <summary>The composed bundle rides a <c>-c developer_instructions=</c> override (<see cref="InstructionArgs"/>).</summary>
    public bool SupportsPinnedInstructions => true;

    public AgentTuiRunnerProfile TuiRunnerProfile(IReadOnlyList<string>? profileArguments) => new(
        "Codex",
        "OpenAI Codex terminal client.",
        ["gpt-6.2-sol", "gpt-6-astra", "gpt-6.2-astra", "gpt-6.3-astra", "gpt-6.1-sol", "gpt-6-sol", "gpt-5.6-sol", "gpt-5.6-terra", "gpt-5.6-luna"],
        [
            AgentTuiCapabilities.Supported("modelArgument", "Codex accepts an exact model argument."),
            AgentTuiCapabilities.Unknown("modelDiscovery", "Installed-client model discovery has not been probed."),
            AgentTuiCapabilities.StructuredActivity(AgentKind.Codex),
            AgentTuiCapabilities.Unknown("sessionResume", "Installed-client resume support has not been probed."),
            AgentTuiCapabilities.Unsupported(AgentTuiCapabilities.RemoteControl, "Claude-style remote control is not available."),
            AgentTuiCapabilities.Unsupported("systemPromptAppend", "Claude-style system-prompt append is not available."),
            AgentTuiCapabilities.ContainsArgument(profileArguments, "--dangerously-bypass-approvals-and-sandbox")
                ? AgentTuiCapabilities.Supported("permissionBypass", "The profile explicitly requests Codex permission bypass.")
                : AgentTuiCapabilities.Unsupported("permissionBypass", "The profile does not request permission bypass."),
        ],
        "Use a direct Codex executable or a wrapper that owns authentication.");

    /// <summary>
    /// A routing candidate and specialist-input kind, but Codex Check execution is pending CARD-0167
    /// agent-path injection and CARD-0415 certification: every enabled candidate is held at
    /// PendingDependency and arming a Check launch tool policy is refused.
    /// </summary>
    public AgentKindSpecialistSupport Specialist { get; } = new(
        IsCandidate: true,
        PendingDependencyReason: "Pending CARD-0167 agent-path injection and CARD-0415 capability certification.",
        CheckLaunchRefusal: "Codex Check execution is pending CARD-0167 agent-path configuration injection and CARD-0415 no-tools certification.");

    /// <summary>
    /// CARD-0660 D-9: a runner-bound Codex create/retry asks the selected runner whether Codex is
    /// signed in in the runner's own home.
    /// </summary>
    public string RunnerAuthProvider => "codex";

    public bool RunnerAuthProbeEnabled(PhoneHomeRunnerEntry entry) => entry.CodexAuthProbeEnabled;

    /// <summary>The Codex refusal names the runner's Codex home and the device-login remedy.</summary>
    public ProviderSignInRequiredException RunnerSignInRequired(PhoneHomeRunnerEntry entry, string runnerId) =>
        ProviderSignInRequiredException.ForCodex(entry.ChildCodexHome, runnerId);

    /// <summary>
    /// CARD-0660 D-8: the runner's Codex authenticates only through the subscription login in its
    /// own home. Refused by name whatever the value, including empty: an empty OPENAI_API_KEY still
    /// changes which auth path Codex considers.
    /// </summary>
    public IReadOnlyList<string> RunnerRefusedCredentialEnvNames { get; } =
        ["OPENAI_API_KEY", "CODEX_API_KEY", "CODEX_ACCESS_TOKEN"];

    /// <summary>CARD-0660 D-3: the runner's own Codex home, never a desktop one in any spelling.</summary>
    public AgentKindRunnerHome RunnerHome(PhoneHomeRunnerEntry entry) => new("CODEX_HOME", entry.ChildCodexHome);

    /// <summary>Codex's rollout JSONL.</summary>
    public string TranscriptFormat => TranscriptFormats.Codex;

    public bool OmitsReaderProgress => true;

    /// <summary><c>codex</c> or <c>codex-cli</c>, an optional <c>version</c>, then the version.</summary>
    public AgentKindRunnerVersionLine RunnerVersionLine { get; } = new("Codex", CodexRunnerVersionRegex());

    [GeneratedRegex(
        @"^codex(?:-cli)?(?:\s+version)?\s+v?(?<version>[0-9]+(?:\.[0-9]+){1,3}(?:[-+][0-9A-Za-z.-]+)?)$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex CodexRunnerVersionRegex();
}
