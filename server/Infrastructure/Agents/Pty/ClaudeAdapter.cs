using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Antiphon.Agents.Pty;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;

namespace Antiphon.Server.Infrastructure.Agents.Pty;

/// <summary>
/// Adapter for the Claude Code TUI. Wraps <see cref="ClaudeReadyDetector"/> and
/// <see cref="ClaudeCrunchedDetector"/> from the PTY library; falls back to
/// <see cref="ClaudeDoneDetector"/> behaviour when the crunched signal does not
/// land in the configured budget. Response text is post-processed by
/// <see cref="ClaudeResponseAnalyzer"/>.
/// </summary>
public sealed class ClaudeAdapter : IAgentProtocolAdapter
{
    private readonly PtyAgentRunner _runner = new();
    private readonly AgentRegistrySettings _settings;
    private readonly ClaudeReadyDetector _readyDetector;
    private readonly ClaudeCrunchedDetector _crunchedDetector;
    private readonly ILogger? _logger;
    private TaskCompletionSource? _firstPromptOutput;
    private bool _started;
    private Guid _sessionId;
    private string? _cwd;
    private AgentLaunchBlock? _launchBlock;
    private ClaudeEffortIntent _effortIntent = new();
    private bool _permissionBypassLaunch;
    private string? _exe;

    public ClaudeAdapter(IOptions<AgentRegistrySettings> options, ILogger? logger = null)
    {
        _settings = options.Value;
        _logger = logger;
        _readyDetector = new ClaudeReadyDetector
        {
            QuietPeriod = TimeSpan.FromMilliseconds(_settings.ClaudeReadyQuietPeriodMs),
            MaxWait = TimeSpan.FromMilliseconds(_settings.ClaudeReadyMaxWaitMs),
            MinTotalWait = TimeSpan.FromMilliseconds(_settings.ClaudeReadyMinTotalWaitMs),
        };
        _crunchedDetector = new ClaudeCrunchedDetector
        {
            MaxWait = TimeSpan.FromMilliseconds(_settings.ClaudeDoneMaxWaitMs),
        };
    }

    public Task<int> Exited => AgentExitObservation.CompatibilityAsync(Completion);
    public Task<AgentExitObservation> Completion => ObserveCompletionAsync();
    private async Task<AgentExitObservation> ObserveCompletionAsync()
    {
        var observation = await _runner.Completion;
        return new AgentExitObservation(observation.ExitCode, observation.ExitSignal);
    }
    public int? Pid => _runner.Pid;
    public AgentExitReason ExitReason => MapExitReason(_runner.ExitReason);
    public string? AuditDirectory => _runner.AuditDirectory;
    public AgentLaunchBlock? LaunchBlock => _launchBlock;

    public event Action<string>? OnTextDelta;

    public async Task StartAsync(AgentLaunchSpec spec, CancellationToken ct)
    {
        if (_started) throw new InvalidOperationException("ClaudeAdapter already started.");
        _started = true;
        _sessionId = spec.SessionId ?? Guid.NewGuid();
        _cwd = spec.Cwd;
        _effortIntent = ClaudeEffortIntent.Read(spec.Args);
        _permissionBypassLaunch = ClaudeBlockingPromptDetector.IsPermissionBypassLaunch(spec.Args);
        _exe = spec.Exe;

        _runner.OnData += ForwardData;

        await _runner.StartAsync(
            app: spec.Exe,
            commandLine: spec.Args.ToArray(),
            cwd: spec.Cwd,
            env: spec.Env.ToDictionary(kv => kv.Key, kv => kv.Value),
            cols: spec.Cols,
            rows: spec.Rows,
            memoryLimitMb: spec.MemoryLimitMb,
            ct: ct);
    }

    public Task<bool> KillAsync(TimeSpan timeout, CancellationToken ct)
        => _runner.KillAsync(timeout);

    public Task SendPromptAsync(string prompt, CancellationToken ct)
    {
        EnsureStarted();
        return Task.FromException(new Antiphon.Server.Application.Services.ProviderDialogInputRefusedException(
            Antiphon.SessionRunner.Contracts.ConditionalInputOutcomes.Unsupported));
    }

    public async Task<bool> WaitForFirstPromptOutputAsync(TimeSpan timeout, CancellationToken ct)
    {
        EnsureStarted();
        var firstPromptOutput = _firstPromptOutput
            ?? throw new InvalidOperationException("No prompt has been sent.");
        var delay = Task.Delay(timeout, ct);
        var completed = await Task.WhenAny(firstPromptOutput.Task, delay);
        if (completed == delay)
            ct.ThrowIfCancellationRequested();

        return completed == firstPromptOutput.Task;
    }

    public async Task SendInputAsync(string input, CancellationToken ct)
    {
        EnsureStarted();
        await _runner.WriteAsync(input, ct);
    }

    private Task WriteStartupAsync(string input, CancellationToken ct)
    {
        var screen = _runner.SnapshotScreen();
        var observation = ClaudeDialogObservation.Observe(screen);
        var allowed = observation.State == ClaudeDialogState.Clear;
        if (observation.Kind == ClaudeBlockingPromptKind.TrustFolder)
            allowed = ClaudeDialogActions.AllowsTrustKey(screen, input);
        else if (observation.Kind == ClaudeBlockingPromptKind.BypassPermissionsWarning)
            allowed = _permissionBypassLaunch && ClaudeDialogActions.AllowsBypassKey(screen, input);
        else if (observation.Kind == ClaudeBlockingPromptKind.EffortChoice && ClaudeEffortPrompt.Parse(screen) is { } menu)
            allowed = ClaudeDialogActions.AllowsEffortKey(screen, input, menu.Select(_effortIntent));
        return allowed ? _runner.WriteAsync(input, ct)
            : Task.FromException(new Antiphon.Server.Application.Services.ProviderDialogInputRefusedException(
                Antiphon.SessionRunner.Contracts.ConditionalInputOutcomes.ModalBlocked));
    }

    public Task ResizeAsync(int cols, int rows, CancellationToken ct)
    {
        EnsureStarted();
        ct.ThrowIfCancellationRequested();
        _runner.Resize(cols, rows);
        return Task.CompletedTask;
    }

    public async Task<bool> WaitForReadyAsync(CancellationToken ct)
    {
        EnsureStarted();
        // Visible output, then quiet, then the ClaudeReadyMinTotalWaitMs floor — all three inside
        // ClaudeReadyDetector, so the probe below is still strictly after the floor (the one window
        // where writes are accepted and silently DROPPED rather than buffered).
        if (!await _readyDetector.WaitAsync(_runner, ct))
            return false;

        var probeToken = ComposerInputProbe.TokenFor(_sessionId);
        var probeClock = System.Diagnostics.Stopwatch.StartNew();
        var result = await ClaudeStartupReadiness.RunAsync(
            probeToken,
            _ => Task.FromResult(_runner.SnapshotScreen()), WriteStartupAsync, _effortIntent,
            new ClaudeReadinessOptions(
                ComposerProbeOptions.FromMilliseconds(_settings.ClaudeInputProbeTimeoutMs,
                    _settings.ClaudeInputProbePollIntervalMs, _settings.ClaudeInputProbeRetypeIntervalMs,
                    _settings.ClaudeInputProbeClearTimeoutMs, _settings.ClaudeInputProbeMaxWrites),
                TimeSpan.FromMilliseconds(_settings.ClaudeTrustPromptSettleMs),
                TimeSpan.FromMilliseconds(_settings.ClaudeEffortPromptSettleMs),
                TimeSpan.FromMilliseconds(_settings.ClaudeReadyMaxWaitMs)),
            message => _logger?.LogInformation("Claude startup: {Detail}", message), Exited, ct,
            permissionBypassLaunch: _permissionBypassLaunch,
            onBypassAccepted: detail => _logger?.LogInformation(
                "Session {SessionId} accepted bypass-permissions dialog ({Detail}); exe={Exe} cliVersion={CliVersion}",
                _sessionId, detail, _exe ?? "unknown", "unknown"));
        if (result.Outcome == ClaudeReadinessOutcome.BypassFailed)
            _launchBlock = new(AgentLaunchBlockKind.BypassDialogNotCleared,
                ClaudeBlockingPromptDetector.FormatBypassDialogNotClearedReason(result.Detail));
        else if (result.Outcome == ClaudeReadinessOutcome.EffortFailed)
            _launchBlock = new(AgentLaunchBlockKind.EffortDialogNotCleared, result.Detail);
        else if (result.Outcome == ClaudeReadinessOutcome.TrustFailed)
            _launchBlock = new(AgentLaunchBlockKind.TrustDialogNotCleared,
                ClaudeBlockingPromptDetector.FormatTrustDialogNotClearedReason(_cwd, result.TrustLayout, result.Detail));
        if (result.Outcome == ClaudeReadinessOutcome.ProbeFailed)
            _logger?.LogError(
                "Session {SessionId} is NOT reading input: the probe token '{Token}' failed ({Detail}) after "
                + "{Elapsed:F1}s and {Writes} write(s). The TUI is painted but deaf; reporting the launch as not ready.",
                _sessionId, probeToken, result.Detail, probeClock.Elapsed.TotalSeconds, result.Writes);
        else if (!result.Ready) _logger?.LogError("Claude startup failed: {Outcome}; {Detail}", result.Outcome, result.Detail);
        return result.Ready;
    }

    public async Task<AgentTurnResult> WaitForTurnCompleteAsync(CancellationToken ct)
    {
        EnsureStarted();
        var done = await _crunchedDetector.WaitAsync(_runner, ct);
        var raw = _runner.SnapshotText();
        return new AgentTurnResult(
            TurnCompleted: done,
            ResponseText: ClaudeResponseAnalyzer.ExtractResponse(raw),
            IsAskingQuestion: ClaudeResponseAnalyzer.IsAskingQuestion(raw),
            RawSnapshot: raw);
    }

    public string SnapshotRawOutput()
    {
        EnsureStarted();
        return _runner.SnapshotText();
    }

    public Task<string> SnapshotRawOutputAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(SnapshotRawOutput());
    }

    public string SnapshotRenderedScreen()
    {
        EnsureStarted();
        return _runner.SnapshotScreen();
    }

    public async ValueTask DisposeAsync()
    {
        _runner.OnData -= ForwardData;
        await _runner.DisposeAsync();
    }

    private void EnsureStarted()
    {
        if (!_started) throw new InvalidOperationException("ClaudeAdapter not started.");
    }

    private void ForwardData(string chunk)
    {
        _firstPromptOutput?.TrySetResult();
        OnTextDelta?.Invoke(chunk);
    }

    private static AgentExitReason MapExitReason(PtyExitReason reason) => reason switch
    {
        PtyExitReason.ProcessExited => AgentExitReason.ProcessExited,
        PtyExitReason.KilledByRequest => AgentExitReason.KilledByRequest,
        PtyExitReason.MemoryKilled => AgentExitReason.MemoryKilled,
        _ => AgentExitReason.Unknown
    };
}
