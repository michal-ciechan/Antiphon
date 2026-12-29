using System.Diagnostics;
using System.IO.Pipes;
using System.Threading.Channels;
using Antiphon.Agents.Pty;
using Antiphon.PtyHost.Protocol;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.PtyHost;

/// <summary>
/// The host's single session: owns the ConPTY child via <see cref="PtyAgentRunner"/>, assigns
/// monotonic output sequence numbers, appends the ansi log, and keeps a bounded replay ring so a
/// restarted runner can re-attach without gaps. Deliberately interpretation-free: no screen
/// rendering, no transcript parsing - that logic lives in the (restartable) session-runner.
/// </summary>
public sealed class HostSession : IAsyncDisposable
{
    private readonly PtyHostOptions _options;
    private readonly HostLog _log;
    private readonly PtyAgentRunner _runner;
    private readonly object _gate = new();
    private readonly Queue<(long Seq, string Chunk)> _ring = new();
    private readonly TaskCompletionSource<string> _exitRequested =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private int _ringChars;
    private long _lastSeq;
    private string _status = PtyHostStatus.WaitingForLaunch;
    private int? _exitCode;
    private int? _exitSignal;
    private Antiphon.SessionRunner.Contracts.ProcessStopIntentDto? _exitStopIntent = null;
    private string? _exitReason;
    private DateTime _stopGeneration;
    private DateTime? _stopChildStart;
    private int _cols;
    private int _rows;
    private string? _ansiLogPath;
    private PtyHostManifest? _manifest;
    private Task? _adoptionStop;
    private ChannelWriter<PtyHostMessage>? _sink;
    private CancellationTokenSource? _launchTimeoutCts;
    private readonly SemaphoreSlim _admission = new(1, 1);
    private readonly Guid _hostInstanceId = Guid.NewGuid();
    private readonly CancellationTokenSource _custodyLifetime = new();
    private HostCustodyJournal? _custody;
    private Task? _custodyObserver;
    private int _lingerArmed;
    private Task? _exitObserver;
    private bool _hostOutputFailed;
    private bool _hasTestContainment;
    private bool _supplyTestPlacementProof;
    private readonly IVerificationCustodyFiles? _custodyFiles;

    /// <summary>Test seam. Production leaves containment null and builds the real Linux cgroup.</summary>
    internal void UseContainmentForTests(IPtyCustodyContainment containment, bool supplyPlacementProof = false)
    {
        _runner.UseContainmentForTests(containment, capturePlacementIdentity: supplyPlacementProof);
        _hasTestContainment = true;
        _supplyTestPlacementProof = supplyPlacementProof;
    }

    /// <summary>CARD-1617 test seam. Production leaves the system clock.</summary>
    internal void UseCustodyClockForTests(TimeProvider clock) => _runner.UseCustodyClockForTests(clock);

    internal Func<int, int, Guid, ulong, CancellationToken, Task>? BeforeLinuxPlacementGoForTests { get; set; }

    internal bool RefusePlatformBackendForTests { get; set; }

    public HostSession(PtyHostOptions options, HostLog log, IVerificationCustodyFiles? custodyFiles = null)
    {
        _custodyFiles = custodyFiles;
        _options = options;
        _log = log;
        // CARD-0045: the backend comes from --pty-backend when the launcher stated one, and falls
        // back to ANTIPHON_PTY_BACKEND (null override) otherwise — so production, where the daemon
        // exports the variable, resolves exactly as it did before, while a caller that owns a
        // runtime (a test) can now say which pseudoconsole its sessions get without reaching for
        // the process environment it shares with everything else.
        _runner = new PtyAgentRunner(options.PtyBackend);
        if (OperatingSystem.IsLinux())
        {
            _runner.StopSignal = RecordStop;
            _runner.StopWasIssued = signal => ReadStopIntent(signal) is { Outcome: ProcessStopOutcome.Issued,
                Provenance: ProcessStopProvenance.LiveIssuer, Target: ProcessStopTarget.Child or ProcessStopTarget.Custody };
        }
    }

    /// <summary>Completes when the host should exit; the result is the reason (for the log).</summary>
    public Task<string> ExitRequested => _exitRequested.Task;

    public ProcessStopIntentStore? StopIntents { get; set; }

    public string Status
    {
        get { lock (_gate) return _status; }
    }

    public void StartLaunchTimeout()
    {
        _launchTimeoutCts = new CancellationTokenSource();
        var token = _launchTimeoutCts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(_options.LaunchTimeout, token);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            lock (_gate)
            {
                if (_status != PtyHostStatus.WaitingForLaunch)
                    return;
            }

            // Runner died between spawning us and sending Launch - nothing to preserve.
            TryDeleteManifest();
            RequestExit("launch timeout - no Launch received");
        });
    }

    public async Task<PtyHostMessage> LaunchAsync(LaunchMessage launch, CancellationToken ct)
    {
        if (!LinuxPlacementLaunch.AppliesTo(launch) || _hasTestContainment)
        {
            await _admission.WaitAsync(ct);
            try { return await LaunchCoreAsync(launch, null, ct); }
            finally { _admission.Release(); }
        }

        var atReceipt = Stopwatch.GetTimestamp();
        if (launch.LinuxPlacementDeadline is not { } senderDeadline)
            return new ErrorMessage("verification_custody_unsupported_backend", "The launch requires Linux placement v1.");
        var cutoff = LinuxPlacementLaunch.ClampAtReceipt(senderDeadline, atReceipt);
        if (cutoff <= atReceipt)
        {
            LogLinuxPlacement(atReceipt, cutoff, null, "expired_at_receipt");
            return new ErrorMessage("verification_custody_start_failed", "The Linux placement deadline expired.");
        }
        using var admission = CancellationTokenSource.CreateLinkedTokenSource(ct, _custodyLifetime.Token);
        admission.CancelAfter(Stopwatch.GetElapsedTime(atReceipt, cutoff));
        long? admittedAt = null;
        var outcome = "faulted";
        try
        {
            await _admission.WaitAsync(admission.Token);
            try
            {
                admittedAt = Stopwatch.GetTimestamp();
                var reply = await LaunchCoreAsync(launch, cutoff, admission.Token);
                outcome = reply is ErrorMessage error ? error.Code : "launched";
                return reply;
            }
            finally { _admission.Release(); }
        }
        catch (OperationCanceledException) when (admission.IsCancellationRequested)
        {
            outcome = "canceled";
            return new ErrorMessage("verification_custody_start_failed", "The Linux placement admission expired or was canceled.");
        }
        finally { LogLinuxPlacement(atReceipt, cutoff, admittedAt, outcome); }
    }

    private void LogLinuxPlacement(long atReceipt, long cutoff, long? admittedAt, string outcome)
    {
        var elapsedMs = Stopwatch.GetElapsedTime(atReceipt).TotalMilliseconds;
        var budgetMs = Stopwatch.GetElapsedTime(atReceipt, Math.Max(atReceipt, cutoff)).TotalMilliseconds;
        var admissionMs = admittedAt is { } stamp ? Stopwatch.GetElapsedTime(atReceipt, stamp).TotalMilliseconds : (double?)null;
        _log.Info(FormattableString.Invariant(
            $"Linux placement outcome={outcome} elapsed_ms={elapsedMs:F3} receipt_budget_ms={budgetMs:F3} admission_ms={admissionMs:F3}"));
    }

    private async Task<PtyHostMessage> LaunchCoreAsync(LaunchMessage launch, long? cutoff, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (cutoff is { } deadline && Stopwatch.GetTimestamp() >= deadline)
            return new ErrorMessage("verification_custody_start_failed", "The Linux placement deadline expired.");
        if (_options.CustodyStoreRoot is not null && launch.VerificationBinding is null)
            return new ErrorMessage("verification_custody_binding_required", "Tracked hosts require their reserved execution binding.");
        lock (_gate)
        {
            if (_status != PtyHostStatus.WaitingForLaunch || _custody is not null)
                return new ErrorMessage("alreadyLaunched", $"Session is {_status}.");
            _cols = launch.Cols;
            _rows = launch.Rows;
            _ansiLogPath = launch.AnsiLogPath;
        }

        _launchTimeoutCts?.Cancel();
        _stopGeneration = launch.AcceptedStartedAt ?? launch.VerificationBinding?.Generation.AcceptedStartedAt ?? DateTime.MinValue;
        if (OperatingSystem.IsLinux()) StopIntents ??= new ProcessStopIntentStore(
            Path.Combine(Path.GetDirectoryName(_options.ManifestDir)!, "stop-intents"), warning: _log.Warn);
        _runner.OnData += OnData;

        var hostStart = TryGetProcessStartUtc(Environment.ProcessId) ?? default;
        var hostIdentity = PtyHostProcessIdentity.TryRead(Environment.ProcessId, Environment.ProcessPath);
        if (OperatingSystem.IsLinux() && launch.VerificationBinding is null && hostIdentity is not null)
            _adoptionStop = ListenForAdoptionStopAsync(_custodyLifetime.Token);
        LinuxPlacementAttempt? placement = null;
        try
        {
            if (launch.VerificationBinding is { } binding)
            {
                if (_options.CustodyStoreRoot is null || launch.RunnerStoreId is not { } storeId)
                    throw new VerificationCustodyException("verification_custody_missing_store");
                var store = new VerificationCustodyStore(_options.CustodyStoreRoot, storeId, _custodyFiles);
                // CARD-0604 D-17 / G-37: a host performs exactly the backend it was launched
                // with. A binding naming any other mechanism is refused here rather than being
                // executed and sealed with a receipt this host could not honestly produce.
                if (_options.CustodyBackend is null || binding.Backend != _options.CustodyBackend)
                    throw new VerificationCustodyException("verification_custody_invalid_binding");
                store.ValidateBinding(binding, _options.CustodyBackend);
                if (binding.Generation.SessionId != _options.SessionId || binding.Creation.WorktreePath != launch.Cwd)
                    throw new VerificationCustodyException("verification_custody_identity_mismatch");
                foreach (var path in new[] { Environment.CurrentDirectory, _options.ManifestDir,
                             _options.LogFile ?? _options.ManifestDir, launch.AnsiLogPath })
                    store.RequireOutsideSnapshot(path, binding);
                var platformAdmitted = !RefusePlatformBackendForTests && PlatformAdmitsBackend(binding.Backend);
                _custody = new(store, binding, _hostInstanceId, platformAdmitted);
                if (!platformAdmitted)
                    throw new PlatformNotSupportedException("verification_custody_unsupported_backend");
                if (cutoff is { } placementDeadline)
                {
                    if (!File.Exists(LinuxCgroupContainment.PlacementStage) ||
                        File.Exists("/sys/fs/cgroup/cgroup.controllers"))
                        throw new PlatformNotSupportedException("verification_custody_unsupported_backend");
                    placement = new(new(storeId, binding.ExecutionId, _hostInstanceId,
                        _custody.ContainerId, _custody.LinuxNamespaceId), placementDeadline, ct);
                }
            }
            if (launch.GrokRulesReceipt is not null || _custody is not null || launch.AcceptedStartedAt is not null)
            {
                _manifest = new PtyHostManifest
                {
                    SessionId = _options.SessionId, HostInstanceId = _hostInstanceId, PipeName = _options.PipeName,
                    HostPid = Environment.ProcessId,
                    HostStartTimeUtc = hostStart, HostIdentity = hostIdentity,
                    LaunchPending = true, GrokRulesReceipt = launch.GrokRulesReceipt,
                    CreatedAtUtc = DateTime.UtcNow,
                    VerificationBinding = _custody?.Binding, VerificationHost = _custody?.Identity,
                    Cwd = launch.Cwd, Cols = launch.Cols, Rows = launch.Rows,
                    AnsiLogPath = launch.AnsiLogPath, TranscriptEnabled = launch.TranscriptEnabled,
                    AcceptedStartedAt = launch.AcceptedStartedAt,
                };
                _custody?.RecordManifest(_manifest, launched: false);
                _manifest.SaveAtomic(_options.ManifestPath);
            }
            if (_custody is not null && placement is not null)
                await _runner.StartTrackedAsync(launch.Exe, launch.Args.ToArray(), launch.Cwd,
                    launch.Env.ToDictionary(kv => kv.Key, kv => kv.Value), launch.Cols, launch.Rows,
                    launch.MemoryLimitMb, _custody, placement, BeforeLinuxPlacementGoForTests, placement.Token);
            else if (_custody is not null)
                await _runner.StartTrackedAsync(launch.Exe, launch.Args.ToArray(), launch.Cwd,
                    launch.Env.ToDictionary(kv => kv.Key, kv => kv.Value), launch.Cols, launch.Rows,
                    launch.MemoryLimitMb, _custody, ct);
            else
                await _runner.StartAsync(
                launch.Exe,
                launch.Args.ToArray(),
                launch.Cwd,
                launch.Env.ToDictionary(kv => kv.Key, kv => kv.Value),
                launch.Cols,
                launch.Rows,
                launch.MemoryLimitMb,
                ct);
        }
        catch (Exception ex)
        {
            placement?.Dispose();
            _log.Error("Launch failed", ex);
            if (_custody is not null)
            {
                try { _custody.RecordLaunchFailure(ex is PlatformNotSupportedException); }
                catch (Exception journalError) { _log.Error("Custody failure persistence failed", journalError); }
                if (cutoff.HasValue && _runner.Pid is > 0)
                    _exitObserver = ObserveExitAsync();
                else
                    StartLingerExpiry();
                // Keep the original observer/ledger available even after an uncertain native start.
                return new ErrorMessage(ex is PlatformNotSupportedException
                    ? "verification_custody_unsupported_backend" : "verification_custody_start_failed",
                    "Tracked launch failed; retained custody evidence must be reconciled.");
            }
            TryDeleteManifest();
            RequestExit("launch failed");
            return new ErrorMessage("launchFailed", ex.Message);
        }

        var childPid = _runner.Pid ?? 0;
        var childStart = _runner.LinuxSpawnRoot?.StartTimeUtc ?? TryGetProcessStartUtc(childPid) ?? _runner.StartedAt;
        _stopChildStart = childStart;

        lock (_gate)
        {
            _status = PtyHostStatus.Running;
        }

        var hostProcess = Environment.ProcessId;
        _manifest = new PtyHostManifest
        {
            SessionId = _options.SessionId,
            HostInstanceId = _hostInstanceId,
            PipeName = _options.PipeName,
            HostPid = hostProcess,
            HostStartTimeUtc = hostStart, HostIdentity = hostIdentity,
            ChildPid = childPid,
            ChildStartTimeUtc = childStart,
            Exe = launch.Exe,
            Cwd = launch.Cwd,
            Cols = launch.Cols,
            Rows = launch.Rows,
            TranscriptEnabled = launch.TranscriptEnabled,
            GrokRulesReceipt = launch.GrokRulesReceipt,
            AnsiLogPath = launch.AnsiLogPath,
            CreatedAtUtc = DateTime.UtcNow,
            VerificationBinding = _custody?.Binding,
            VerificationHost = _custody?.Identity,
            AcceptedStartedAt = launch.AcceptedStartedAt,
        };
        try
        {
            _custody?.RecordManifest(_manifest, launched: true);
            _manifest.SaveAtomic(_options.ManifestPath);
            if (placement?.Commit() is { } proof)
                _custody!.CommitLinuxPlacement(proof);
            if (_supplyTestPlacementProof && _custody is { } testJournal && _runner.LinuxSpawnRoot is { } testRoot)
                testJournal.CommitLinuxPlacement(new(
                    new(testJournal.Identity.RunnerStoreId, testJournal.Binding.ExecutionId, _hostInstanceId,
                        testJournal.ContainerId, testJournal.LinuxNamespaceId),
                    testRoot, LinuxPlacementAttempt.V1Controllers));
        }
        catch (Exception ex) when (placement is not null &&
            ex is IOException or UnauthorizedAccessException or VerificationCustodyException)
        {
            _log.Error("Required running manifest publication failed", ex);
            _exitObserver = ObserveExitAsync();
            return new ErrorMessage("verification_custody_start_failed", "The tracked running manifest could not be published.");
        }
        finally { placement?.Dispose(); }
        // Which pseudoconsole this session got is the difference between a 43 KB body arriving whole
        // and arriving clipped at 1 KB, and it is invisible everywhere else — record it per host.
        _log.Info($"Launched {launch.Exe} (child pid {childPid}); pty backend: {_runner.Backend}");
        if (_runner.Backend is { RequiresWarning: true } decision)
            _log.Warn($"PTY backend migration: {decision}");

        _exitObserver = ObserveExitAsync();
        return new LaunchedMessage(childPid, childStart, launch.AcceptedStartedAt);
    }

    /// <summary>
    /// Atomically replays ring chunks after <paramref name="lastSeq"/> into <paramref name="sink"/>
    /// and installs it as the live output sink - no gap, no duplicate. Returns a
    /// <see cref="ResyncMessage"/> instead if the requested point has fallen out of the ring.
    /// </summary>
    public PtyHostMessage? Attach(long lastSeq, ChannelWriter<PtyHostMessage> sink)
    {
        lock (_gate)
        {
            var firstAvailable = _ring.Count > 0 ? _ring.Peek().Seq : _lastSeq + 1;
            if (lastSeq + 1 < firstAvailable)
                return new ResyncMessage(firstAvailable, _lastSeq);

            sink.TryWrite(new AttachedMessage(lastSeq + 1, _lastSeq));
            foreach (var (seq, chunk) in _ring)
            {
                if (seq > lastSeq)
                    sink.TryWrite(new OutputMessage(seq, chunk));
            }

            _sink = sink;

            if (_status == PtyHostStatus.Exited)
            {
                _exitStopIntent = ReadStopIntent(_exitSignal);
                sink.TryWrite(new ExitedMessage(_exitCode, _exitReason ?? "Unknown", _lastSeq, _exitSignal, _exitStopIntent));
            }
        }

        return null;
    }

    public void Detach(ChannelWriter<PtyHostMessage> sink)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_sink, sink))
                _sink = null;
        }
    }

    public Task WriteInputAsync(string data, CancellationToken ct) => _runner.WriteAsync(data, ct);

    public Task SendLineAsync(string line, CancellationToken ct) => _runner.SendLineAsync(line, ct);

    public void Resize(int cols, int rows)
    {
        _runner.Resize(cols, rows);
        lock (_gate)
        {
            _cols = cols;
            _rows = rows;
        }

        if (_manifest is not null)
        {
            _manifest = _manifest with { Cols = cols, Rows = rows };
            _manifest.SaveAtomic(_options.ManifestPath);
        }
    }

    private bool? RecordStop(int pid, int signal, string path, Func<bool?> send)
    {
        if (StopIntents is null) return send();
        var target = path == "CustodyRelease" ? ProcessStopTarget.Custody
            : path == "HelperTimeout" ? ProcessStopTarget.Helper : ProcessStopTarget.Child;
        bool? result = null;
        StopIntents.Attempt(new() {
            RequestId = Guid.NewGuid(), SessionId = _options.SessionId, AcceptedStartedAt = _stopGeneration,
            HostInstanceId = _hostInstanceId, RequestedAtUtc = DateTime.UtcNow, TargetPid = pid > 0 ? pid : null,
            TargetStartedAtUtc = target == ProcessStopTarget.Helper ? TryGetProcessStartUtc(pid) : _stopChildStart ?? TryGetProcessStartUtc(pid),
            Target = target, AttemptedSignal = signal,
            Path = path switch { "PortaFallback" => ProcessStopPath.PortaFallback, "Disposal" => ProcessStopPath.Disposal,
                "CustodyRelease" => ProcessStopPath.CustodyRelease, _ => ProcessStopPath.ProcessTree },
            CustodyNamespace = target == ProcessStopTarget.Custody ? _custody?.LinuxNamespaceId.ToString("D") : null,
            CustodyContainer = target == ProcessStopTarget.Custody ? _custody?.ContainerId.ToString("D") : null,
        }, () => result = send());
        return result;
    }

    private ProcessStopIntentDto? ReadStopIntent(int? signal) =>
        StopIntents?.Snapshot(_options.SessionId, _stopGeneration, signal) ?? _exitStopIntent;

    public Task<bool> KillAsync(TimeSpan timeout) => _runner.KillAsync(timeout);

    public void ClearLiveBuffer() => _runner.ClearLiveBuffer();

    public StatusReplyMessage GetStatus()
    {
        lock (_gate)
        {
            _exitStopIntent = ReadStopIntent(_exitSignal);
            return new StatusReplyMessage(
                _status,
                _runner.Pid,
                _manifest?.ChildStartTimeUtc,
                _cols,
                _rows,
                _lastSeq,
                _exitCode,
                _exitReason,
                _exitSignal, _exitStopIntent);
        }
    }

    // CARD-0604 D-17. Windows keeps its exact precondition. Linux advertises custody when the
    // runner handed this host a probed backend, because on Linux the containment is the cgroup
    // the shim placed the child in, not the pseudoconsole implementation.
    public HelloAckMessage GetHelloAck(string hostVersion) =>
        new(PtyHostProtocol.Version, hostVersion, _options.SessionId, Status,
            AdvertisesCustody
                ? OperatingSystem.IsLinux() ? ["verificationCustodyV1", LinuxPlacementLaunch.Feature] : ["verificationCustodyV1"]
                : [], _hostInstanceId);

    private static bool PlatformAdmitsBackend(string backend) =>
        OperatingSystem.IsWindows()
            ? backend == VerificationCustodyBackends.WindowsJob
            : OperatingSystem.IsLinux() && backend == VerificationCustodyBackends.LinuxCgroup;

    private bool AdvertisesCustody => _options.CustodyStoreRoot is not null
        && _options.CustodyBackend is { } backend
        && (OperatingSystem.IsWindows()
            ? backend == VerificationCustodyBackends.WindowsJob
                && PtyBackendPolicy.Resolve(_options.PtyBackend).Backend == PtyBackend.ModernConPty
            : OperatingSystem.IsLinux() && backend == VerificationCustodyBackends.LinuxCgroup);

    public Task<VerificationCustodyStatus> GetCustodyAsync(VerificationExecutionBinding binding,
        CancellationToken ct) => GetCustodyAsync(binding, false, ct);

    public async Task<VerificationCustodyStatus> GetCustodyAsync(VerificationExecutionBinding binding,
        bool seal, CancellationToken ct)
    {
        await _admission.WaitAsync(ct);
        try
        {
            if (_custody is null || _custody.Binding != binding)
                throw new VerificationCustodyException("verification_custody_identity_mismatch");
            using var observation = CancellationTokenSource.CreateLinkedTokenSource(ct);
            observation.CancelAfter(TimeSpan.FromSeconds(5));
            var linux = _custody.Binding.Backend == VerificationCustodyBackends.LinuxCgroup;
            var status = await _custody.ObserveAsync(_runner, () => Volatile.Read(ref _hostOutputFailed),
                linux ? seal : seal || Status == PtyHostStatus.Exited, observation.Token);
            // Launch failure never starts the exit observer, so a released-zero disposition
            // has to arm its own fresh TTL or the host lives until something else stops it.
            if (linux && _custody.HasReleaseDisposition())
                ArmLinger();
            return status;
        }
        finally { _admission.Release(); }
    }

    /// <summary>Runner ack: fate recorded server-side; remove the manifest and exit.</summary>
    public void Shutdown()
    {
        _custody?.RequireAcceptedReceipt();
        TryDeleteManifest();
        RequestExit("shutdown ack from runner");
    }

    private void OnData(string text)
    {
        if (string.IsNullOrEmpty(text))
            return;

        lock (_gate)
        {
            var seq = ++_lastSeq;
            _ring.Enqueue((seq, text));
            _ringChars += text.Length;
            while (_ringChars > _options.RingCapChars && _ring.Count > 1)
                _ringChars -= _ring.Dequeue().Chunk.Length;

            if (_ansiLogPath is not null)
            {
                try
                {
                    File.AppendAllText(_ansiLogPath, text);
                }
                catch (Exception ex)
                {
                    Volatile.Write(ref _hostOutputFailed, true);
                    _log.Error("ansi log append failed", ex);
                }
            }

            _sink?.TryWrite(new OutputMessage(seq, text));
        }
    }

    private async Task ObserveExitAsync()
    {
        int? exitCode;
        int? exitSignal;
        string exitReason;
        try
        {
            var observation = await _runner.Completion;
            exitCode = observation.ExitCode;
            exitSignal = observation.ExitSignal;
            exitReason = _runner.ExitReason.ToString();
        }
        catch (Exception ex)
        {
            _log.Error("exit observer failed", ex);
            exitCode = null;
            exitSignal = null;
            exitReason = "ObserverFailed";
        }

        long lastSeq;
        lock (_gate)
        {
            _status = PtyHostStatus.Exited;
            _exitCode = exitCode;
            _exitSignal = exitSignal;
            _exitStopIntent = ReadStopIntent(exitSignal);
            _exitReason = exitReason;
            lastSeq = _lastSeq;
        }

        // Arm this before touching the manifest: a fixture or external cleanup can remove its
        // directory between child exit and SaveAtomic, but that must never make this host immortal.
        StartLingerExpiry();

        if (_custody is not null)
            _custodyObserver = ObserveCustodyUntilFinalAsync(_custodyLifetime.Token);

        if (_manifest is not null)
        {
            _manifest = _manifest with
            {
                ExitCode = exitCode,
                ExitSignal = exitSignal,
                ExitStopIntent = _exitStopIntent,
                ExitReason = exitReason,
                ExitedAtUtc = DateTime.UtcNow,
            };
            try { _manifest.SaveAtomic(_options.ManifestPath); }
            catch (Exception ex) { _log.Error("exit manifest save failed; lingering anyway", ex); }
        }

        _log.Info($"Child exited (code {exitCode}, signal {exitSignal?.ToString() ?? "unknown"}, reason {exitReason}); lingering for runner ack");
        lock (_gate)
        {
            _sink?.TryWrite(new ExitedMessage(exitCode, exitReason, lastSeq, exitSignal, _exitStopIntent));
        }

    }

    private async Task ObserveCustodyUntilFinalAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (_custody!.HasReleaseDisposition())
                {
                    ArmLinger();
                    return;
                }
                var status = await GetCustodyAsync(_custody.Binding, ct);
                if (_custody.HasReleaseDisposition())
                {
                    ArmLinger();
                    return;
                }
                if (status.Receipt is not null) return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) { _log.Error("Custody observation failed; evidence retained", ex); }
            try { await Task.Delay(TimeSpan.FromSeconds(1), ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        }
    }

    private void RequestExit(string reason) => _exitRequested.TrySetResult(reason);

    // A separate, instance-specific, same-user endpoint stays reachable when the session
    // socket is gone. Only the host can stop its own terminal. No signal by numeric PID.
    private async Task ListenForAdoptionStopAsync(CancellationToken ct)
    {
        try
        {
            await using var pipe = new NamedPipeServerStream(
                PtyHostProcessIdentity.StopPipe(_options.PipeName, _hostInstanceId),
                PipeDirection.In, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            var request = new byte[16];
            var stopping = false;
            while (!ct.IsCancellationRequested)
            {
                await pipe.WaitForConnectionAsync(ct);
                try
                {
                    using var read = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    read.CancelAfter(TimeSpan.FromSeconds(1));
                    await pipe.ReadExactlyAsync(request, read.Token);
                    if (new Guid(request) != _options.SessionId || stopping) continue;
                    stopping = true;
                    // Arm before terminal teardown. A write blocked on the slave can keep
                    // the dispatch loop alive even after the agent exits and we cancel it.
                    _ = EndProcessIfStuckAsync();
                    await KillAsync(TimeSpan.Zero);
                    RequestExit("verified adoption stop");
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                catch (IOException) { /* Incomplete request. Accept the next one. */ }
                finally { pipe.Disconnect(); }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { _log.Error("Adoption stop unavailable", ex); }
    }

    private static async Task EndProcessIfStuckAsync()
    {
        await Task.Delay(TimeSpan.FromMilliseconds(500));
        Process.GetCurrentProcess().Kill();
    }

    private void StartLingerExpiry()
    {
        // Possibly-started Linux stays until an accepted receipt, Shutdown, or a released-zero
        // disposition. Windows, untracked, and pre-native hosts keep the existing linger.
        if (_custody?.ShouldWithholdLinger() == true)
            return;
        ArmLinger();
    }

    private void ArmLinger()
    {
        if (System.Threading.Interlocked.Exchange(ref _lingerArmed, 1) != 0)
            return;
        _ = Task.Run(async () =>
        {
            await Task.Delay(_options.LingerTtl);
            RequestExit("linger TTL expired without runner ack");
        });
    }

    private void TryDeleteManifest()
    {
        try
        {
            File.Delete(_options.ManifestPath);
        }
        catch
        {
            // Best-effort; a stale manifest is handled by the runner's sweep (dead host pid).
        }
    }

    private static DateTime? TryGetProcessStartUtc(int pid)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            return process.StartTime.ToUniversalTime();
        }
        catch
        {
            return null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        _custodyLifetime.Cancel();
        if (_adoptionStop is not null) await _adoptionStop;
        if (_custodyObserver is not null)
            await _custodyObserver;
        _launchTimeoutCts?.Cancel();
        _launchTimeoutCts?.Dispose();
        _runner.OnData -= OnData;
        await _runner.DisposeAsync();
        if (_exitObserver is not null)
            await _exitObserver;
        if (_custodyObserver is not null)
            await _custodyObserver;
        StopIntents?.Dispose();
        _custodyLifetime.Dispose();
        _admission.Dispose();
    }
}
