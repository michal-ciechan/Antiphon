using Antiphon.SessionRunner.Contracts;

namespace Antiphon.SessionRunner;

/// <summary>
/// The runner's Codex backend behind <see cref="ICodexRunnerBackend"/> (Herdr/Codex extraction slice 14).
/// It reads the runtime's CLI-version probe through a delegate, so a probe set on the runtime after
/// construction is the one every call sees, as before. Resume detection and the rollout id read moved here
/// verbatim from <c>SessionRunnerRuntime.RunnerSession</c> and <c>TranscriptSidecar</c>.
/// </summary>
internal sealed class CodexRunnerBackend : ICodexRunnerBackend
{
    private readonly Func<CodexCliVersionProbe?> _cliProbe;

    internal CodexRunnerBackend(Func<CodexCliVersionProbe?> cliProbe) => _cliProbe = cliProbe;

    // ---- R2 ------------------------------------------------------------------------------------

    public RunnerCodexCliVersionDto? CliSnapshot => _cliProbe()?.Snapshot;

    public void RequireSupportedModel(RunnerLaunchRequest request) => _cliProbe()?.RequireSupportedModel(request);

    public async Task<RunnerCodexCliVersionDto?> ProbeCliVersionAsync(RunnerCodexCliProbeRequest request, CancellationToken ct) =>
        _cliProbe() is { } probe ? await probe.ProbeAsync(request, false, ct) : null;

    // ---- R4 ------------------------------------------------------------------------------------

    internal static string? ReadRolloutSessionId(string rolloutPath)
    {
        var probe = new CodexRolloutProbe(rolloutPath);
        probe.Refresh(null, CodexRolloutProbe.LeadScanBytes);
        return probe.RolloutSessionId;
    }

    // ---- R6 ------------------------------------------------------------------------------------

    /// <summary>
    /// Codex's own resume vocabulary: <c>codex resume</c> / <c>codex fork</c> (subcommands, not
    /// flags — <c>codex --help</c>, 0.147.0). Deliberately separate from the Claude predicate
    /// (<c>RunnerSession.IsResumeLaunch</c>): Codex's <c>-c</c> is <c>--config</c>, not <c>--continue</c>,
    /// so reusing the Claude predicate would waive C3 on every configured launch.
    /// </summary>
    internal static bool IsResumeLaunch(IReadOnlyList<string> args) =>
        args.Any(a => a is "resume" or "fork");
}
