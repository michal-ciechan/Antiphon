using Antiphon.Agents.Pty;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// The Codex agent-kind integration (docs/agent-kinds.md "Codex boundary"). It delegates to the
/// existing Codex code (<see cref="CodexLaunchArgs"/>, <see cref="CodexAccountBootstrap"/>) with no
/// behaviour change. This Core form composes launches; it creates no adapter, because the runner
/// adapter lives in the Runners layer: <c>CodexRunnerAgentKindIntegration</c> adds that, and it is
/// the form production composition registers. The launch-only form backs
/// <see cref="AgentKindIntegrations.Default"/>, the fallback of hand-built services and statics.
/// </summary>
public class CodexAgentKindIntegration : IAgentKindIntegration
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
}
