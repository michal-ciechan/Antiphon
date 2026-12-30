using System.Text.Json.Serialization;
using Antiphon.Agents.Pty;
using Antiphon.PtyHost.Protocol;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.SessionRunner;

/// <summary>
/// Runner-owned history, independent of the disposable session registry. All launch and seal
/// callers hold the session admission lock; files remain authoritative after process restart.
/// </summary>
public sealed class RunnerCustodyLedger
{
    public VerificationCustodyStore Store { get; }
    public ProcessStopIntentStore? StopIntents { get; set; }
    private readonly ILinuxCustodyRecovery? _recovery;

    public RunnerCustodyLedger(string root, IVerificationCustodyFiles? files = null,
        ILinuxCustodyRecovery? recovery = null)
    {
        Store = new(root, files: files);
        _recovery = recovery;
    }

    /// <summary>Test seam. Production reads stay on <see cref="Store"/> until explicit release calls recovery.</summary>
    internal ILinuxCustodyRecovery? RecoveryForTests => _recovery;

    public IDisposable AcquireSession(Guid sessionId)
    {
        try
        {
            return new FileStream(Path.Combine(Store.Root, $"{sessionId:N}.lock"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex) { throw new VerificationCustodyException("verification_custody_admission_busy", ex); }
    }

    public void RequireUntrackedSession(Guid sessionId)
    {
        if (Store.ReadReservations().Any(b => b.Generation.SessionId == sessionId))
            throw new VerificationCustodyException("verification_custody_binding_required");
    }

    public VerificationExecutionBinding Resolve(Guid sessionId, Guid executionId, DateTime acceptedStartedAt)
    {
        var binding = Store.ReadReservations().SingleOrDefault(b => b.ExecutionId == executionId)
            ?? throw new VerificationCustodyException("verification_custody_unknown_execution");
        if (binding.Generation != new VerificationSessionGeneration(sessionId, acceptedStartedAt))
            throw new VerificationCustodyException("verification_custody_identity_mismatch");
        return binding;
    }

    public void ValidateRecovery()
    {
        foreach (var binding in Store.ReadReservations())
        {
            // Read even nonterminal metadata. Torn history must fence startup, never vanish.
            _ = ReadStamp(binding, "runner-start-intent.json");
            _ = ReadStamp(binding, "native-start-intent.json");
            _ = ReadStamp(binding, "runner-seal.json");
            _ = ReadStamp(binding, "producer-seal.json");
            _ = Store.ReadRecord<CustodyFailure>(binding, "unsupported.json");
            _ = Store.ReadRecord<CustodyFailure>(binding, "launch-failure.json");
            _ = Store.ReadRecord<CustodyRoot>(binding, "tracking.json");
            _ = Store.ReadRecord<RunnerHostIdentity>(binding, "runner-host.json");
            _ = Store.ReadRecord<PtyHostManifest>(binding, "host-manifest.json");
            _ = Store.ReadRecord<PtyHostManifest>(binding, "running-manifest.json");
            var host = Store.ReadRecord<VerificationHostIdentity>(binding, "host-identity.json");
            if (host is not null)
            {
                RequireHost(binding, host);
                _ = Store.ReadReceipt(binding, host, accepted: false);
                _ = ReadFinal(binding);
            }
            else if (File.Exists(Store.PathFor(binding.ExecutionId, "producer-receipt.json"))
                || File.Exists(Store.PathFor(binding.ExecutionId, "accepted-receipt.json")))
                throw new VerificationCustodyException("verification_custody_corrupt_store");
        }
    }

    public void RecoverManifests(string manifestDir, IProcessLivenessProbe probe)
    {
        foreach (var binding in Store.ReadReservations())
        {
            var host = Store.ReadRecord<VerificationHostIdentity>(binding, "host-identity.json");
            if (host is null) continue;
            RequireHost(binding, host);
            if (!probe.IsAlive(host.HostPid, host.HostStartTimeUtc)) continue;
            var path = PtyHostManifest.PathFor(manifestDir, binding.Generation.SessionId);
            if (File.Exists(path)) continue;
            var manifest = Store.ReadRecord<PtyHostManifest>(binding, "running-manifest.json")
                ?? Store.ReadRecord<PtyHostManifest>(binding, "host-manifest.json");
            if (manifest is null) continue; // interrupted before any provider launch; preserve Unknown
            if (manifest.SchemaVersion != 1 || manifest.VerificationBinding != binding
                || manifest.VerificationHost != host || manifest.HostPid != host.HostPid
                || manifest.HostStartTimeUtc != host.HostStartTimeUtc || manifest.Cwd != binding.Creation.WorktreePath
                || manifest.SessionId != binding.Generation.SessionId
                || manifest.PipeName != PtyHostProtocol.PipeNameFor(binding.Generation.SessionId))
                throw new VerificationCustodyException("verification_custody_identity_mismatch");
            if (manifest.AnsiLogPath is { } ansi) Store.RequireOutsideSnapshot(ansi, binding);
            if (Store.ReadRecord<CustodyRoot>(binding, "tracking.json") is { } root)
                manifest = manifest with { ChildPid = root.Pid, ChildStartTimeUtc = root.StartTimeUtc };
            // This restores only discovery metadata. It neither creates a job nor fabricates a receipt.
            manifest.SaveAtomic(path);
        }
    }

    /// <returns>False for an exact replay. An accepted intent is never a request to create again.</returns>
    /// <param name="runtimeBackend">
    /// CARD-0604 D-19 / G-29: the custody mechanism THIS runner advertises, or null when it
    /// advertises none. The binding must equal it. Membership alone would let a Windows binding
    /// through on the Linux runner and vice versa -- and the resulting execution could only ever
    /// end in a fabricated receipt or no receipt at all.
    /// </param>
    public bool PrepareStart(RunnerLaunchRequest request, string? ptyBackend, string? runtimeBackend)
    {
        var reservations = Store.ReadReservations().ToArray();
        var sameSession = reservations.Where(b => b.Generation.SessionId == request.SessionId).ToArray();
        if (request.VerificationBinding is not { } binding)
        {
            if (sameSession.Length != 0)
                throw new VerificationCustodyException("verification_custody_binding_required");
            return true;
        }
        // Membership only here. The equality check that G-29 is about lives below, after the
        // reservation, so that a foreign-backend binding leaves an unsupported.json the server
        // can resolve instead of an unexplained invalid-binding throw with no row state.
        Store.ValidateBinding(binding);
        if (binding.Generation.SessionId != request.SessionId || binding.Creation.WorktreePath != request.Cwd)
            throw new VerificationCustodyException("verification_custody_identity_mismatch");
        var existing = reservations.SingleOrDefault(b => b.ExecutionId == binding.ExecutionId);
        if (existing is not null)
        {
            Store.RequireBinding(binding);
            if (ReadStamp(binding, "runner-seal.json") is not null)
                throw new VerificationCustodyException("verification_custody_sealed");
            return false;
        }
        foreach (var prior in sameSession)
        {
            if (prior.Generation == binding.Generation || ReadFinal(prior) is null)
                throw new VerificationCustodyException("verification_custody_session_fenced");
        }
        Store.Reserve(binding);
        // CARD-0604 D-19. Windows keeps its exact precondition (modern ConPTY, nothing else);
        // Linux adds the probed cgroup backend. Either way the runtime's advertised backend must
        // be non-null AND equal the binding's -- and a refusal still writes unsupported.json, so
        // the reserved row resolves to UnsupportedBackend instead of hanging.
        // The platform must match the MECHANISM, not merely be a platform. A Windows runner that
        // somehow advertised linux-cgroup-v1 has no cgroup to place anything in, and a Linux one
        // claiming windows-job-v1 has no job object; either would run the child with no
        // containment at all and then seal it as though it had.
        var platformOk = runtimeBackend switch
        {
            VerificationCustodyBackends.WindowsJob => OperatingSystem.IsWindows()
                && PtyBackendPolicy.Resolve(ptyBackend).Backend == PtyBackend.ModernConPty,
            VerificationCustodyBackends.LinuxCgroup => !OperatingSystem.IsWindows(),
            _ => false,
        };
        if (request.Backend is not (null or SessionBackends.PtyHost)
            || runtimeBackend is null || binding.Backend != runtimeBackend || !platformOk)
        {
            Store.WriteRecord(binding, "unsupported.json",
                new CustodyFailure("verification_custody_unsupported_backend", DateTime.UtcNow));
            throw new VerificationCustodyException("verification_custody_unsupported_backend");
        }
        Store.WriteRecord(binding, "runner-start-intent.json", new CustodyStamp(1, DateTime.UtcNow));
        return true;
    }

    public void RecordConnectedHost(VerificationExecutionBinding binding, RunnerHostIdentity host)
    {
        if (host.HostInstanceId == Guid.Empty || host.HostPid <= 0 || host.HostStartTimeUtc.Kind != DateTimeKind.Utc)
            throw new VerificationCustodyException("verification_custody_identity_mismatch");
        Store.WriteRecord(binding, "runner-host.json", host);
    }

    public void RecordUnsupported(VerificationExecutionBinding binding)
    {
        var previous = Store.ReadRecord<CustodyFailure>(binding, "unsupported.json");
        Store.WriteRecord(binding, "unsupported.json",
            previous ?? new CustodyFailure("verification_custody_unsupported_backend", DateTime.UtcNow));
    }

    public void RequireHost(VerificationExecutionBinding binding, VerificationHostIdentity host)
    {
        var acceptedHost = Store.ReadRecord<RunnerHostIdentity>(binding, "runner-host.json");
        if (host.RunnerStoreId != Store.StoreId || host.ContainerId == Guid.Empty
            || acceptedHost?.Matches(host, binding.Backend) != true
            || Store.ReadRecord<VerificationHostIdentity>(binding, "host-identity.json") != host)
            throw new VerificationCustodyException("verification_custody_identity_mismatch");
    }

    public void Seal(VerificationExecutionBinding binding)
    {
        // A seal may beat an enqueued start. Reserve B so that later start/replay must refuse it.
        Store.Reserve(binding);
        var prior = ReadStamp(binding, "runner-seal.json");
        Store.WriteRecord(binding, "runner-seal.json", prior ?? new CustodyStamp(3, DateTime.UtcNow));
    }

    public VerificationCustodyStatus? ReadFinal(VerificationExecutionBinding binding)
    {
        var host = Store.ReadRecord<VerificationHostIdentity>(binding, "host-identity.json");
        if (host is null) return null;
        RequireHost(binding, host);
        if (Store.ReadReceipt(binding, host, accepted: true) is not { } bytes) return null;
        var receipt = Store.ValidateReceipt(bytes, binding, host);
        ValidateReceiptHistory(receipt);
        return new(binding, receipt.Disposition, null, host, bytes);
    }

    public VerificationCustodyStatus? ReadProducer(VerificationExecutionBinding binding)
    {
        var host = Store.ReadRecord<VerificationHostIdentity>(binding, "host-identity.json");
        if (host is null) return null;
        RequireHost(binding, host);
        return ReadProducer(binding, host);
    }

    private VerificationCustodyStatus? ReadProducer(VerificationExecutionBinding binding, VerificationHostIdentity host)
    {
        if (Store.ReadReceipt(binding, host, accepted: false) is not { } bytes) return null;
        return new(binding, Store.ValidateReceipt(bytes, binding, host).Disposition, null, host, bytes);
    }

    public VerificationCustodyStatus ReadUnavailable(VerificationExecutionBinding binding)
    {
        if (ReadFinal(binding) is { } final) return final;
        if (Store.ReadRecord<CustodyFailure>(binding, "unsupported.json") is not null)
            return new(binding, VerificationCustodyState.UnsupportedBackend, "verification_custody_unsupported_backend");
        return new(binding, VerificationCustodyState.Unknown, "custody_observer_unavailable");
    }

    /// <summary>
    /// Prefer a producer receipt to Linux recovery. A kill requires the sealed, recorded
    /// container, matching namespace and host identity, and a dead host. A kill alone is Unknown.
    /// </summary>
    public VerificationCustodyStatus ReleaseDeadHost(VerificationExecutionBinding binding)
    {
        if (_recovery is null || binding.Backend != VerificationCustodyBackends.LinuxCgroup
            || ReadStamp(binding, "runner-seal.json") is null)
            return Unavailable(binding);

        VerificationHostIdentity host;
        try
        {
            host = Store.ReadRecord<VerificationHostIdentity>(binding, "host-identity.json")
                ?? throw new VerificationCustodyException("verification_custody_identity_mismatch");
            RequireHost(binding, host);
        }
        catch (VerificationCustodyException)
        {
            return Unavailable(binding);
        }

        var ns = Store.ReadRecord<LinuxNamespaceRecord>(binding, "linux-namespace.json");
        if (ns is not { Revision: 1 } || ns.NamespaceId == Guid.Empty || ns.ContainerId != host.ContainerId)
            return Unavailable(binding);
        Guid liveNamespace;
        try { liveNamespace = _recovery.ReadNamespace(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Unavailable(binding);
        }
        if (liveNamespace != ns.NamespaceId)
            return Unavailable(binding);
        var gone = _recovery.HostGone(host.HostPid, host.HostStartTimeUtc);
        // A pipe failure can hide a saved reply. The producer can also publish between the
        // caller's read and this liveness check. Once gone, it can no longer publish.
        if (ReadProducer(binding, host) is { } producer)
            return Accept(producer);
        if (!gone)
            return new(binding, VerificationCustodyState.Unknown, "custody_host_still_present", host);

        PtyTerminationObservation kill = new(false, 0);
        if (OperatingSystem.IsLinux())
        {
            StopIntents ??= new(Path.Combine(Store.Root, "stop-intents"));
            PtyStopCallback recordHelperStop = (pid, signal, path, send) => {
                bool? sent = null;
                StopIntents.Attempt(new() {
                    RequestId = Guid.NewGuid(), SessionId = binding.Generation.SessionId,
                    AcceptedStartedAt = binding.Generation.AcceptedStartedAt, HostInstanceId = host.HostInstanceId,
                    RequestedAtUtc = DateTime.UtcNow, Target = ProcessStopTarget.Helper,
                    TargetPid = pid, AttemptedSignal = signal, Path = ProcessStopPath.Recovery,
                }, () => sent = send());
                return sent;
            };
            StopIntents.Attempt(new() {
                RequestId = Guid.NewGuid(), SessionId = binding.Generation.SessionId,
                AcceptedStartedAt = binding.Generation.AcceptedStartedAt, HostInstanceId = host.HostInstanceId,
                RequestedAtUtc = DateTime.UtcNow, Target = ProcessStopTarget.Custody,
                CustodyNamespace = ns.NamespaceId.ToString("D"), CustodyContainer = host.ContainerId.ToString("D"),
                AttemptedSignal = 9, Path = ProcessStopPath.Recovery,
            }, () => { kill = _recovery.Kill(host.ContainerId, recordHelperStop); return kill.Succeeded; });
        }
        else kill = _recovery.Kill(host.ContainerId, stopSignal: null);
        string reason;
        try
        {
            var pids = _recovery.ReadTreePids(host.ContainerId);
            reason = pids.Count == 0 ? "released_unknown" : "descendants_remain";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            reason = "accounting_unreadable";
        }

        if (Store.ReadRecord<LinuxRecoveryRecord>(binding, "linux-recovery.json") is null)
        {
            Store.WriteRecord(binding, "linux-recovery.json", new LinuxRecoveryRecord(
                1, host.ContainerId, kill.Succeeded, kill.ErrorCode, DateTime.UtcNow));
        }

        return new(binding, VerificationCustodyState.Unknown, reason, host);
    }

    public bool MatchesReleaseDisposition(VerificationExecutionBinding binding)
    {
        var disposition = Store.ReadRecord<LinuxReleaseDisposition>(binding, "linux-release-disposition.json");
        if (disposition is not { Revision: 1 }
            || disposition.StoreId != Store.StoreId
            || disposition.ExecutionId != binding.ExecutionId
            || disposition.NamespaceId == Guid.Empty
            || disposition.HostInstanceId == Guid.Empty
            || disposition.ContainerId == Guid.Empty)
            return false;
        var ns = Store.ReadRecord<LinuxNamespaceRecord>(binding, "linux-namespace.json");
        if (ns is null || ns.NamespaceId == Guid.Empty || disposition.NamespaceId != ns.NamespaceId)
            return false;
        var host = Store.ReadRecord<VerificationHostIdentity>(binding, "host-identity.json");
        if (host is null || host.HostInstanceId == Guid.Empty || host.ContainerId == Guid.Empty
            || disposition.HostInstanceId != host.HostInstanceId
            || disposition.ContainerId != host.ContainerId)
            return false;
        return ReadStamp(binding, "runner-seal.json") is not null;
    }

    private static VerificationCustodyStatus Unavailable(VerificationExecutionBinding binding) =>
        new(binding, VerificationCustodyState.Unknown, "custody_observer_unavailable");

    public VerificationCustodyStatus Accept(VerificationCustodyStatus status)
    {
        Store.RequireBinding(status.Binding);
        if (status.Host is not { } host)
            throw new VerificationCustodyException("verification_custody_identity_mismatch");
        RequireHost(status.Binding, host);
        if (status.Receipt is null)
        {
            if (status.State is VerificationCustodyState.Exited or VerificationCustodyState.NeverStarted)
                throw new VerificationCustodyException("verification_custody_invalid_receipt");
            return status;
        }
        var receipt = Store.ValidateReceipt(status.Receipt, status.Binding, host);
        if (receipt.Disposition != status.State)
            throw new VerificationCustodyException("verification_custody_invalid_receipt");
        ValidateReceiptHistory(receipt);
        var producer = Store.ReadReceipt(status.Binding, host, accepted: false);
        if (producer is null || !producer.AsSpan().SequenceEqual(status.Receipt))
            throw new VerificationCustodyException("verification_custody_integrity_error");
        Store.AcceptReceipt(status.Receipt, status.Binding, host);
        return ReadFinal(status.Binding)!;
    }

    private void ValidateReceiptHistory(VerificationCustodyReceipt receipt)
    {
        var binding = receipt.Binding;
        var seal = ReadStamp(binding, "producer-seal.json");
        if (seal is not { Revision: 3 } || seal.AtUtc != receipt.SealedAtUtc
            || ReadStamp(binding, "runner-start-intent.json") is not { Revision: 1 }
            || Store.ReadRecord<CustodyFailure>(binding, "unsupported.json") is not null)
            throw new VerificationCustodyException("verification_custody_invalid_receipt");
        var nativeIntent = ReadStamp(binding, "native-start-intent.json");
        var root = Store.ReadRecord<CustodyRoot>(binding, "tracking.json");
        if (receipt.Disposition == VerificationCustodyState.Exited)
        {
            if (nativeIntent is not { Revision: 1 } || root is not { Revision: 2 }
                || root.ContainerId != receipt.Host.ContainerId || root.Pid != receipt.RootPid
                || root.StartTimeUtc != receipt.RootStartTimeUtc
                || Store.ReadRecord<CustodyFailure>(binding, "launch-failure.json") is not null)
                throw new VerificationCustodyException("verification_custody_invalid_receipt");
        }
        else if (nativeIntent is not null || root is not null
            || Store.ReadRecord<CustodyFailure>(binding, "launch-failure.json") is not { Reason: "verification_custody_start_failed" })
            throw new VerificationCustodyException("verification_custody_invalid_receipt");
    }

    private CustodyStamp? ReadStamp(VerificationExecutionBinding binding, string name)
    {
        var stamp = Store.ReadRecord<CustodyStamp>(binding, name);
        if (stamp is not null && (stamp.Revision <= 0 || stamp.AtUtc == default || stamp.AtUtc.Kind != DateTimeKind.Utc))
            throw new VerificationCustodyException("verification_custody_corrupt_store");
        return stamp;
    }
}

public sealed record RunnerHostIdentity(Guid HostInstanceId, int HostPid, DateTime HostStartTimeUtc)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LinuxProcessIdentity? LinuxIdentity { get; init; }

    internal bool Matches(VerificationHostIdentity host, string backend)
    {
        if (HostInstanceId != host.HostInstanceId || HostPid != host.HostPid)
            return false;
        if (LinuxIdentity is null && host.LinuxIdentity is null)
            return HostStartTimeUtc == host.HostStartTimeUtc;

        // Linux Process.StartTime projects the same kernel tick against a per-process boot
        // time estimate. Match the kernel generation and refuse a pair with only one proof.
        return backend == VerificationCustodyBackends.LinuxCgroup
            && LinuxIdentity is { StartTicks: >= 0 } linux && linux == host.LinuxIdentity
            && Guid.TryParseExact(linux.BootId, "D", out var bootId) && bootId != Guid.Empty;
    }
}
