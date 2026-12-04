using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// The registry behind <see cref="IAgentKindIntegrations"/>: the registered integration for a kind,
/// or <see cref="NeutralAgentKindIntegration"/> for a kind with no kind-specific behaviour in the
/// operations the boundary covers. Owner: docs/agent-kinds.md "Codex boundary".
/// </summary>
public sealed class AgentKindIntegrations : IAgentKindIntegrations
{
    private readonly Dictionary<AgentKind, IAgentKindIntegration> _byKind = [];

    public AgentKindIntegrations(IEnumerable<IAgentKindIntegration> integrations)
    {
        foreach (var integration in integrations)
        {
            if (!_byKind.TryAdd(integration.Kind, integration))
                throw new InvalidOperationException($"Two agent-kind integrations are registered for {integration.Kind}.");
        }
        foreach (var kind in Enum.GetValues<AgentKind>())
            _byKind.TryAdd(kind, new NeutralAgentKindIntegration(kind));
    }

    /// <summary>
    /// The launch-only registry: hand-built services and static callers use it when no registry is
    /// injected. It creates no adapters; production composition registers the runner forms.
    /// </summary>
    public static IAgentKindIntegrations Default { get; } = new AgentKindIntegrations([new CodexAgentKindIntegration()]);

    public IAgentKindIntegration For(AgentKind kind) =>
        _byKind.TryGetValue(kind, out var integration) ? integration : new NeutralAgentKindIntegration(kind);
}

/// <summary>A kind with no kind-specific behaviour in the operations the boundary covers.</summary>
public sealed class NeutralAgentKindIntegration(AgentKind kind) : IAgentKindIntegration
{
    public AgentKind Kind => kind;

    public IAgentProtocolAdapter? CreateAdapter(AgentAdapterContext context) => null;

    /// <summary>
    /// No neutral-kind adapter reports a startup-failure outcome today. If one does, the reason merges
    /// exactly as it always has for every kind (before slice 9 the merge was unconditional): the shared
    /// <see cref="Antiphon.Agents.Pty.StartupFailureReason.Merge"/>, which keeps the exit code.
    /// </summary>
    public string MergeStartupFailureReason(string? existing, string outcome, int? exitCode) =>
        Antiphon.Agents.Pty.StartupFailureReason.Merge(existing, outcome, exitCode);

    public AgentKindLaunchContribution ComposeLaunch(AgentKindLaunchContext context) => AgentKindLaunchContribution.None;

    public IReadOnlyList<string>? InstructionArgs(string instructions) => null;

    public string? LaunchEffort(AgentModelLevel level) => null;

    public bool RequiresProviderKeyName => false;

    public ProviderEndpointProjection.Projected? ProjectProviderEndpoint(string url, string? keyPlaceholder) => null;

    public IAgentKindDeliveryEvidence DeliveryEvidence => NeutralDeliveryEvidence.Instance;

    /// <summary>The parser's plain ANSI strip, empty for a null buffer.</summary>
    public string CleanUsageScreen(string? rawBuffer) => Antiphon.Agents.Pty.AnsiStripper.Clean(rawBuffer) ?? string.Empty;

    public AgentUsagePanel? ReadUsagePanel(string stripped) => null;

    /// <summary>No CLI-version evidence is shown for a neutral kind.</summary>
    public string? CliVersionDisplayError(Antiphon.SessionRunner.Contracts.RunnerCodexCliVersionDto? sample, DateTimeOffset now) => null;

    public bool? CliVersionDisplayStale(Antiphon.SessionRunner.Contracts.RunnerCodexCliVersionDto? sample, DateTimeOffset now) => null;

    /// <summary>No integration ladder: the caller's own arm for the kind applies.</summary>
    public string? LevelModel(AgentModelLevel level) => null;

    public Antiphon.SessionRunner.Contracts.CodexCliVersion? MinimumCliVersionForModel(string? model) => null;

    public bool PinsWarmModel(AgentModelLevel level) => false;

    public AgentKindRunnerAdmission RunnerAdmission => AgentKindRunnerAdmission.None;

    /// <summary>False here; the generic kinds that take pinned instructions are answered by their callers.</summary>
    public bool SupportsPinnedInstructions => false;

    public AgentTuiRunnerProfile? TuiRunnerProfile(IReadOnlyList<string>? profileArguments) => null;

    public AgentKindSpecialistSupport Specialist => AgentKindSpecialistSupport.None;

    /// <summary>No runner sign-in preflight for a neutral kind.</summary>
    public string? RunnerAuthProvider => null;

    public bool RunnerAuthProbeEnabled(Antiphon.Server.Application.Settings.PhoneHomeRunnerEntry entry) => false;

    public Antiphon.Server.Application.Exceptions.ProviderSignInRequiredException? RunnerSignInRequired(
        Antiphon.Server.Application.Settings.PhoneHomeRunnerEntry entry, string runnerId) => null;

    public IReadOnlyList<string> RunnerRefusedCredentialEnvNames => [];

    public AgentKindRunnerHome? RunnerHome(Antiphon.Server.Application.Settings.PhoneHomeRunnerEntry entry) => null;

    /// <summary>The caller's own arm for the kind applies.</summary>
    public string? TranscriptFormat => null;

    public AgentKindRunnerVersionLine? RunnerVersionLine => null;
}

/// <summary>
/// No kind-specific delivery evidence: no pointer delivery, no Working indicator, no boot-wedge
/// clause, and submit judged by the service's own rules for the kind.
/// </summary>
public sealed class NeutralDeliveryEvidence : IAgentKindDeliveryEvidence
{
    public static NeutralDeliveryEvidence Instance { get; } = new();

    private NeutralDeliveryEvidence() { }

    public bool UsesPointerDelivery => false;

    public bool PointerComposerIsComplete(string screen, string body) => false;

    public int PointerComposerPrefixLength(string screen, string body) => 0;

    public bool JudgesSubmitFromComposer => false;

    public bool IsWorking(string screen) => false;

    public string? BootWedgeHint(string screen) => null;
}
