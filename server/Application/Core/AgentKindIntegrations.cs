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
    /// injected. It creates no adapters; production composition registers the runner forms in DI.
    /// <para>
    /// Herdr/Codex extraction slice 13b: the integrations live in their own projects (Codex:
    /// <c>src/Antiphon.Server.Codex</c>), which this layer cannot name, so the registry is filled by
    /// <see cref="RegisterDefaults"/> before first use: by the server assembly's module initializer
    /// and its composition root, and by a module initializer in each test assembly that builds services
    /// by hand. The property forwards every lookup to the registered registry at lookup time, so a
    /// service that captured it before registration still sees the registered integrations.
    /// A lookup before registration answers <see cref="NeutralAgentKindIntegration"/> for a kind with
    /// no integration project, exactly as the registered registry does, and throws for a kind in
    /// <see cref="IntegratedKinds"/>, so a missed registration fails loudly instead of silently
    /// dropping that kind's behaviour.
    /// </para>
    /// </summary>
    public static IAgentKindIntegrations Default { get; } = new RegisteredDefaults(runner: false);

    /// <summary>
    /// The runner registry: <c>AgentProtocolAdapterFactory</c>'s fallback when none is injected. Its
    /// integrations create the runner adapters. Filled by <see cref="RegisterDefaults"/> as
    /// <see cref="Default"/> is.
    /// </summary>
    public static IAgentKindIntegrations RunnerDefault { get; } = new RegisteredDefaults(runner: true);

    /// <summary>
    /// The kinds whose integration lives in its own project and must be registered before a default
    /// lookup: data, read only to fail a lookup before registration.
    /// </summary>
    internal static readonly AgentKind[] IntegratedKinds = [AgentKind.Codex];

    private static readonly object RegistrationGate = new();
    private static AgentKindIntegrations? _launchDefaults;
    private static AgentKindIntegrations? _runnerDefaults;
    private static IAgentKindIntegration[]? _registeredLaunch;
    private static IAgentKindIntegration[]? _registeredRunner;

    /// <summary>
    /// Fills <see cref="Default"/> (the launch forms) and <see cref="RunnerDefault"/> (the runner
    /// forms). Idempotent: the first registration wins and a later call with the same integration
    /// instances is a no-op, because test assemblies and the composition root may each register (they
    /// share one static instance per kind). A later call that registers a different set of kinds, or a
    /// different instance for a kind, throws, because the statics would then answer differently
    /// depending on which caller ran first.
    /// </summary>
    public static void RegisterDefaults(
        IReadOnlyList<IAgentKindIntegration> launch, IReadOnlyList<IAgentKindIntegration> runner)
    {
        ArgumentNullException.ThrowIfNull(launch);
        ArgumentNullException.ThrowIfNull(runner);
        lock (RegistrationGate)
        {
            if (_launchDefaults is not null)
            {
                if (!SameKinds(_registeredLaunch!, launch) || !SameKinds(_registeredRunner!, runner))
                {
                    throw new InvalidOperationException(
                        "The default agent-kind integrations are already registered with a different set of kinds.");
                }
                if (!SameInstances(_registeredLaunch!, launch) || !SameInstances(_registeredRunner!, runner))
                {
                    throw new InvalidOperationException(
                        "The default agent-kind integrations are already registered with a different integration "
                        + "instance for the same kind.");
                }
                return;
            }
            var launchDefaults = new AgentKindIntegrations(launch);
            var runnerDefaults = new AgentKindIntegrations(runner);
            _registeredLaunch = [.. launch];
            _registeredRunner = [.. runner];
            Volatile.Write(ref _runnerDefaults, runnerDefaults);
            Volatile.Write(ref _launchDefaults, launchDefaults);
        }
    }

    private static bool SameKinds(IAgentKindIntegration[] registered, IReadOnlyList<IAgentKindIntegration> candidate) =>
        registered.Select(integration => integration.Kind).Order()
            .SequenceEqual(candidate.Select(integration => integration.Kind).Order());

    // Kinds are unique within a registration (the constructor refuses a duplicate), so a kind names one instance.
    private static bool SameInstances(IAgentKindIntegration[] registered, IReadOnlyList<IAgentKindIntegration> candidate) =>
        candidate.All(integration => ReferenceEquals(
            registered.Single(existing => existing.Kind == integration.Kind), integration));

    public IAgentKindIntegration For(AgentKind kind) =>
        _byKind.TryGetValue(kind, out var integration) ? integration : new NeutralAgentKindIntegration(kind);

    /// <summary>The forwarding registry behind <see cref="Default"/> and <see cref="RunnerDefault"/>.</summary>
    private sealed class RegisteredDefaults(bool runner) : IAgentKindIntegrations
    {
        public IAgentKindIntegration For(AgentKind kind)
        {
            var registered = runner ? Volatile.Read(ref _runnerDefaults) : Volatile.Read(ref _launchDefaults);
            if (registered is not null)
                return registered.For(kind);
            if (IntegratedKinds.Contains(kind))
            {
                throw new InvalidOperationException(
                    $"No {kind} agent-kind integration is registered: AgentKindIntegrations.{(runner ? nameof(RunnerDefault) : nameof(Default))} "
                    + $"was read for {kind} before AgentKindIntegrations.RegisterDefaults ran. The server registers it from its "
                    + "composition root and module initializer; a test assembly that builds services by hand registers it in a "
                    + "module initializer (docs/agent-kinds.md \"Codex boundary\").");
            }
            return new NeutralAgentKindIntegration(kind);
        }
    }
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

    public bool OmitsReaderProgress => Kind == AgentKind.Grok;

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
