using Antiphon.SessionRunner.Contracts;

namespace Antiphon.SessionRunner;

/// <summary>
/// Codex boundary in the session runner (owner decision 2026-12-01, Herdr/Codex extraction slice 14;
/// docs/agent-kinds.md §6 "Codex boundary", runner part): non-Codex runner code reaches the runner's
/// Codex code only through this interface. The sealed implementation is <see cref="CodexRunnerBackend"/>,
/// one per <c>SessionRunnerRuntime</c>; its only state is the runtime's CLI-version probe. The
/// R-groups name the operations (the runner map in docs/agent-kinds.md). Static members are the
/// stateless parts every caller needs without a runtime: the Windows launch policy, refusal mapping,
/// transcript tailing, the rollout id read, resume detection and the auth provider name. Each one
/// forwards to the same Codex type the caller named before, with the same arguments.
/// <c>CodexRunnerBoundaryGuardTests</c> keeps the rest of the runner from naming the Codex types. Since
/// slice 15 this code is its own assembly, <c>src/Antiphon.SessionRunner.Codex</c>, which the runner references.
/// </summary>
internal interface ICodexRunnerBackend
{
    /// <summary>
    /// Builds the backend for a runtime. <paramref name="cliProbe"/> reads the runtime's current probe on
    /// every call (the runtime's property is settable after construction).
    /// </summary>
    static ICodexRunnerBackend Create(Func<CodexCliVersionProbe?> cliProbe) => new CodexRunnerBackend(cliProbe);

    // R1: the Windows launch policy and Codex launch refusals.

    /// <summary>CARD-0497: rewrites a recognized npm Codex shim to node.exe + codex.js and applies the launcher-aware budget.</summary>
    static RunnerLaunchRequest ApplyWindowsLaunchPolicy(RunnerLaunchRequest request, bool useHerdr) =>
        CodexWindowsLaunchPolicy.Apply(request, useHerdr);

    /// <summary>A Codex launch refusal (409 with its code as the problem type).</summary>
    static bool IsLaunchRefusal(Exception ex) => ex is CodexLaunchException;

    /// <summary>A Codex launch refusal whose code is <see cref="CodexLaunchProblemTypes.CliModelUnsupported"/>.</summary>
    static bool IsCliModelUnsupported(Exception ex) =>
        ex is CodexLaunchException refusal && refusal.Code == CodexLaunchProblemTypes.CliModelUnsupported;

    /// <summary>Problem details for an exception <see cref="IsLaunchRefusal"/> accepted.</summary>
    static IResult MapLaunchRefusal(Exception ex) => CodexLaunchProblemMapper.Map((CodexLaunchException)ex);

    // R2: the CLI-version probe.

    /// <summary>The capability feature the runner advertises for the CLI-version probe.</summary>
    const string CliVersionCapability = CodexCliVersionProbe.Capability;

    /// <summary>The probe's last default-launcher answer, or null when this runtime has no probe.</summary>
    RunnerCodexCliVersionDto? CliSnapshot { get; }

    /// <summary>Refuses a launch whose Codex model needs a newer CLI than the runner's; no probe admits.</summary>
    void RequireSupportedModel(RunnerLaunchRequest request);

    /// <summary>One probe of the requested launcher (never forced), or null when this runtime has no probe.</summary>
    Task<RunnerCodexCliVersionDto?> ProbeCliVersionAsync(RunnerCodexCliProbeRequest request, CancellationToken ct);

    // R3: transcript tailing (Codex rollout JSONL).

    /// <summary>A Codex rollout tailer; the parameters are the tailer constructor's, with the same defaults.</summary>
    static ITranscriptTailer CreateTranscriptTailer(
        Guid sessionId,
        string cwd,
        SessionRunnerEventHub events,
        ILogger logger,
        TranscriptClaimRegistry? claims = null,
        SessionInputLog? inputLog = null,
        DateTime? firstInputUtc = null,
        DateTime? childStartUtc = null,
        bool resumeLaunch = false,
        string? knownTranscriptPath = null,
        string? sessionsRoot = null,
        Action<string, string>? onBound = null,
        Action? onUnbound = null,
        string? apiErrorTimeZoneId = null) =>
        new CodexTranscriptTailer(
            sessionId, cwd, events, logger,
            claims: claims,
            inputLog: inputLog,
            firstInputUtc: firstInputUtc,
            childStartUtc: childStartUtc,
            resumeLaunch: resumeLaunch,
            knownTranscriptPath: knownTranscriptPath,
            sessionsRoot: sessionsRoot,
            onBound: onBound,
            onUnbound: onUnbound,
            apiErrorTimeZoneId: apiErrorTimeZoneId);

    /// <summary><c>{CODEX_HOME}/sessions</c>: the launch env first, then this process's, then <c>~/.codex</c>.</summary>
    static string ResolveSessionsRoot(IReadOnlyDictionary<string, string>? launchEnv) =>
        CodexTranscriptTailer.ResolveSessionsRoot(launchEnv);

    /// <summary>The zone the API-error normaliser reads timestamps in: the launch's <c>TZ</c>, else this host's.</summary>
    static string ResolveApiErrorTimeZoneId(IReadOnlyDictionary<string, string>? launchEnv) =>
        CodexTranscriptTailer.ResolveApiErrorTimeZoneId(launchEnv);

    // R4: the rollout probe.

    /// <summary>The rollout's own session id from a lead scan of <paramref name="rolloutPath"/>, or null.</summary>
    static string? ReadRolloutSessionId(string rolloutPath) => CodexRunnerBackend.ReadRolloutSessionId(rolloutPath);

    // R5: the auth probe.

    /// <summary>The provider name the Codex auth probe answers for (<c>"codex"</c>).</summary>
    const string AuthProviderName = CodexAuthProbe.ProviderName;

    /// <summary>The registered Codex auth probe (see <c>CodexRunnerComposition.AddCodexAuthProbe</c>).</summary>
    static IProviderAuthProbe AuthProbe(IServiceProvider services) => services.GetRequiredService<CodexAuthProbe>();

    // R6: resume detection.

    /// <summary>
    /// Codex's own resume vocabulary: <c>codex resume</c> / <c>codex fork</c> (subcommands, not flags).
    /// Separate from the Claude predicate: Codex's <c>-c</c> is <c>--config</c>, not <c>--continue</c>.
    /// </summary>
    static bool IsResumeLaunch(IReadOnlyList<string> args) => CodexRunnerBackend.IsResumeLaunch(args);

    // R7: the subscription quota probe (slice 15).

    /// <summary>
    /// The registered quota probe singleton (see <c>CodexRunnerComposition.AddCodexRunner</c>), which the
    /// phone-home dispatcher takes as its <c>codexQuota</c> argument.
    /// </summary>
    static ICodexQuotaProbe QuotaProbe(IServiceProvider services) => services.GetRequiredService<CodexSubscriptionUsageProbe>();
}
