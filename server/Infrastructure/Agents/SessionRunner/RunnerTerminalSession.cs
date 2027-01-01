using Antiphon.Agents.Pty;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Infrastructure.Agents.SessionRunner;

internal sealed class RunnerTerminalSession
{
    private readonly ISessionRunnerClient _client;
    // Production waits stay on TimeProvider.System. A test clock advances once per poll so a
    // stalled delay cannot eat the deadline before the next read.
    private readonly TimeProvider _time;
    private readonly ILogger? _logger;
    // CARD-0679 R5 repair 2: a remote client follows the runner's current connection, so an exit
    // watcher left running after its adapter was released would poll the replacement connection.
    private readonly CancellationTokenSource _watcher = new();
    private Guid _sessionId;
    private bool _started;
    private bool _wrote;
    private DateTime? _acceptedGeneration;
    private string? _backend;
    private ClaudeEffortIntent _effortIntent = new();

    public RunnerTerminalSession(ISessionRunnerClient client, TimeProvider? time = null, ILogger? logger = null)
    {
        _client = client;
        _time = time ?? TimeProvider.System;
        _logger = logger;
    }

    public Guid SessionId => _sessionId;
    public DateTime StartedAt { get; private set; }
    public DateTime? AcceptedStartedAt => _acceptedGeneration;
    public int? Pid { get; private set; }
    public AgentExitReason ExitReason { get; private set; } = AgentExitReason.Unknown;

    /// <summary>
    /// Cause observed by the last <see cref="KillGenerationAsync"/>, not by the exit watcher.
    /// Null when that call did not report one (including <see cref="AgentExitReason.Unknown"/>).
    /// </summary>
    public AgentExitReason? GenerationKillCause { get; private set; }
    public Task<int> Exited { get; private set; } = Task.FromResult(-1);
    private readonly TaskCompletionSource<AgentExitObservation> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task<AgentExitObservation> Completion => _completion.Task;

    public async Task StartAsync(AgentLaunchSpec spec, CancellationToken ct)
    {
        if (_started)
            throw new InvalidOperationException("Runner terminal session already started.");
        if (spec.SessionId is not Guid sessionId || sessionId == Guid.Empty)
            throw new InvalidOperationException("AgentLaunchSpec.SessionId is required for session runner launches.");

        _sessionId = sessionId;
        _acceptedGeneration = spec.AcceptedStartedAt;
        _effortIntent = ClaudeEffortIntent.Read(spec.Args);
        var session = await _client.StartAsync(sessionId, spec, ct);
        StartedAt = session.StartedAt;
        _backend = session.Backend;
        Pid = session.Pid;
        ExitReason = session.ExitReason;
        Exited = WaitForExitAsync(sessionId, _watcher.Token);
        _started = true;
    }

    /// <summary>
    /// Adopt a runner session this process did not start (CARD-0340). Requires the runner to
    /// report Running with no Pending herdr wait. <see cref="StartedAt"/> is copied from the
    /// runner so Claude/Grok <c>MinTotalWait</c> floors are already satisfied on a minutes-old
    /// process.
    /// </summary>
    public async Task AttachAsync(Guid sessionId, CancellationToken ct)
    {
        if (_started)
            throw new InvalidOperationException("Runner terminal session already started.");
        if (sessionId == Guid.Empty)
            throw new InvalidOperationException("sessionId is required to attach a runner session.");

        SessionRunnerSessionDto session;
        try
        {
            session = await _client.GetAsync(sessionId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException(
                $"Cannot attach: session runner does not know session {sessionId}.", ex);
        }

        if (!string.Equals(session.Status, "Running", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Cannot attach: runner session {sessionId} is {session.Status}.");
        }

        if (!string.IsNullOrEmpty(session.Pending))
        {
            throw new InvalidOperationException(
                $"Cannot attach: runner session {sessionId} is pending ({session.Pending}).");
        }

        _sessionId = sessionId;
        StartedAt = session.StartedAt;
        _backend = session.Backend;
        _acceptedGeneration = session.AcceptedStartedAt;
        Pid = session.Pid;
        ExitReason = session.ExitReason;
        Exited = WaitForExitAsync(sessionId, _watcher.Token);
        _started = true;
    }

    public async Task WriteAsync(string input, CancellationToken ct)
    {
        EnsureStarted();
        await _client.SendInputAsync(_sessionId, input, ct);
        _wrote = true;
    }

    /// <summary>
    /// CARD-2785: runs one prompt submission. Once its body is written, a runner that refuses the Enter says
    /// nothing about the prompt, so the caller hears "uncertain" instead of a refusal.
    /// </summary>
    internal async Task SubmitPromptAsync(Func<Task> submit)
    {
        _wrote = false;
        try
        {
            await submit();
        }
        catch (Exception ex) when (_wrote && ex is ServiceUnavailableException
            or ProviderDialogInputRefusedException { Reason: ConditionalInputOutcomes.ObservationUnknown })
        {
            throw new InputDeliveryUncertainException(_sessionId);
        }
    }

    internal async Task WriteGuardedAsync(string input, CancellationToken ct,
        ClaudeDialogInputIntent intent = ClaudeDialogInputIntent.None)
    {
        EnsureStarted();
        var observation = await new ProviderDialogObservationService(_client).ReadAsync(_sessionId, ct);
        if (_acceptedGeneration is not { } generation)
            throw new ProviderDialogInputRefusedException(ConditionalInputOutcomes.ObservationUnknown);
        var request = ProviderDialogObservationService.Request(observation, _sessionId, generation, input, intent);
        ProviderDialogObservationService.RequireWritten(await _client.SendConditionalInputAsync(_sessionId, request, ct));
        _wrote = true;
    }

    /// <summary>
    /// CARD-1668: a startup keystroke refused as <c>stale-observation</c> (output arrived between
    /// the snapshot and the write) is re-observed and re-sent at most this many times in all.
    /// </summary>
    internal const int StartupStaleObservationAttempts = 3;

    private static readonly TimeSpan StartupStaleObservationRetryDelay = TimeSpan.FromMilliseconds(50);

    internal async Task WriteStartupAsync(string input, CancellationToken ct)
    {
        ClaudeDialogInputIntent? firstIntent = null;
        var heldUnclassified = false;
        var attempt = 0;
        while (true)
        {
            var snapshot = await GetScreenSnapshotAsync(ct);
            var screen = snapshot.RenderedScreen;
            var kind = ClaudeBlockingPromptDetector.Detect(screen)?.Kind;
            var intent = kind == ClaudeBlockingPromptKind.TrustFolder ? ClaudeDialogInputIntent.StartupTrust
                : kind == ClaudeBlockingPromptKind.EffortChoice && ClaudeEffortPrompt.Parse(screen) is { } menu
                    ? menu.Select(_effortIntent) switch
                    {
                        ClaudeEffortOption.Keep => ClaudeDialogInputIntent.StartupEffortKeep,
                        ClaudeEffortOption.Switch => ClaudeDialogInputIntent.StartupEffortSwitch,
                        _ => ClaudeDialogInputIntent.None
                    } : ClaudeDialogInputIntent.None;
            // A pre-composer banner (or any frame the reader cannot classify yet) is not a
            // refusal and not a stale-observation attempt. Write nothing and re-read inside
            // the caller's probe budget. Custody failures and a Blocked dialog still refuse
            // immediately below.
            if (intent == ClaudeDialogInputIntent.None && UnclassifiedCustodyHolds(snapshot.Dialog))
            {
                heldUnclassified = true;
                await Task.Delay(StartupStaleObservationRetryDelay, ct);
                continue;
            }
            if (heldUnclassified && (intent != ClaudeDialogInputIntent.None
                || snapshot.Dialog?.State == ProviderDialogState.Blocked))
                throw new ProviderDialogInputRefusedException(ConditionalInputOutcomes.ModalBlocked);
            // A dialog key whose dialog was already gone on the first snapshot must not be
            // typed into the composer that replaces the banner. The probe token and the
            // Ctrl+U that clears it are the inputs this wait exists for.
            if (heldUnclassified && !IsComposerProbeClearance(input))
                throw new ProviderDialogInputRefusedException(ConditionalInputOutcomes.StaleObservation);
            // The caller chose this input for the screen it saw. A re-observed screen that now
            // calls for another intent (a trust dialog gone, an effort menu moved) is not the
            // screen the input answers, so it keeps the refusal instead of re-sending.
            firstIntent ??= intent;
            if (intent != firstIntent)
                throw new ProviderDialogInputRefusedException(ConditionalInputOutcomes.StaleObservation);
            if (_acceptedGeneration is not { } generation)
                throw new ProviderDialogInputRefusedException(ConditionalInputOutcomes.ObservationUnknown);
            var request = ProviderDialogObservationService.Request(snapshot.Dialog, _sessionId, generation, input, intent);
            var result = await _client.SendConditionalInputAsync(_sessionId, request, ct);
            attempt++;
            // StaleObservation guarantees ZERO backend bytes, so the same input may be re-sent
            // against a fresh snapshot, within the caller's readiness deadline. Written/Unknown and
            // every other result are terminal: never replay a keystroke that may have arrived.
            // Unclassified-frame waits above do not increment this count.
            if (result.Outcome != ConditionalInputOutcomes.StaleObservation || attempt >= StartupStaleObservationAttempts)
            {
                ProviderDialogObservationService.RequireWritten(result);
                return;
            }
            await Task.Delay(StartupStaleObservationRetryDelay, ct);
        }
    }

    /// <summary>
    /// Custody is valid and the frame is neither Clear nor Blocked. A null observation,
    /// a foreign session, an empty runtime epoch, unknown input history, or a generation
    /// mismatch is a real observation-unknown and must not wait.
    /// </summary>
    private bool UnclassifiedCustodyHolds(ProviderDialogObservation? observation)
    {
        if (_acceptedGeneration is not { } generation)
            return false;
        if (observation is null || observation.SessionId != _sessionId || observation.RuntimeEpoch == Guid.Empty
            || !observation.InputHistoryKnown
            || !SessionGeneration.Equal(observation.AcceptedStartedAt, generation))
            return false;
        return observation.State != ProviderDialogState.Clear && observation.State != ProviderDialogState.Blocked;
    }

    // The startup probe writes its token, then Ctrl+U. Both may follow an unclassified
    // banner. A dialog key is neither, and must not land in the composer.
    private static bool IsComposerProbeClearance(string input) =>
        input == ComposerInputProbe.KillLine || IsComposerProbeToken(input);

    private static bool IsComposerProbeToken(string input)
    {
        if (input.Length < 2)
            return false;
        foreach (var c in input)
        {
            if (!char.IsAsciiLetterOrDigit(c))
                return false;
        }
        return true;
    }

    internal async Task SendGuardedLineAsync(string line, CancellationToken ct)
    {
        await WriteGuardedAsync(PtyInputEncoding.EncodeBody(line), ct);
        await Task.Delay(20, ct);
        await WriteGuardedAsync("\r", ct);
    }

    public Task<RunnerConditionalInputResult> WriteConditionalAsync(
        RunnerConditionalInputRequest request, CancellationToken ct)
    {
        EnsureStarted();
        return _client.SendConditionalInputAsync(_sessionId, request, ct);
    }

    public async Task SendLineAsync(string line, CancellationToken ct)
    {
        EnsureStarted();
        // LF-normalized and bracket-wrapped when multi-line (PtyInputEncoding REQUIREMENT). This
        // path delivered the interactive/card boot prompts RAW: a CRLF prompt's trailing CR fell
        // inside the TUI's paste window, folded to a newline, and the whole prompt sat stranded
        // unsubmitted in the composer (live miss 2026-08-08 — "agent never came back" after a
        // supervised restart). The submitting CR stays a separate, delayed, unbracketed write.
        await WriteAsync(PtyInputEncoding.EncodeBody(line), ct);
        await Task.Delay(20, ct);
        await WriteAsync("\r", ct);
    }

    public async Task ClearLiveBufferAsync(CancellationToken ct)
    {
        EnsureStarted();
        await _client.ClearLiveBufferAsync(_sessionId, ct);
    }

    public async Task<string> SnapshotTextAsync(CancellationToken ct)
    {
        return (await GetSnapshotAsync(ct)).RawOutput;
    }

    public async Task<string> SnapshotScreenAsync(CancellationToken ct)
    {
        return (await GetScreenSnapshotAsync(ct)).RenderedScreen;
    }

    public Task<SessionRunnerSnapshotDto> GetScreenSnapshotAsync(CancellationToken ct)
    {
        EnsureStarted();
        return RefusalTolerantReadAsync("snapshot", token => _client.GetScreenSnapshotAsync(_sessionId, token), ct);
    }

    /// <summary>
    /// CARD-0574 D-1: one runner snapshot per readiness decision so raw text and the
    /// rendered screen are the same frame.
    /// </summary>
    public Task<SessionRunnerSnapshotDto> GetSnapshotAsync(CancellationToken ct)
    {
        EnsureStarted();
        return RefusalTolerantReadAsync("snapshot", token => _client.GetSnapshotAsync(_sessionId, token), ct);
    }

    public async Task<long> GetLastSequenceAsync(CancellationToken ct)
    {
        EnsureStarted();
        // CARD-1766: a pty session record is an in-memory sequence. Herdr's single-session
        // GET also runs pane.get, process-info and a status refresh, and an old runner
        // omits Backend. Both stay on the buffer route, which returns the runner's current
        // LastSequence on every call. The sequence is not cached in this process.
        if (SequencePollRoute.UsesSessionRecord(_backend))
            return (await RefusalTolerantReadAsync("session", token => _client.GetAsync(_sessionId, token), ct)).LastSequence;
        return (await RefusalTolerantReadAsync("buffer", token => _client.GetBufferAsync(_sessionId, token), ct)).LastSequence;
    }

    public async Task<bool> WaitForOutputAsync(
        Func<string, bool> predicate,
        TimeSpan timeout,
        CancellationToken ct)
    {
        EnsureStarted();
        var deadline = UtcNow() + timeout;
        // A pty frame moves with LastSequence under one lock, so holding it until the
        // next session read is not a time cache. Herdr's screen is a pane.read, and an
        // old runner omits Backend: both keep a snapshot on every poll.
        var sequenceTracksFrame = string.Equals(_backend, SessionBackends.PtyHost, StringComparison.Ordinal);
        long? heldSequence = null;
        string? heldText = null;
        while (UtcNow() < deadline)
        {
            string text;
            if (sequenceTracksFrame)
            {
                var session = await _client.GetAsync(_sessionId, ct);
                if (heldText is null || session.LastSequence != heldSequence)
                {
                    var frame = await GetSnapshotAsync(ct);
                    heldText = frame.RawOutput;
                    heldSequence = frame.LastSequence;
                }

                text = heldText;
            }
            else
            {
                text = await SnapshotTextAsync(ct);
            }

            if (predicate(text))
                return true;

            try { await PollDelayAsync(ct); }
            catch (OperationCanceledException) { return false; }
        }

        return false;
    }

    public async Task<bool> WaitForQuietAsync(
        TimeSpan quietPeriod,
        TimeSpan maxWait,
        CancellationToken ct)
    {
        var deadline = UtcNow() + maxWait;
        var lastSequence = await GetLastSequenceAsync(ct);
        var lastChange = UtcNow();

        while (UtcNow() < deadline)
        {
            try { await PollDelayAsync(ct); }
            catch (OperationCanceledException) { return false; }

            var currentSequence = await GetLastSequenceAsync(ct);
            if (currentSequence != lastSequence)
            {
                lastSequence = currentSequence;
                lastChange = UtcNow();
                continue;
            }

            if (UtcNow() - lastChange >= quietPeriod)
                return true;
        }

        return false;
    }

    /// <summary>
    /// Quiet cannot count until the snapshot has visible child output (CARD-0052).
    /// Lockstep with <c>PtyAgentRunner.WaitForQuietAfterVisibleAsync</c>: poll until
    /// visible, then wait <paramref name="quietPeriod"/> of no further sequence
    /// change. Returns false if <paramref name="maxWait"/> expires at either stage.
    /// </summary>
    public async Task<bool> WaitForQuietAfterVisibleAsync(
        TimeSpan quietPeriod,
        TimeSpan maxWait,
        CancellationToken ct,
        Func<CancellationToken, Task>? observeAsync = null)
    {
        var deadline = UtcNow() + maxWait;

        while (UtcNow() < deadline)
        {
            if (observeAsync is not null)
                await observeAsync(ct);

            if (VisiblePtyOutput.HasVisibleOutput(await SnapshotTextAsync(ct)))
                break;

            try { await PollDelayAsync(ct); }
            catch (OperationCanceledException) { return false; }
        }

        if (!VisiblePtyOutput.HasVisibleOutput(await SnapshotTextAsync(ct)))
            return false;

        var lastSequence = await GetLastSequenceAsync(ct);
        var lastChange = UtcNow();

        while (UtcNow() < deadline)
        {
            if (observeAsync is not null)
                await observeAsync(ct);

            try { await PollDelayAsync(ct); }
            catch (OperationCanceledException) { return false; }

            var currentSequence = await GetLastSequenceAsync(ct);
            if (currentSequence != lastSequence)
            {
                lastSequence = currentSequence;
                lastChange = UtcNow();
                continue;
            }

            if (UtcNow() - lastChange >= quietPeriod)
                return true;
        }

        return false;
    }

    public async Task ResizeAsync(int cols, int rows, CancellationToken ct)
    {
        EnsureStarted();
        await _client.ResizeAsync(_sessionId, cols, rows, ct);
    }

    public async Task<bool> KillAsync(CancellationToken ct)
    {
        EnsureStarted();
        var session = await _client.KillAsync(_sessionId, ct);
        ExitReason = session.ExitReason;
        return session.Status == "Exited" || session.ExitCode is not null || session.ExitSignal is > 0;
    }

    public async Task<bool> KillGenerationAsync(DateTime expectedAcceptedStartedAt, CancellationToken ct)
    {
        GenerationKillCause = null;
        if (_sessionId == Guid.Empty)
            return false;
        if (!SessionGeneration.Equal(_acceptedGeneration, expectedAcceptedStartedAt))
            return false;

        var result = await _client.KillGenerationAsync(_sessionId, expectedAcceptedStartedAt, ct);
        var cause = RunnerContractMapper.MapExitReason(result.ExitReason ?? "");
        if (cause != AgentExitReason.Unknown)
        {
            GenerationKillCause = cause;
            ExitReason = cause;
        }

        return result.Killed;
    }

    /// <summary>
    /// Ends the exit watcher: the adapter that owns this session was disposed, so nothing reads its
    /// exit any more and no further Get is sent. Cancellation completes <see cref="Exited"/> with -1.
    /// A failed runner read does not.
    /// </summary>
    public void StopWatching() => _watcher.Cancel();

    private async Task<int> WaitForExitAsync(Guid sessionId, CancellationToken ct)
    {
        var failureStreak = 0;
        var notFoundStreak = 0;
        while (!ct.IsCancellationRequested)
        {
            TimeSpan delay;
            try
            {
                var session = await _client.GetAsync(sessionId, ct);
                failureStreak = 0;
                notFoundStreak = 0;
                if (_acceptedGeneration is { } mine
                    && session.AcceptedStartedAt is { } current
                    && !SessionGeneration.Equal(current, mine))
                {
                    _completion.TrySetResult(new(null));
                    return -1;
                }

                if (session.Status == "Exited")
                {
                    if (_acceptedGeneration is { } expected
                        && session.AcceptedStartedAt is { } exitedGen
                        && !SessionGeneration.Equal(exitedGen, expected))
                    {
                        _completion.TrySetResult(new(null));
                        return -1;
                    }

                    ExitReason = session.ExitReason;
                    _completion.TrySetResult(new(session.ExitCode, session.ExitSignal, session.ExitStopIntent));
                    return new AgentExitObservation(session.ExitCode, session.ExitSignal, session.ExitStopIntent).CompatibilityCode;
                }

                delay = TimeSpan.FromMilliseconds(250);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                _completion.TrySetResult(new(null));
                return -1;
            }
            catch (Exception ex)
            {
                failureStreak++;
                LogExitReadFailure(ex, failureStreak);
                // CARD-0591: neither a 404 nor absence from an unversioned list proves exit
                // across a reconnect. Only consecutive misses extend the ordinary backoff.
                notFoundStreak = ex is HttpRequestException { StatusCode: System.Net.HttpStatusCode.NotFound }
                    or HttpException { StatusCode: 404 } ? notFoundStreak + 1 : 0;
                delay = notFoundStreak switch
                {
                    6 => TimeSpan.FromSeconds(8),
                    7 => TimeSpan.FromSeconds(16),
                    8 => TimeSpan.FromSeconds(32),
                    >= 9 => TimeSpan.FromMinutes(1),
                    _ => ExitReadBackoff(failureStreak),
                };
            }

            try
            {
                await ExitWatchDelayAsync(delay, ct);
            }
            catch (OperationCanceledException)
            {
                _completion.TrySetResult(new(null));
                return -1;
            }
        }

        _completion.TrySetResult(new(null));
        return -1;
    }

    private DateTime UtcNow() =>
        ReferenceEquals(_time, TimeProvider.System) ? DateTime.UtcNow : _time.GetUtcNow().UtcDateTime;

    private Task PollDelayAsync(CancellationToken ct) =>
        ReferenceEquals(_time, TimeProvider.System)
            ? Task.Delay(50, ct)
            : Task.Delay(TimeSpan.FromMilliseconds(50), _time, ct);

    private Task ExitWatchDelayAsync(TimeSpan delay, CancellationToken ct) =>
        ReferenceEquals(_time, TimeProvider.System)
            ? Task.Delay(delay, ct)
            : Task.Delay(delay, _time, ct);

    /// <summary>
    /// CARD-2445: the server shares one read limiter per runner with QueueLimit 0, so a read is
    /// refused at once while exit watchers, sweeps and snapshots hold every permit. A limiter or
    /// circuit refusal is not an answer about the session: retry it with bounded backoff (3.75 s in
    /// all), then fail with a <see cref="RunnerReadRefusedException"/> that names the refusal.
    /// Other failures, including caller cancellation, propagate unchanged.
    /// </summary>
    private async Task<T> RefusalTolerantReadAsync<T>(
        string read, Func<CancellationToken, Task<T>> operation, CancellationToken ct)
    {
        var waited = TimeSpan.Zero;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await operation(ct);
            }
            catch (HttpRequestException ex) when (!ct.IsCancellationRequested && RefusalReason(ex) is { } reason)
            {
                if (attempt >= RefusedReadBackoff.Length)
                    throw new RunnerReadRefusedException(read, reason, attempt + 1, waited, ex);
                if (attempt == 0)
                    _logger?.LogInformation(
                        "Runner {Read} read for session {SessionId} was refused ({Reason}); retrying with backoff",
                        read, _sessionId, reason);
                await ExitWatchDelayAsync(RefusedReadBackoff[attempt], ct);
                waited += RefusedReadBackoff[attempt];
            }
        }
    }

    private static string? RefusalReason(HttpRequestException ex)
    {
        if (ex is RunnerReadRefusedException)
            return null;
        var (reason, _) = RunnerCapabilitiesFailure.Classify(ex);
        return reason is "limiter" or "circuit" ? reason : null;
    }

    private static readonly TimeSpan[] RefusedReadBackoff =
    [
        TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2),
    ];

    private static TimeSpan ExitReadBackoff(int streak) => streak switch
    {
        <= 1 => TimeSpan.FromMilliseconds(250),
        2 => TimeSpan.FromMilliseconds(500),
        3 => TimeSpan.FromSeconds(1),
        4 => TimeSpan.FromSeconds(2),
        _ => TimeSpan.FromSeconds(4),
    };

    private void LogExitReadFailure(Exception ex, int streak)
    {
        if (_logger is null)
            return;
        if (streak == 1)
        {
            _logger.LogWarning(ex, "Exit watcher read failed for session {SessionId}; polling continues", _sessionId);
            return;
        }

        _logger.LogDebug(ex, "Exit watcher read failed again for session {SessionId}; polling continues", _sessionId);
    }

    private void EnsureStarted()
    {
        if (!_started)
            throw new InvalidOperationException("Runner terminal session not started.");
    }
}
