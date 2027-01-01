using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Antiphon.Agents.Pty;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.SessionRunner;

public interface IPhoneHomeRuntimeSurface
{
    void RequireSupportedCodexModel(RunnerLaunchRequest request) { }

    Task<DecisionPathInspectionResult?> InspectDecisionPathsAsync(DecisionPathInspectionRequest request, CancellationToken ct) =>
        Task.FromResult<DecisionPathInspectionResult?>(null);
    RunnerWorkspaceUseGate? WorkspaceUseGate => null;
    Task<CompletedCardWorkspaceInspectionResponse> InspectCompletedCardWorkspaceAsync(
        CompletedCardWorkspaceInspectRequest request, CancellationToken ct) =>
        throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.UnsupportedOperation, "unsupported_operation", 501);
    Task<CompletedCardWorkspaceRemovalResponse> RemoveCompletedCardWorkspaceAsync(
        CompletedCardWorkspaceCommand command, CancellationToken ct) =>
        throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.UnsupportedOperation, "unsupported_operation", 501);
    Task<WorkspaceRepositoryIdentityResult> ReadWorkspaceRepositoryIdentityAsync(WorkspaceRepositoryIdentityRequest request, CancellationToken ct) =>
        Task.FromResult(new WorkspaceRepositoryIdentityResult(WorkspaceRepositoryIdentityOutcome.Held, "identity_unsupported"));
    Task<WorkspaceParkResult> ParkWorkspaceAsync(WorkspaceParkCommand request, CancellationToken ct) =>
        Task.FromResult(new WorkspaceParkResult(WorkspaceParkOutcome.Held, "park_unsupported"));
    RunnerCapabilitiesDto Capabilities();

    /// <summary>
    /// CARD-1677 S-4. Retention phase A (every check, then the move into the retiring root). The dispatcher
    /// runs it inside its mutation lock. Default refuses, so a surface that has not opted in never retains.
    /// </summary>
    Task<WorkspaceRetainStep> RetainWorkspaceCheckAndMoveAsync(PhoneHomeWorkspaceRetainRequest request, CancellationToken ct) =>
        throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.UnsupportedOperation, "unsupported_operation", 501);

    /// <summary>CARD-1677 S-4. Retention phase B (the unforced remove). The dispatcher runs it after the lock is released, only for a moved tree.</summary>
    Task<PhoneHomeWorkspaceRetainResponse> RetainWorkspaceCompleteAsync(WorkspaceRetainStep step, CancellationToken ct) =>
        throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.UnsupportedOperation, "unsupported_operation", 501);

    /// <summary>CARD-1677 S1. Read-only inventory of the worktree and retiring roots; runs outside the lock.</summary>
    Task<PhoneHomeWorkspaceRetentionInventoryResponse> WorkspaceRetentionInventoryAsync(CancellationToken ct) =>
        throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.UnsupportedOperation, "unsupported_operation", 501);

    /// <summary>CARD-1677 S2. One bounded temp sweep of the registered families; runs outside the lock. Default refuses.</summary>
    Task<PhoneHomeTempSweepResponse> TempSweepAsync(PhoneHomeTempSweepRequest request, CancellationToken ct) =>
        throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.UnsupportedOperation, "unsupported_operation", 501);
    /// <summary>CARD-1153: default unsupported, so an adapter without the evidence service never certifies.</summary>
    Task<RunnerAbsenceOutcome<RunnerAbsencePrepared>> PrepareAbsenceEvidenceAsync(RunnerAbsenceRequest request, CancellationToken ct) =>
        Task.FromResult(RunnerAbsenceOutcome<RunnerAbsencePrepared>.Refuse(PhoneHomeProblemTypes.UnsupportedOperation, 501, "absence evidence unsupported"));
    Task<RunnerAbsenceOutcome<RunnerAbsenceCertificate>> CertifyAbsenceAsync(RunnerAbsenceRequest request, CancellationToken ct) =>
        Task.FromResult(RunnerAbsenceOutcome<RunnerAbsenceCertificate>.Refuse(PhoneHomeProblemTypes.UnsupportedOperation, 501, "absence evidence unsupported"));
    Task<RunnerCodexCliVersionDto?> GetCodexCliVersionAsync(RunnerCodexCliProbeRequest request, CancellationToken ct) =>
        Task.FromResult<RunnerCodexCliVersionDto?>(null);
    string Health();
    IReadOnlyList<RunnerSessionDto> List();
    Task<RunnerSessionDto> GetAsync(Guid sessionId, CancellationToken ct);
    Task<RunnerSessionDto> StartAsync(RunnerLaunchRequest request, CancellationToken ct);

    /// <summary>
    /// CARD-0683: <paramref name="processMayExist"/> runs before the first step that can create a
    /// process. A surface that cannot tell reports it at once, so its failed launch is never repeated.
    /// </summary>
    Task<RunnerSessionDto> StartAsync(RunnerLaunchRequest request, Action processMayExist, CancellationToken ct)
    {
        processMayExist();
        return StartAsync(request, ct);
    }
    Task<RunnerSessionDto> StartAsync(RunnerLaunchRequest request, Action processMayExist, Action<string> step, CancellationToken ct) =>
        StartAsync(request, processMayExist, ct);
    RunnerBufferDto GetBuffer(Guid sessionId);
    Task<RunnerSnapshotDto> GetSnapshotAsync(Guid sessionId, CancellationToken ct);

    // CARD-1763. Fakes keep returning the full body. The production adapter overrides these.
    PtyRead<RunnerBufferDto> ReadBuffer(Guid sessionId, string? ifNoneMatch) =>
        new(false, null, GetBuffer(sessionId));

    async Task<PtyRead<RunnerSnapshotDto>> ReadSnapshotAsync(
        Guid sessionId, string? ifNoneMatch, CancellationToken ct, bool screenOnly = false) =>
        new(false, null, await GetSnapshotAsync(sessionId, ct));
    RunnerTranscriptDto GetTranscript(Guid sessionId);

    // CARD-1764. Fakes keep returning the full transcript. The production adapter overrides this.
    RunnerTranscriptDto GetTranscript(Guid sessionId, long since, string? stream) => GetTranscript(sessionId);

    RunnerTranscriptDto GetTranscript(Guid sessionId, long since, string? stream, bool paged) =>
        GetTranscript(sessionId, since, stream);
    Task SendInputAsync(Guid sessionId, string input, CancellationToken ct);
    Task SendTaskInputAsync(Guid sessionId, RunnerInputRequest request, CancellationToken ct) =>
        SendInputAsync(sessionId, request.Input, ct);
    IReadOnlyList<RunnerTaskConversation> GetTaskTranscriptRanges(Guid sessionId, Guid taskId) => [];
    Task<RunnerTranscriptRangePage?> ReadTaskTranscriptRangeAsync(Guid sessionId, RunnerTranscriptRangeRequest request, CancellationToken ct) =>
        Task.FromResult<RunnerTranscriptRangePage?>(null);
    Task<RunnerConditionalInputResult> SendConditionalInputAsync(Guid sessionId, RunnerConditionalInputRequest request, CancellationToken ct);
    Task ClearLiveBufferAsync(Guid sessionId, CancellationToken ct);
    Task ResizeAsync(Guid sessionId, int cols, int rows, CancellationToken ct);
    /// <summary>CARD-2780: ends the session's commands that wait for its host, until the result is disposed.</summary>
    IDisposable? BeginStop(Guid sessionId, DateTime? generation = null) => null;
    Task<RunnerKillGenerationResult> KillGenerationAsync(Guid sessionId, DateTime expectedAcceptedStartedAt, CancellationToken ct);
    int OwnedSessionCount { get; }

    Task<int> KillAllAsync(TimeSpan timeout, CancellationToken ct) =>
        throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.UnsupportedOperation,
            "Retire is not supported on this runner.", 409);

    /// <summary>CARD-0653. Default refuses so an old fake cannot pretend it freed a seat.</summary>
    Task<RunnerSessionDto> ReleaseSlotAsync(Guid sessionId, string reason, CancellationToken ct) =>
        throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.UnsupportedOperation,
            "Slot release is not supported on this runner.", 409);

    Task<CompactionContinuationStopResult> StopCompactionContinuationAsync(
        Guid sessionId, CompactionContinuationStopRequest request, CancellationToken ct) =>
        Task.FromResult(new CompactionContinuationStopResult(
            sessionId, request.AttemptId, false, CompactionStopOutcomes.Unsupported, null));

    Task<CompactionTailObservation> ObserveCompactionAsync(Guid sessionId, CancellationToken ct) =>
        Task.FromResult(CompactionTailObservation.Unsupported());

    // Old surfaces refuse without calling either destructive compatibility operation.
    Task<TerminalSeatObservation> ObserveTerminalSeatAsync(
        Guid sessionId, TerminalSeatObservationRequest request, CancellationToken ct) =>
        throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.UnsupportedOperation,
            "Terminal seat observation is not supported on this runner.", 409);

    Task<TerminalSeatReleaseResult> ReleaseTerminalSeatAsync(
        Guid sessionId, TerminalSeatReleaseRequest request, CancellationToken ct) =>
        Task.FromResult(new TerminalSeatReleaseResult(
            sessionId, request.ActionId, TerminalSeatReleaseOutcome.Unsupported, null));

    // CARD-0604 D-19 (Cut B). The custody surface the phone-home lane needs: which mechanism
    // this runner actually advertises, which custody store is its own, and a read/seal of a
    // tracked execution. Defaults keep every existing fake compiling AND refusing: a fake that
    // has not opted in advertises nothing, so no binding can be admitted through it.
    string? VerificationCustodyBackend => null;
    Guid RunnerStoreId => Guid.Empty;
    /// <summary>The outer task has recorded the seal; the inner one waits for the session's host.</summary>
    Task<Task<VerificationCustodyStatus>> BeginCustodyReadAsync(PhoneHomeReadCustodyRequest request, CancellationToken ct) =>
        throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.UnsupportedTarget,
            "This runner cannot read verification custody.", 409);
}

public sealed class PhoneHomeCommandDispatcher
{
    private readonly IPhoneHomeRuntimeSurface _runtime;
    private readonly PhoneHomeSettings _settings;
    private readonly RunnerCapacityState _capacity;
    private readonly IProviderAuthProbe? _authProbe;
    private readonly ICodexQuotaProbe? _codexQuota;
    private readonly IHostStatsSource? _hostStats;
    private readonly IHostLoadHistorySource? _hostLoad;
    private readonly IHostApplicationLifetime? _lifetime;
    private readonly TimeProvider _time;
    private readonly Guid _processBootId;
    private int _retireAccepted;
    private int _stopScheduled;
    private readonly ILogger _logger;
    private readonly PhoneHomeLaunchGenerationStore _launchGenerations;
    private readonly Lock _workspaceInit = new();
    private RunnerWorkspaceService? _workspace;
    private readonly RunnerWorkspaceSlotLedger? _slotLedger;
    private int _observingVolume;
    private readonly ConcurrentDictionary<LaunchRun, byte> _launches = new();
    private readonly RunnerWorkspaceSlotExecutor _slots;
    private readonly RunnerWorkspaceActivity _workspaceActivity;
    private readonly RunnerRepositoryActivity? _repositoryActivity;
    private readonly RunnerRepoCommands? _repoCommands;
    private readonly RunnerSettingOverridesSource? _settingOverrides;

    public PhoneHomeCommandDispatcher(
        IPhoneHomeRuntimeSurface runtime, PhoneHomeSettings settings, IProviderAuthProbe? authProbe = null,
        ILogger<PhoneHomeCommandDispatcher>? logger = null, IHostStatsSource? hostStats = null,
        IHostApplicationLifetime? lifetime = null, TimeProvider? time = null,
        PhoneHomeProcessIdentity? identity = null, RunnerCapacityState? capacity = null,
        IHostLoadHistorySource? hostLoad = null, RunnerRepositoryActivity? activity = null,
        ICodexQuotaProbe? codexQuota = null, RunnerRepoCommands? repoCommands = null,
        RunnerSettingOverridesSource? settingOverrides = null)
    {
        _repoCommands = repoCommands;
        _settingOverrides = settingOverrides;
        _runtime = runtime;
        _settings = settings;
        _capacity = capacity ?? new RunnerCapacityState(settings);
        _authProbe = authProbe;
        _codexQuota = codexQuota;
        _hostStats = hostStats;
        _hostLoad = hostLoad;
        _lifetime = lifetime;
        _time = time ?? TimeProvider.System;
        _processBootId = identity?.BootId ?? Guid.NewGuid();
        _logger = (ILogger?)logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        _launchGenerations = new PhoneHomeLaunchGenerationStore(settings.LaunchGenerationsPath);
        _workspaceActivity = new RunnerWorkspaceActivity(_time);
        _repositoryActivity = activity;
        if (settings.Enabled && settings.WorkspaceSlots.Enabled)
        {
            _slotLedger = RunnerWorkspaceSlotLedger.ForWorkspace(settings.AllowedCwd);
            _slotLedger.ObservePool(settings.WorkspaceSlots.MaxQuarantinedDirectories, _logger);
        }
        _slots = new RunnerWorkspaceSlotExecutor(Workspace, settings.RunnerId, null, _time);
    }

    internal WorkspaceSlotPoolSummary? CommittedWorkspaceSlotPool => _slotLedger?.LastCommittedSummary;

    internal async Task<WorkspaceSlotPoolSummary?> ObserveWorkspaceSlotPoolAsync(TimeSpan budget, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var summary = CommittedWorkspaceSlotPool;
        if (summary is null || summary.BlocksNewLeases || summary.OpenQuarantines == 0) return summary;
        if (budget <= TimeSpan.Zero) return null;

        // A filesystem call cannot be cancelled. Only its worker releases the slot, even
        // across connection teardown. Never publish a result after its heartbeat moved on.
        if (Interlocked.Exchange(ref _observingVolume, 1) != 0) return null;
        var probe = Task.Run(() =>
        {
            try
            {
                var root = RunnerWorkspaceService.WorkspaceRoots(_settings.AllowedCwd).Worktrees;
                return RunnerWorkspaceSlotPool.WithVolume(summary, HeartbeatDisk, root);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug("Workspace slot volume observation unavailable ({Error})", ex.GetType().Name);
                return null;
            }
            finally { Volatile.Write(ref _observingVolume, 0); }
        });
        try { return await probe.WaitAsync(budget, _time, ct); }
        catch (TimeoutException) { return null; }
    }

    /// <summary>
    /// CARD-0604: the same DTO the Capabilities operation answers with, exposed so registration
    /// can carry it. One source, so a registration can never disagree with a later probe.
    /// </summary>
    public RunnerCapabilitiesDto Capabilities()
    {
        var capabilities = WithSlotFeature(_runtime.Capabilities());
        var features = (capabilities.Features ?? []).Where(f => f is not (RunnerCapabilityFeatures.HostLoadHistoryV1 or RunnerCapabilityFeatures.WorkspaceSlotReleaseTerminalV1)).ToList();
        if (CanReleaseTerminal) features.Add(RunnerCapabilityFeatures.WorkspaceSlotReleaseTerminalV1);
        if (_hostStats is not null && !features.Contains(RunnerCapabilityFeatures.HostStatsV1)) features.Add(RunnerCapabilityFeatures.HostStatsV1);
        if (_hostLoad is not null) features.Add(RunnerCapabilityFeatures.HostLoadHistoryV1);
        if (_codexQuota?.Enabled == true) features.Add(CodexQuotaReadRequest.Feature);
        // GitHub #264: database setting overrides pushed by the server, unless Settings:DatabaseOverrides:Enabled is false.
        if (_settingOverrides?.Enabled == true) features.Add(RunnerCapabilityFeatures.SettingOverridesV1);
        // GitHub #257: Command schedules' commands, only once this runner's operator opted in and listed repos.
        if (_repoCommands?.Enabled == true)
        {
            features.Add(RunnerCapabilityFeatures.ScheduledCommandsV1);
            return capabilities with { Features = features, ScheduledCommandRepos = _repoCommands.Repos };
        }

        return capabilities with { Features = features };
    }

    /// <summary>CARD-0824 S1: <c>workspaceSlotV1</c> is advertised only while this runner's slot flag is on.</summary>
    private RunnerCapabilitiesDto WithSlotFeature(RunnerCapabilitiesDto capabilities) =>
        !_settings.WorkspaceSlots.Enabled || capabilities.Features?.Contains(RunnerCapabilityFeatures.WorkspaceSlotV1) == true
            ? capabilities
            : capabilities with { Features = [.. capabilities.Features ?? [], RunnerCapabilityFeatures.WorkspaceSlotV1] };

    /// <summary>The socket writer calls this only after an accepted Retire reply was sent.</summary>
    public void NotifyRetireReplyWritten()
    {
        if (Volatile.Read(ref _retireAccepted) == 0 || Interlocked.Exchange(ref _stopScheduled, 1) != 0)
            return;
        _ = StopAfterReplyAsync();
    }

    private async Task StopAfterReplyAsync()
    {
        await Task.Delay(TimeSpan.FromMilliseconds(250), _time, CancellationToken.None);
        _lifetime?.StopApplication();
    }

    private RunnerWorkspaceService Workspace()
    {
        // Input can be the first caller alongside a slot command. Both must use the same pool.
        lock (_workspaceInit) return GetOrCreateWorkspace();
    }

    private RunnerWorkspaceService GetOrCreateWorkspace()
    {
        _workspace ??= new RunnerWorkspaceService(_settings.RepositoryPolicy(), _settings.AllowedCwd);
        _workspace.WorkspaceUseGate = _runtime.WorkspaceUseGate;
        _workspace.Activity = _repositoryActivity;
        // CARD-0824 S1: the pool exists only when the runner flag is on; off keeps task-<id> mirrors.
        if (_settings.WorkspaceSlots.Enabled && _workspace.SlotPool is null)
            _workspace.SlotPool = new RunnerWorkspaceSlotPool(
                _workspace, _settings.WorkspaceSlots, _capacity.Capacity, _time, processes: SlotProcessesForTest,
                disk: SlotDisk, activity: _repositoryActivity, logger: _logger, ledger: _slotLedger);
        if (_workspace.SlotPool is { } pool)
            pool.RunnerId = _settings.RunnerId;
        return _workspace;
    }

    internal void SeedWorkspaceSlotTransitions()
    {
        if (_settings.WorkspaceSlots.Enabled)
            Workspace().SlotPool!.SeedTransitions();
    }

    internal IReadOnlyList<WorkspaceSlotTransition>? HeartbeatWorkspaceSlotTransitions() =>
        _settings.WorkspaceSlots.Enabled ? _workspace?.SlotPool?.OverdueTransitions() : null;

    /// <summary>
    /// CARD-2140 test seam: the holder probe for the pool this dispatcher builds. Null (production) keeps the
    /// platform probe; the Linux one fails closed on another user's unreadable process (CARD-2126).
    /// </summary>
    internal IWorkspaceSlotProcessProbe? SlotProcessesForTest { get; init; }
    internal IWorkspaceSlotDiskProbe SlotDisk { get; init; } = new PhysicalWorkspaceSlotDiskProbe();
    internal IWorkspaceSlotDiskProbe HeartbeatDisk => new HeartbeatVolumeProbe(SlotDisk);
    internal RunnerEvidenceOwnerProbe? ReleaseAuthority { get; init; }

    /// <summary>CARD-0824 S1 test seam: a scratch workspace service (and its pool) for wire tests.</summary>
    internal void UseWorkspace(RunnerWorkspaceService workspace) => _workspace = workspace;

    /// <summary>CARD-1818. The workspace <see cref="Workspace"/> builds, including its repository activity.</summary>
    internal RunnerWorkspaceService WorkspaceForTest() => Workspace();

    // CARD-1032: an unbound mirror still uses this historical fallback, including the
    // custody ledger guid when StoreIdPath cannot be parsed. A bound mirror never does.
    private Guid RecipientStoreId()
    {
        var path = _settings.StoreIdPath;
        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
        {
            try
            {
                if (Guid.TryParse(File.ReadAllText(path).Trim(), out var stored) && stored != Guid.Empty)
                    return stored;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        return _runtime.RunnerStoreId;
    }

    // A bound mirror may use only a guid read from StoreIdPath. Missing, empty,
    // whitespace, garbled, wrong-length, directory, and unreadable paths
    // are recipient_store_unreadable. The custody ledger id is not a substitute.
    private bool TryReadRegistrationStore(out Guid store)
    {
        store = Guid.Empty;
        var path = _settings.StoreIdPath;
        if (string.IsNullOrWhiteSpace(path))
            return false;
        try
        {
            if (Directory.Exists(path) || !File.Exists(path))
                return false;
            return Guid.TryParse(File.ReadAllText(path).Trim(), out store) && store != Guid.Empty;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void RequireCompletedCardCapability()
    {
        if (_runtime.Capabilities().Features?.Contains(RunnerCapabilityFeatures.CompletedCardWorkspaceV1,
            StringComparer.Ordinal) != true)
            throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.UnsupportedOperation, "unsupported_operation", 501);
    }

    private static void RequireCompletedCardBody(CompletedCardWorkspaceValidation validation)
    {
        if (!validation.IsValid)
            throw new PhoneHomeAdmissionException("invalid_completed_card_workspace", validation.Reason!, 400);
    }

    private void RequireCompletedCardRecipient(CompletedCardWorkspaceBinding binding)
    {
        if (binding.RunnerId != _settings.RunnerId)
            throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.UnsupportedTarget, "runner_store_mismatch", 409);
        Guid store;
        try { store = RunnerWorkspaceNoFollowDelete.ReadStoreGuid(_settings.StoreIdPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or PlatformNotSupportedException)
        {
            throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.UnsupportedTarget, "recipient_store_unreadable", 409);
        }
        if (!Guid.TryParse(binding.RunnerStoreId, out var requested) || requested == Guid.Empty || store != requested)
            throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.UnsupportedTarget, "runner_store_mismatch", 409);
    }

    private async Task WriteSpillIfPresentAsync(PhoneHomeFrame request, CancellationToken ct)
    {
        if (request.Payload is not { } payload
            || payload.ValueKind != System.Text.Json.JsonValueKind.Object
            || !payload.TryGetProperty("spill", out var raw)
            || raw.ValueKind != System.Text.Json.JsonValueKind.Object)
            return;
        var spill = raw.Deserialize<PhoneHomeInputSpill>(PhoneHomeFraming.Json);
        if (spill is null || string.IsNullOrWhiteSpace(spill.RelativePath))
            return;
        try
        {
            if (!payload.TryGetProperty("runnerCwd", out var cwd)
                || cwd.ValueKind != System.Text.Json.JsonValueKind.String)
                throw new PhoneHomeAdmissionException(
                    PhoneHomeProblemTypes.UnsupportedTarget, "A spill requires the session's runner cwd.", 409);
            var path = cwd.GetString()!;
            if (SlotIdForPath(path) is { } slotId)
                await Workspace().SlotPool!.WriteSpillAsync(slotId, path, spill, ct);
            else
                await Workspace().WriteSpillAsync(path, spill, ct);
        }
        catch (Exception ex) when (ex is PhoneHomeAdmissionException or IOException
            or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            // This code is emitted only before SendInputAsync starts. Do not include a host path.
            throw new PhoneHomeAdmissionException(
                PhoneHomeProblemTypes.SpillWriteFailedBeforeInput,
                "The runner could not write this input spill before sending input.", 409);
        }
    }

    public async Task<PhoneHomeFrame> DispatchAsync(PhoneHomeFrame request, CancellationToken ct)
    {
        var trace = new DispatchTrace();
        var reply = await DispatchCoreAsync(request, trace, ct);
        LogSessionMutation(request, reply, trace);
        return reply;
    }

    /// <summary>
    /// CARD-0679 D-4: one Information line per Launch, KillGeneration and ReleaseSlot, so the
    /// runner's default log answers whether a launch or kill arrived and what became of it. Ids,
    /// the executable's base name and generations only: never argv, env, cwd or prompt text.
    /// </summary>
    private void LogSessionMutation(PhoneHomeFrame request, PhoneHomeFrame reply, DispatchTrace trace)
    {
        if (request.Operation is not (PhoneHomeOperation.Launch or PhoneHomeOperation.KillGeneration or PhoneHomeOperation.ReleaseSlot))
            return;
        var payload = request.Payload is { ValueKind: JsonValueKind.Object } body ? body : (JsonElement?)null;
        var sessionId = ReadString(payload, "sessionId") ?? "unknown";
        var outcome = reply.Kind == PhoneHomeFrameKind.Error
            ? $"refused:{reply.ErrorCode}"
            : trace.Outcome ?? ReadString(reply.Payload, "outcome") ?? ReadString(reply.Payload, "status") ?? "ok";
        switch (request.Operation)
        {
            case PhoneHomeOperation.Launch:
                var exe = ReadString(payload, "exe");
                _logger.LogInformation(
                    "Phone-home Launch {RequestId} session={SessionId} exe={Exe} acceptedStartedAt={AcceptedStartedAt} outcome={Outcome}",
                    request.RequestId, sessionId, exe is null ? "unknown" : Path.GetFileName(exe),
                    ReadString(payload, "acceptedStartedAt") ?? "none", outcome);
                break;
            case PhoneHomeOperation.KillGeneration:
                _logger.LogInformation(
                    "Phone-home KillGeneration {RequestId} session={SessionId} expectedGeneration={ExpectedGeneration} outcome={Outcome}",
                    request.RequestId, sessionId, ReadString(payload, "expectedAcceptedStartedAt") ?? "none", outcome);
                break;
            default:
                _logger.LogInformation(
                    "Phone-home ReleaseSlot {RequestId} session={SessionId} outcome={Outcome}",
                    request.RequestId, sessionId, outcome);
                break;
        }
    }

    private static string? ReadString(JsonElement? element, string property) =>
        element is { ValueKind: JsonValueKind.Object } obj
        && obj.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private sealed class DispatchTrace
    {
        public string? Outcome { get; set; }
    }

    private async Task<PhoneHomeFrame> DispatchCoreAsync(PhoneHomeFrame request, DispatchTrace trace, CancellationToken ct)
    {
        if (request.Kind != PhoneHomeFrameKind.Request || request.Operation is null)
            return Error(request, PhoneHomeProblemTypes.UnsupportedOperation, "Frame is not a request.", 400);

        try
        {
            return request.Operation.Value switch
            {
                PhoneHomeOperation.Capabilities => Result(request, Capabilities()),
                PhoneHomeOperation.DecisionPathInspect => Result(request, await _runtime.InspectDecisionPathsAsync(
                    request.Payload?.Deserialize<DecisionPathInspectionRequest>(PhoneHomeFraming.Json)
                        ?? throw new ArgumentException("Decision paths are required."), ct)),
                PhoneHomeOperation.CompletedCardWorkspaceInspect => await MutateAsync(request, async () =>
                {
                    RequireCompletedCardCapability();
                    var raw = request.Payload?.GetRawText() ?? "";
                    RequireCompletedCardBody(CompletedCardWorkspaceContract.ValidateInspect(raw));
                    var body = request.Payload!.Value.Deserialize<CompletedCardWorkspaceInspectRequest>(PhoneHomeFraming.Json)!;
                    RequireCompletedCardRecipient(body.Binding);
                    return Result(request, await _runtime.InspectCompletedCardWorkspaceAsync(body, ct));
                }, ct),
                PhoneHomeOperation.CompletedCardWorkspaceRemove => await MutateAsync(request, async () =>
                {
                    RequireCompletedCardCapability();
                    var raw = request.Payload?.GetRawText() ?? "";
                    RequireCompletedCardBody(CompletedCardWorkspaceContract.Validate(raw));
                    var body = request.Payload!.Value.Deserialize<CompletedCardWorkspaceCommand>(PhoneHomeFraming.Json)!;
                    RequireCompletedCardRecipient(body.Binding);
                    return Result(request, await _runtime.RemoveCompletedCardWorkspaceAsync(body, ct));
                }, ct),
                PhoneHomeOperation.CodexCliVersion => Result(request, await _runtime.GetCodexCliVersionAsync(
                    request.Payload?.Deserialize<RunnerCodexCliProbeRequest>(PhoneHomeFraming.Json)
                        ?? throw new ArgumentException("Version descriptor is required."), ct)),
                PhoneHomeOperation.Health => Result(request, new { status = _runtime.Health() }),
                PhoneHomeOperation.List => Result(request, _runtime.List()),
                PhoneHomeOperation.Get => Result(request, await _runtime.GetAsync(ReadSessionId(request), ct)),
                PhoneHomeOperation.Launch => await LaunchAsync(request, trace, ct),
                PhoneHomeOperation.LaunchPlatformConstrained => await LaunchPlatformConstrainedAsync(request, trace, ct),
                PhoneHomeOperation.Retire => await RetireAsync(request, ct),
                PhoneHomeOperation.ProviderAuth => Result(request, await ProviderAuthAsync(request, ct)),
                PhoneHomeOperation.ReadCodexQuota => Result(request, await ReadCodexQuotaAsync(request, ct)),
                PhoneHomeOperation.RunRepoCommand => Result(request, RepoCommands().Start(
                    request.Payload?.Deserialize<PhoneHomeRunRepoCommandRequest>(PhoneHomeFraming.Json)
                    ?? throw new ArgumentException("A repo command request is required."))),
                PhoneHomeOperation.RepoCommandStatus => Result(request, RepoCommands().Status(
                    (request.Payload?.Deserialize<PhoneHomeRepoCommandStatusRequest>(PhoneHomeFraming.Json)
                     ?? throw new ArgumentException("A repo command status request is required.")).RunId)),
                PhoneHomeOperation.ApplySettings => Result(request, SettingOverrides().Apply(
                    request.Payload?.Deserialize<PhoneHomeApplySettingsRequest>(PhoneHomeFraming.Json)
                    ?? throw new ArgumentException("A settings request is required."))),
                PhoneHomeOperation.Buffer => ConditionalFrame(request, _runtime.ReadBuffer(ReadSessionId(request), ReadIfNoneMatch(request)), RunnerReadJson.PhoneBuffer),
                PhoneHomeOperation.Snapshot => ConditionalFrame(request, await _runtime.ReadSnapshotAsync(
                    ReadSessionId(request), ReadIfNoneMatch(request), ct, ReadScreenOnly(request)), RunnerReadJson.PhoneSnapshot),
                PhoneHomeOperation.Transcript => Result(request, _runtime.GetTranscript(ReadSessionId(request),
                    ReadSince(request), ReadStream(request), ReadTranscriptPage(request)), RunnerReadJson.PhoneTranscript),
                PhoneHomeOperation.TaskTranscriptRanges => Result(request, _runtime.GetTaskTranscriptRanges(ReadSessionId(request),
                    request.Payload!.Value.Deserialize<RunnerTaskTranscriptRangesRequest>(PhoneHomeFraming.Json)!.TaskId)),
                PhoneHomeOperation.TaskTranscriptRange => Result(request, await _runtime.ReadTaskTranscriptRangeAsync(ReadSessionId(request),
                    request.Payload!.Value.Deserialize<RunnerTranscriptRangeRequest>(PhoneHomeFraming.Json)!, ct)
                    ?? new RunnerTranscriptRangePage([], 0, true, false)),
                PhoneHomeOperation.Input => await InputAsync(request, ct),
                PhoneHomeOperation.WorkspaceMirror => await MirrorAsync(request, ct),
                PhoneHomeOperation.WorkspaceSlotReleaseTerminal => await ReleaseTerminalAsync(request, ct),
                PhoneHomeOperation.WorkspaceSlotRelease => await ReleaseWorkspaceSlotAsync(request, ct),
                PhoneHomeOperation.WorkspaceSlotColdReset => await MutateAsync(request, async outside =>
                {
                    var body = request.Payload?.Deserialize<PhoneHomeWorkspaceSlotColdResetRequest>(PhoneHomeFraming.Json)
                        ?? throw new ArgumentException("Workspace slot cold-reset body is required.");
                    return Result(request, await _slots.ColdResetAsync(body, ct, outside: outside));
                }, ct),
                PhoneHomeOperation.WorkspaceSlotQuarantineRelease => await MutateAsync(request, async outside =>
                {
                    var body = request.Payload?.Deserialize<PhoneHomeWorkspaceSlotQuarantineReleaseRequest>(PhoneHomeFraming.Json)
                        ?? throw new ArgumentException("Workspace slot quarantine release body is required.");
                    return Result(request, await _slots.ReleaseQuarantineAsync(body, ct, outside: outside));
                }, ct),
                PhoneHomeOperation.WorkspaceRemove => await MutateAsync(request, async () =>
                {
                    var body = request.Payload?.Deserialize<PhoneHomeWorkspaceRemoveRequest>(PhoneHomeFraming.Json)
                        ?? throw new ArgumentException("Workspace remove body is required.");
                    return Result(request, await Workspace().RemoveAsync(body, ct));
                }, ct),
                // CARD-0824 S2: under the same lock as Mirror, so a mirror being created cannot race the ref delete.
                PhoneHomeOperation.WorkspaceBranchRefsDelete => await MutateAsync(request, async () =>
                {
                    if (_runtime.Capabilities().Features?.Contains(RunnerCapabilityFeatures.WorkspaceBranchRefsV1, StringComparer.Ordinal) != true)
                        throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.UnsupportedOperation,
                            "Workspace branch ref deletion is not supported on this runner.", 501);
                    var body = request.Payload?.Deserialize<PhoneHomeWorkspaceBranchRefsDeleteRequest>(PhoneHomeFraming.Json)
                        ?? throw new ArgumentException("Workspace branch refs delete body is required.");
                    return Result(request, await Workspace().DeleteBranchRefsAsync(body, ct));
                }, ct),
                PhoneHomeOperation.WorkspacePublish => await MutateAsync(request, async () =>
                {
                    var body = request.Payload?.Deserialize<PhoneHomeWorkspacePublishRequest>(PhoneHomeFraming.Json)
                        ?? throw new ArgumentException("Workspace publish body is required.");
                    return Result(request, await _slots.PublishAsync(body, ct));
                }, ct),
                // CARD-0604 D-19 (Cut B). Custody and the verification snapshot for a Mutation
                // bound to this runner. Each is a typed body; nothing here takes a shell string.
                // CARD-2791: the seal under the lock, the wait for the session's host after it.
                PhoneHomeOperation.ReadCustody => Result(request, await await MutateAsync(request, () =>
                    _runtime.BeginCustodyReadAsync(request.Payload?.Deserialize<PhoneHomeReadCustodyRequest>(PhoneHomeFraming.Json)
                        ?? throw new ArgumentException("Read-custody body is required."), ct), ct)),
                PhoneHomeOperation.VerificationWorkspaceCreate => await MutateAsync(request, async () =>
                {
                    var body = request.Payload?.Deserialize<PhoneHomeVerificationCreateRequest>(PhoneHomeFraming.Json)
                        ?? throw new ArgumentException("Verification create body is required.");
                    return Result(request, await Workspace().CreateVerificationAsync(body, ct));
                }, ct),
                PhoneHomeOperation.VerificationWorkspaceValidate => await MutateAsync(request, async () =>
                {
                    var body = request.Payload?.Deserialize<PhoneHomeVerificationValidateRequest>(PhoneHomeFraming.Json)
                        ?? throw new ArgumentException("Verification validate body is required.");
                    return Result(request, await Workspace().ValidateVerificationAsync(body, ct));
                }, ct),
                PhoneHomeOperation.VerificationWorkspaceInspect => Result(request,
                    await Workspace().InspectVerificationAsync(
                        request.Payload?.Deserialize<PhoneHomeVerificationInspectRequest>(PhoneHomeFraming.Json)
                        ?? throw new ArgumentException("Verification inspect body is required."), ct)),
                PhoneHomeOperation.VerificationWorkspaceReadRestoration => Result(request,
                    await Workspace().ReadVerificationRestorationAsync(
                        request.Payload?.Deserialize<PhoneHomeVerificationReadRestorationRequest>(PhoneHomeFraming.Json)
                        ?? throw new ArgumentException("Verification restoration body is required."), ct)),
                PhoneHomeOperation.VerificationWorkspaceRemove => await MutateAsync(request, async () =>
                {
                    var body = request.Payload?.Deserialize<PhoneHomeVerificationRemoveRequest>(PhoneHomeFraming.Json)
                        ?? throw new ArgumentException("Verification remove body is required.");
                    return Result(request, await Workspace().RemoveVerificationAsync(body, ct));
                }, ct),
                PhoneHomeOperation.ConditionalInput => await ConditionalInputAsync(request, ct),
                PhoneHomeOperation.ClearBuffer => await ClearBufferAsync(request, ct),
                PhoneHomeOperation.Resize => await ResizeAsync(request, ct),
                PhoneHomeOperation.KillGeneration => await KillGenerationAsync(request, ct),
                PhoneHomeOperation.ObserveTerminalSeat => Result(request, await ObserveTerminalSeatAsync(request, ct)),
                PhoneHomeOperation.WorkspaceRepositoryIdentity => await ReadWorkspaceRepositoryIdentityAsync(request, ct),
                PhoneHomeOperation.WorkspacePark => await MutateAsync(request, async () =>
                {
                    var body = request.Payload?.Deserialize<WorkspaceParkCommand>(PhoneHomeFraming.Json)
                        ?? throw new ArgumentException("Workspace park body is required.");
                    if (body.Version != 1 || !WorkspaceParkCommand.Supported(_runtime.Capabilities()))
                        return Result(request, new WorkspaceParkResult(WorkspaceParkOutcome.Held, "park_unsupported"));
                    return Result(request, await _runtime.ParkWorkspaceAsync(body, ct));
                }, ct),
                PhoneHomeOperation.ReleaseTerminalSeat => await MutateAsync(request, async () =>
                {
                    var body = request.Payload?.Deserialize<PhoneHomeTerminalSeatReleaseRequest>(PhoneHomeFraming.Json)
                        ?? throw new ArgumentException("Terminal seat release body is required.");
                    ArgumentNullException.ThrowIfNull(body.Release);
                    ArgumentNullException.ThrowIfNull(body.Release.Observation);
                    if (!body.Release.Supported(_runtime.Capabilities()))
                        return Result(request, new TerminalSeatReleaseResult(body.SessionId, body.Release.ActionId,
                            TerminalSeatReleaseOutcome.Unsupported, null));
                    return Result(request, await _runtime.ReleaseTerminalSeatAsync(body.SessionId, body.Release, ct));
                }, ct),
                PhoneHomeOperation.ReleaseSlot => await ReleaseSlotAsync(request, ct),
                PhoneHomeOperation.StopCompactionContinuation => await MutateAsync(request, async () =>
                {
                    var body = request.Payload?.Deserialize<CompactionContinuationStopRequest>(PhoneHomeFraming.Json)
                        ?? throw new ArgumentException("Compaction stop body is required.");
                    return Result(request, await _runtime.StopCompactionContinuationAsync(ReadSessionId(request), body, ct));
                }, ct),
                PhoneHomeOperation.ObserveCompaction => Result(
                    request, await _runtime.ObserveCompactionAsync(ReadSessionId(request), ct)),
                PhoneHomeOperation.HostStats => HostStatsResult(request),
                PhoneHomeOperation.HostLoadHistory => HostLoadHistoryResult(request),
                PhoneHomeOperation.HostStatsSeries => HostStatsSeriesResult(request),
                // CARD-1153 D-3: the authenticated, runner/store-bound connection is the authentication.
                PhoneHomeOperation.PrepareAbsenceEvidence => await MutateAsync(request, async () =>
                    AbsenceFrame(request, await _runtime.PrepareAbsenceEvidenceAsync(ReadAbsenceRequest(request), ct)), ct),
                PhoneHomeOperation.CertifyAbsence => await MutateAsync(request, async () =>
                    AbsenceFrame(request, await _runtime.CertifyAbsenceAsync(ReadAbsenceRequest(request), ct)), ct),
                PhoneHomeOperation.WorkspaceRetentionInventory => await RetentionInventoryAsync(request, ct),
                PhoneHomeOperation.WorkspaceRetain => await RetainAsync(request, ct),
                PhoneHomeOperation.TempSweep => await TempSweepAsync(request, ct),
                PhoneHomeOperation.SetCapacity => await MutateAsync(request, () =>
                {
                    var body = request.Payload?.Deserialize<PhoneHomeSetCapacityRequest>(PhoneHomeFraming.Json)
                        ?? throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.Capacity,
                            "Capacity body is required.", 400);
                    if (body.Capacity < 1 || string.IsNullOrWhiteSpace(body.Reason))
                        throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.Capacity,
                            "Capacity must be at least one and a reason is required.", 409);
                    _capacity.Apply(body.Capacity);
                    return Task.FromResult(Result(request, new PhoneHomeSetCapacityResponse(
                        _capacity.Capacity, true, _capacity.StatePath)));
                }, ct),
                _ => Error(request, PhoneHomeProblemTypes.UnsupportedOperation, $"Operation '{request.Operation}' is not supported.", 400),
            };
        }
        catch (PhoneHomeAdmissionException ex)
        {
            return Error(request, ex.Code, ex.Message, ex.StatusCode);
        }
        catch (KeyNotFoundException ex)
        {
            return Error(request, "not_found", ex.Message, 404);
        }
        catch (VerificationCustodyException ex)
        {
            return Error(request, ex.Code, ex.Message, 409);
        }
        catch (GrokRulesLaunchException ex)
        {
            return Error(request, "grok_rules", ex.Message, 409);
        }
        catch (Exception ex) when (ICodexRunnerBackend.IsCliModelUnsupported(ex))
        {
            // The filter matched Code == CliModelUnsupported (ordinal string equality), so this is that code.
            return Error(request, CodexLaunchProblemTypes.CliModelUnsupported, ex.Message, 409);
        }
        catch (Exception ex) when (IHerdrRunnerBackend.IsLaunchRefusal(ex))
        {
            return Error(request, PhoneHomeProblemTypes.UnsupportedTarget, ex.Message, 409);
        }
        catch (UnixPtyArgvException ex)
        {
            return Error(request, ex.Code, ex.Message, 409);
        }
        catch (SessionIdentityClosedException ex)
        {
            // CARD-1153 A-3: terminal refusal for a certified never-created id; the desktop never retries it.
            return Error(request, RunnerAbsenceEvidence.PhoneHomeClosedIdentityErrorType, ex.Message, 409);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return Error(request, PhoneHomeProblemTypes.UnsupportedTarget, ex.Message, 400);
        }
        catch (Exception ex) when (IHerdrRunnerBackend.IsResultUnknown(ex))
        {
            return Error(request, HerdrProblemTypes.ResultUnknown, ex.Message, 504);
        }
        catch (Exception ex) when (IHerdrRunnerBackend.IsUnavailable(ex))
        {
            // CARD-1365 D-3: the phone-home lane answers the same 503 herdr_unreachable as HTTP, so
            // the server's deferral class is reached instead of an Internal frame read as a conflict.
            return Error(request, HerdrProblemTypes.Unreachable, ex.Message, 503);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // CARD-0631 D-2: any other handler fault (a git start failure, IO, JSON) still answers
            // this request. Cancellation stays cancellation; the receive pump decides what it means.
            return PhoneHomeErrorFrames.Internal(request, ex, _settings.Limits.MaxMessageUtf8Bytes);
        }
    }

    private async Task<TerminalSeatObservation> ObserveTerminalSeatAsync(PhoneHomeFrame request, CancellationToken ct)
    {
        var body = request.Payload?.Deserialize<PhoneHomeTerminalSeatObservationRequest>(PhoneHomeFraming.Json)
            ?? throw new ArgumentException("Terminal seat observation body is required.");
        ArgumentNullException.ThrowIfNull(body.Observation);
        return await _runtime.ObserveTerminalSeatAsync(body.SessionId, body.Observation, ct);
    }

    private async Task<PhoneHomeFrame> RetireAsync(PhoneHomeFrame request, CancellationToken ct)
    {
        var body = request.Payload?.Deserialize<RunnerRetireRequest>(PhoneHomeFraming.Json)
            ?? throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.UnsupportedTarget, "Retire body is required.", 400);
        if (string.IsNullOrWhiteSpace(body.Reason))
            throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.UnsupportedTarget, "Retire reason is required.", 400);
        var owned = _runtime.OwnedSessionCount;
        if (!body.Force && owned > 0)
            throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.RunnerBusy,
                $"Runner still owns {owned} session(s).", 409);
        var killed = 0;
        if (body.Force)
        {
            // CARD-0683: a launch under way has no session to kill yet, and would outlive the runner.
            killed = await EndLaunchesAsync().WaitAsync(ct);
            killed += await _runtime.KillAllAsync(TimeSpan.FromSeconds(5), ct);
        }

        Volatile.Write(ref _retireAccepted, 1);
        return Result(request, new RunnerRetireResult(_processBootId, killed,
            _time.GetUtcNow().UtcDateTime.AddMilliseconds(250)));
    }

    private async Task<PhoneHomeFrame> LaunchPlatformConstrainedAsync(
        PhoneHomeFrame request, DispatchTrace trace, CancellationToken ct)
    {
        var launch = request.Payload?.Deserialize<RunnerLaunchRequest>(PhoneHomeFraming.Json)
            ?? throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.UnsupportedTarget, "Launch body is required.", 400);
        if (!RunnerPlatformWire.IsSpecific(launch.RequiredPlatform))
            throw new PhoneHomeAdmissionException(
                RunnerPlatformLaunchGuard.Invalid,
                "A platform-constrained launch requires requiredPlatform windows or linux.",
                409);
        return await LaunchAsync(request, trace, ct);
    }

    private async Task<PhoneHomeFrame> LaunchAsync(PhoneHomeFrame request, DispatchTrace trace, CancellationToken ct)
    {
        var launch = request.Payload?.Deserialize<RunnerLaunchRequest>(PhoneHomeFraming.Json)
            ?? throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.UnsupportedTarget, "Launch body is required.", 400);
        RejectUnsupportedLaunch(launch);
        // A runner that names its own codex (native Windows) must not be pinned to the image path.
        if (!_settings.Executables.ContainsKey("codex"))
            launch = WithImageCodexPath(launch);
        // CARD-0683: the launch belongs to the runner. The connection ends only the wait for it, so
        // a lost socket neither stops a launch that is under way nor holds up the reconnect.
        // Registered before the sign-in probes, so a stop that arrives during them finds it.
        var run = new LaunchRun(launch, _time);
        _launches.TryAdd(run, 0);
        var ended = Task.Run(() => RunLaunchAsync(request, trace, run, ct), CancellationToken.None);
        try { return await ended.WaitAsync(ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _ = LogUnheardLaunchAsync(run, ended);
            throw;
        }
    }

    private async Task<PhoneHomeFrame> RunLaunchAsync(
        PhoneHomeFrame request, DispatchTrace trace, LaunchRun run, CancellationToken connection)
    {
        var launch = run.Launch;
        var timing = run.Timing;
        // Until the runner accepts the launch, the end of its connection is the end of it.
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(connection, run.Stop);
        try
        {
            await RejectSignedOutClaudeAsync(launch, waiting.Token);
            await RejectSignedOutGrokAsync(launch, waiting.Token);
            await RejectSignedOutCodexAsync(launch, waiting.Token);
            launch = WithConfiguredExecutable(launch, _settings.Executables);
            var reply = await MutateAsync(request, _ => Task.FromResult(AdmitLaunch()), waiting.Token, admission: run);
            return reply ?? await StartLaunchAsync();
        }
        catch (OperationCanceledException) when (run.StopRequested || run.Stop.IsCancellationRequested)
        {
            // A stopped launch gets the answer its re-send gets: the stop recorded the generation.
            if (run.StopRequested)
                throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.SessionGenerationAlreadyAccepted,
                    $"Launch of session '{launch.SessionId}' was stopped before the session ran; it is not started again.", 409);
            throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.UnsupportedTarget, run.RunnerEnds
                ? $"Launch of session '{launch.SessionId}' was ended by the runner's own stop before the session ran."
                : $"Launch of session '{launch.SessionId}' took longer than {PhoneHomeProtocol.LaunchTimeout.TotalSeconds:0} s "
                    + "and was ended before the session ran.", 409);
        }
        finally
        {
            _launches.TryRemove(run, out _);
            run.Finish();
            timing.LogIfSlow(_logger, request, launch.SessionId);
        }

        PhoneHomeFrame? AdmitLaunch()
        {
            timing.Step("sessions");
            // CARD-0679 D-9: a Launch retried after its ack was lost in a reconnect. The same
            // generation is the same launch: answer with the session already running, and do it
            // before capacity, which that very session occupies. Any other generation is a typed
            // refusal the desktop can match on, not the runtime's untyped "already running".
            var sessions = _runtime.List().Where(session => session.SessionId == launch.SessionId).ToList();
            var existing = sessions.FirstOrDefault(session => session.Status != "Exited");
            // R5 repair (review 137c1631): a pre-ack re-send whose first Launch landed, ran and exited
            // before the re-send arrived. Relaunching it would run the same generation twice, so it
            // is answered with the exited session instead. A new generation (a resume) relaunches.
            var exited = sessions.FirstOrDefault(session => session.Status == "Exited"
                && SessionGeneration.Equal(session.AcceptedStartedAt, launch.AcceptedStartedAt));
            if (existing is null && exited is not null)
                return AlreadyExited(request, exited);
            if (existing is not null)
            {
                if (SessionGeneration.Equal(existing.AcceptedStartedAt, launch.AcceptedStartedAt))
                {
                    trace.Outcome = "duplicate-ack";
                    return Result(request, existing);
                }

                throw new PhoneHomeAdmissionException(
                    PhoneHomeProblemTypes.SessionAlreadyRunning,
                    $"Session '{launch.SessionId}' is already running under another generation.",
                    409);
            }

            // R5 repair 2 (review 18f52a40): the session table forgets a session on ReleaseSlot and on a
            // runner restart, either of which can land inside the desktop's pre-ack retry window. The
            // persisted watermark does not: a generation at or below the one already accepted for this
            // id is refused, so it cannot start twice. A newer generation (a resume) passes.
            timing.Step("generationRead");
            if (launch.AcceptedStartedAt is { } generation
                && _launchGenerations.Read(launch.SessionId) is { } accepted
                && SessionGeneration.Compare(generation, accepted) <= 0)
            {
                throw new PhoneHomeAdmissionException(
                    PhoneHomeProblemTypes.SessionGenerationAlreadyAccepted,
                    $"Session '{launch.SessionId}' generation {SessionGeneration.Normalize(generation):O} is not newer than "
                    + $"the generation {accepted:O} runner '{_settings.RunnerId}' already accepted for it, and the runner "
                    + "no longer holds that session; it is not started again.",
                    409);
            }

            timing.Step("capacity");
            if (_runtime.OwnedSessionCount >= _capacity.Capacity)
                throw new PhoneHomeAdmissionException(
                    PhoneHomeProblemTypes.Capacity,
                    $"Phone-home capacity is {_capacity.Capacity} session(s).",
                    409);
            // CARD-1834. RejectUnsupportedLaunch lstats the standing checkout before the sign-in
            // probes. Re-check here, still before the generation is consumed and before the
            // process starts, so a symlink that replaced the leaf in between is refused.
            timing.Step("workspace");
            RejectLinkedStandingCheckout(launch.Cwd);
            // A release can be cleaning this directory, or interrupted until the first slot command.
            // Refuse before consuming the generation, including for a retired or replaced directory.
            if (SlotIdForPath(launch.Cwd) is not null) run.Slot = RequireLeasedSlot(launch.Cwd);
            timing.Step("model");
            _runtime.RequireSupportedCodexModel(launch);
            timing.Step("reserve");
            if (launch.VerificationBinding?.Backend == VerificationCustodyBackends.LinuxCgroup)
                run.BeginPlacement();
            // CARD-1677 D-2: retention keeps a tree one of this runner's sessions was launched in.
            _workspaceActivity.RecordLaunch(launch.SessionId, launch.Cwd);
            // The reservation lasts through publication or failed-start cleanup, even on disconnect.
            run.Reserved = true;
            return null;
        }

        async Task<PhoneHomeFrame> StartLaunchAsync()
        {
            // The reservation excludes another launch of this id. Make its watermark durable
            // before any process can exist, without making another session wait for the flush.
            timing.Step("generationWrite");
            if (launch.AcceptedStartedAt is { } accepting)
                _launchGenerations.Record(launch.SessionId, accepting);
            var processMayExist = false;
            run.StartClock();
            try
            {
                timing.Step("runtime");
                var started = await _runtime.StartAsync(launch, () => processMayExist = true, timing.Step, run.Stop);
                timing.Step("reply");
                run.Started = true;
                trace.Outcome = "started";
                return Result(request, started);
            }
            catch when (!processMayExist && launch.AcceptedStartedAt is not null)
            {
                timing.Step("withdraw");
                // Nothing of this generation exists, so the record must not refuse its re-send,
                // unless a stop ended it.
                run.UnlessStopped(() => WithdrawGeneration(launch.SessionId, launch.AcceptedStartedAt.Value));
                throw;
            }
        }
    }

    // Step names are constants from the dispatcher and runtime. Never collect launch arguments or paths.
    private sealed class LaunchTiming(TimeProvider time)
    {
        private readonly List<(string Name, long At)> _steps = [];
        private long _waitMs;
        private long _holdMs;
        private long? _start;

        public void Step(string name) => _steps.Add((name, time.GetTimestamp()));

        public void Acquired(long waiting, long acquired)
        {
            _waitMs = (long)time.GetElapsedTime(waiting, acquired).TotalMilliseconds;
            _steps.Add(("admission", acquired));
        }

        public void Released(long holdMs, long released)
        {
            _holdMs = holdMs;
            _start = released;
            _steps.Add(("dispatch", released));
        }

        public void LogIfSlow(ILogger logger, PhoneHomeFrame request, Guid sessionId)
        {
            if (_start is not { } start) return;
            var end = time.GetTimestamp();
            var startMs = (long)time.GetElapsedTime(start, end).TotalMilliseconds;
            if (_holdMs <= 5000 && startMs <= 5000) return;
            var steps = _steps.Select((step, i) =>
            {
                var until = i + 1 < _steps.Count ? _steps[i + 1].At : end;
                return $"{step.Name}Ms={(long)time.GetElapsedTime(step.At, until).TotalMilliseconds}";
            });
            logger.LogInformation(
                "Runner launch timing owner={OwnerLabel} requestId={RequestId} session={SessionId} waitMs={WaitMs} holdMs={HoldMs} startMs={StartMs} steps={Steps}",
                request.Operation, request.RequestId, sessionId, _waitMs, _holdMs, startMs, string.Join(" ", steps));
        }
    }

    /// <summary>CARD-0683: one launch, from its arrival to its end, apart from the connection that asked for it.</summary>
    private sealed class LaunchRun
    {
        private readonly CancellationTokenSource _stop;
        private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly object _gate = new();
        private bool _placing;

        public LaunchRun(RunnerLaunchRequest launch, TimeProvider time)
        {
            Launch = launch;
            Timing = new(time);
            _stop = new(Timeout.InfiniteTimeSpan, time);
            Stop = _stop.Token;
        }

        public RunnerLaunchRequest Launch { get; }
        public LaunchTiming Timing { get; }
        public WorkspaceSlotRecord? Slot { get; set; }
        public bool Reserved { get; set; }
        public CancellationToken Stop { get; }
        public Task Finished => _finished.Task;

        /// <summary>Why <see cref="Stop"/> fired: a stop of its session, the runner's own end, or else the time limit.</summary>
        public bool StopRequested { get; private set; }
        public bool RunnerEnds { get; private set; }
        public bool Accepted { get; private set; }
        public bool Started { get; set; }

        public void StartClock()
        {
            Accepted = true;
            _stop.CancelAfter(PhoneHomeProtocol.LaunchTimeout);
        }

        /// <summary>
        /// A Linux custody placement cannot be taken back once its host may hold the request. From here
        /// a session's stop waits for it (it has its own request limit) and then ends the session.
        /// </summary>
        public void BeginPlacement()
        {
            lock (_gate)
            {
                if (StopRequested)
                    throw new OperationCanceledException(Stop);
                _placing = true;
            }
        }

        /// <summary>
        /// Ends the launch for a stop of its session, unless its placement is under way.
        /// <paramref name="fence"/> records its generation in the same step: the stop may lose its
        /// connection right after, and the launch may not withdraw a generation that was stopped.
        /// </summary>
        public async Task StopAsync(Action fence)
        {
            var stops = false;
            try
            {
                lock (_gate)
                {
                    if (_placing)
                        return;
                    StopRequested = stops = true;
                    fence();
                }
            }
            finally
            {
                if (stops)
                    await CancelAsync();
            }
        }

        /// <summary>The runner's own end also cancels a placement.</summary>
        public Task EndAsync()
        {
            RunnerEnds = true;
            return CancelAsync();
        }

        public void UnlessStopped(Action action)
        {
            lock (_gate)
            {
                if (!StopRequested)
                    action();
            }
        }

        private async Task CancelAsync()
        {
            try { await _stop.CancelAsync(); }
            catch (ObjectDisposedException) { /* The launch ended first. */ }
        }

        public void Finish()
        {
            _stop.Dispose();
            _finished.SetResult();
        }
    }

    /// <summary>
    /// CARD-0683: ends the launches of a session that is being stopped, so the stop does not wait for
    /// them to succeed first, and records their generations, so a re-send cannot start one again even
    /// when the stop itself is lost while it waits for the lock.
    /// </summary>
    private async Task StopLaunchesAsync(Guid sessionId, DateTime? generation = null)
    {
        foreach (var run in _launches.Keys)
        {
            var launch = run.Launch;
            if (launch.SessionId != sessionId
                || (generation is not null && !SessionGeneration.Equal(launch.AcceptedStartedAt, generation)))
                continue;
            await run.StopAsync(() =>
            {
                if (launch.AcceptedStartedAt is { } stopped)
                    _launchGenerations.Record(sessionId, stopped);
            });
        }
    }

    /// <summary>
    /// CARD-0683: the runner is stopping or retiring. Cancels every launch still under way, returns
    /// once each has taken down what it started, and counts the accepted ones that so got no session. A
    /// session that already runs stays in its detached host, for the next runner to adopt.
    /// </summary>
    internal async Task<int> EndLaunchesAsync()
    {
        var runs = _launches.Keys.ToArray();
        foreach (var run in runs)
            await run.EndAsync();
        await Task.WhenAll(runs.Select(run => run.Finished));
        return runs.Count(run => run is { Accepted: true, Started: false });
    }

    private void WithdrawGeneration(Guid sessionId, DateTime generation)
    {
        try { _launchGenerations.Withdraw(sessionId, generation); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // The record that stays can only refuse a re-send.
            _logger.LogWarning(ex, "Launch generation of session {SessionId} could not be withdrawn", sessionId);
        }
    }

    private async Task LogUnheardLaunchAsync(LaunchRun run, Task<PhoneHomeFrame> ended)
    {
        var sessionId = run.Launch.SessionId;
        try
        {
            var reply = await ended;
            _logger.LogInformation("Phone-home Launch session={SessionId} outlived its connection: outcome={Outcome}",
                sessionId, reply.Kind == PhoneHomeFrameKind.Error ? $"refused:{reply.ErrorCode}" : "started");
        }
        catch (OperationCanceledException) when (!run.Accepted)
        {
            _logger.LogInformation("Phone-home Launch session={SessionId} was not accepted before its connection ended", sessionId);
        }
        catch (PhoneHomeAdmissionException ex)
        {
            _logger.LogInformation("Phone-home Launch session={SessionId} outlived its connection: refused:{Code} {Reason}",
                sessionId, ex.Code, ex.Message);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Phone-home Launch session={SessionId} ended without a session after its connection was lost",
                sessionId);
        }
    }

    private Task<PhoneHomeFrame> MirrorAsync(PhoneHomeFrame request, CancellationToken ct)
    {
        var raw = request.Payload?.GetRawText();
        if (string.IsNullOrWhiteSpace(raw))
            throw new ArgumentException("Workspace mirror body is required.");
        var validation = PhoneHomeWorkspaceMirrorContract.ValidateRequest(raw);
        if (!validation.IsValid)
            throw new PhoneHomeAdmissionException(
                PhoneHomeProblemTypes.UnsupportedTarget,
                "Mirror request was refused: " + validation.Reason, 409);
        var body = request.Payload?.Deserialize<PhoneHomeWorkspaceMirrorRequest>(PhoneHomeFraming.Json)
            ?? throw new ArgumentException("Workspace mirror body is required.");
        var workspace = Workspace();
        var path = body.Slot == true ? null : workspace.MirrorPath(body.Name);
        return MutateAsync(request, async outside =>
        {
            if (body.Binding is { } requested)
            {
                // A foreign runner id stays runner_store_mismatch when the registration
                // file is absent. C1032_StoreMismatchRefused dispatches that shape.
                if (!string.Equals(requested.RunnerId, _settings.RunnerId, StringComparison.Ordinal))
                    throw new PhoneHomeAdmissionException(
                        PhoneHomeProblemTypes.UnsupportedTarget, "runner_store_mismatch", 409);
                if (!TryReadRegistrationStore(out var recipientStore))
                    throw new PhoneHomeAdmissionException(
                        PhoneHomeProblemTypes.UnsupportedTarget, "recipient_store_unreadable", 409);
                workspace.BindRecipient(_settings.RunnerId, recipientStore);
                if (!Guid.TryParse(requested.RunnerStoreId, out var requestedStore)
                    || requestedStore == Guid.Empty
                    || requestedStore != recipientStore)
                    throw new PhoneHomeAdmissionException(
                        PhoneHomeProblemTypes.UnsupportedTarget, "runner_store_mismatch", 409);
            }
            else
            {
                // The authenticated server request decides binding presence. Omission
                // deliberately selects legacy path-only creation, without registration
                // admission, a binding receipt, a preparation ledger or an owner claim.
                // No later slice in the CARD-1032 plan removes this compatibility path.
                workspace.BindRecipient(_settings.RunnerId, RecipientStoreId());
            }
            if (body.Slot == true && workspace.SlotPool is not null && body.Binding is { } binding)
                await _slots.PrepareMirrorAsync(binding.TaskId, ct, outside);
            if (workspace.SlotPool?.IsCleaningBranch(body.Branch) == true)
                throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.UnsupportedTarget,
                    WorkspaceSlotCodes.BranchCheckedOut + ": branch is being released.", 409);
            // CARD-1677 D-2: stamped before the mirror runs, so a retain that follows it keeps the tree.
            if (path is not null)
                _workspaceActivity.RecordMirror(path);
            return Result(request, body.Slot == true
                ? await workspace.MirrorSlotAsync(body, ct)
                : await workspace.MirrorAsync(body, ct));
        }, ct, run => body.Slot == true
            ? ConflictsWithPool(run, taskId: body.Binding?.TaskId)
            : path is null || RunnerWorkspaceUseGate.Overlaps(run.Launch.Cwd, path));
    }

    private Task<PhoneHomeFrame> ReleaseWorkspaceSlotAsync(PhoneHomeFrame request, CancellationToken ct)
    {
        var body = request.Payload?.Deserialize<PhoneHomeWorkspaceSlotReleaseRequest>(PhoneHomeFraming.Json)
            ?? throw new ArgumentException("Workspace slot release body is required.");
        return MutateAsync(request, async outside =>
        {
            try { return Result(request, await _slots.ReleaseAsync(body, ct, outside: outside)); }
            catch (PhoneHomeAdmissionException ex) when (ex.Message == WorkspaceSlotCodes.GenerationMismatch)
            {
                // The mutation is still refused. A newer server can reconcile the original
                // release from the saved receipt without touching the current owner.
                var refusal = Error(request, ex.Code, ex.Message, ex.StatusCode);
                var receipt = Workspace().SlotPool?.Ledger().Settlement(body);
                return receipt is null ? refusal
                    : refusal with { Payload = JsonSerializer.SerializeToElement(receipt, PhoneHomeFraming.Json) };
            }
        }, ct, run => ConflictsWithPool(run, slotId: body.SlotId));
    }

    private async Task<PhoneHomeFrame> KillGenerationAsync(PhoneHomeFrame request, CancellationToken ct)
    {
        var body = request.Payload?.Deserialize<RunnerKillGenerationRequest>(PhoneHomeFraming.Json)
            ?? throw new ArgumentException("Kill-generation body is required.");
        var sessionId = ReadSessionId(request);
        await StopLaunchesAsync(sessionId, body.ExpectedAcceptedStartedAt);
        // Before the lock: its holder may wait for this session's gate, behind an input that waits for the host.
        using var stop = _runtime.BeginStop(sessionId, body.ExpectedAcceptedStartedAt);
        return await MutateAsync(request, async () =>
        {
            // The launch may still be in preflight. Raise the durable watermark under the
            // same gate as admission before looking for a process to stop.
            if (body.PreventLaunch)
                _launchGenerations.Record(sessionId, body.ExpectedAcceptedStartedAt);

            var result = await _runtime.KillGenerationAsync(sessionId, body.ExpectedAcceptedStartedAt, ct);
            if (!body.PreventLaunch)
                return Result(request, result);

            // A kill can return after its exit wait expires. Hold the caller's claim until
            // the fenced generation is absent or its actual exit is confirmed.
            var stopped = result.Outcome is KillGenerationOutcomes.Missing or KillGenerationOutcomes.Mismatch
                or KillGenerationOutcomes.AlreadyExited;
            if (result.Outcome == KillGenerationOutcomes.Killed)
                stopped = (await _runtime.GetAsync(sessionId, ct)).Status == "Exited";
            return Result(request, result with { LaunchFenced = stopped });
        }, ct, run => run.Launch.SessionId == sessionId);
    }

    private async Task<PhoneHomeFrame> ReleaseSlotAsync(PhoneHomeFrame request, CancellationToken ct)
    {
        var reason = request.Payload is { } payload
            && payload.TryGetProperty("reason", out var raw)
            && raw.ValueKind == JsonValueKind.String
            ? raw.GetString()
            : null;
        if (string.IsNullOrWhiteSpace(reason))
            throw new PhoneHomeAdmissionException(
                PhoneHomeProblemTypes.UnsupportedTarget, "A release reason is required.", 400);
        var sessionId = ReadSessionId(request);
        await StopLaunchesAsync(sessionId);
        using var stop = _runtime.BeginStop(sessionId);
        return await MutateAsync(request, async () =>
            Result(request, await _runtime.ReleaseSlotAsync(sessionId, reason, ct)), ct, run => run.Launch.SessionId == sessionId);
    }

    /// <summary>GitHub #257: the repo command host, or unsupported when this runner has not opted in.</summary>
    private RunnerRepoCommands RepoCommands() =>
        _repoCommands is { Enabled: true } commands
            ? commands
            : throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.UnsupportedOperation, "unsupported_operation", 501);

    /// <summary>GitHub #264: the setting overrides, or unsupported when they are off on this runner.</summary>
    private RunnerSettingOverridesProvider SettingOverrides() =>
        _settingOverrides is { Enabled: true } overrides
            ? overrides.Provider
            : throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.UnsupportedOperation, "unsupported_operation", 501);

    private async Task<CodexQuotaReadResult> ReadCodexQuotaAsync(PhoneHomeFrame frame, CancellationToken ct)
    {
        if (_codexQuota?.Enabled != true)
            throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.UnsupportedOperation, "unsupported_operation", 501);
        var request = frame.Payload?.Deserialize<CodexQuotaReadRequest>(PhoneHomeFraming.Json);
        if (request?.IsValid != true)
            throw new ArgumentException("A valid Codex quota read binding is required.");
        if (!TryReadRegistrationStore(out var store) || store != request.RunnerStoreId)
            return new(request, CodexQuotaReadStatus.BindingSuperseded);

        var result = await _codexQuota.ReadAsync(request, ct);
        return TryReadRegistrationStore(out var currentStore) && currentStore == store
            ? result : new(request, CodexQuotaReadStatus.BindingSuperseded);
    }

    /// <summary>
    /// CARD-0628 D-7 / CARD-0647. Read-only: the probe's DTO for a provider this runner can measure.
    /// An unknown provider is <see cref="PhoneHomeProblemTypes.UnsupportedTarget"/>; a runner built
    /// without a probe answers "cannot tell" rather than guessing.
    /// </summary>
    private async Task<RunnerProviderAuthDto> ProviderAuthAsync(PhoneHomeFrame request, CancellationToken ct)
    {
        var body = request.Payload?.Deserialize<PhoneHomeProviderAuthRequest>(PhoneHomeFraming.Json);
        var provider = CanonicalAuthProvider(body?.Provider);
        if (provider is null)
            throw new PhoneHomeAdmissionException(
                PhoneHomeProblemTypes.UnsupportedTarget,
                $"Provider '{body?.Provider}' has no auth probe on this runner; only "
                + $"'{ClaudeAuthProbe.ProviderName}', '{GrokAuthProbe.ProviderName}' and '{ICodexRunnerBackend.AuthProviderName}' are measured.",
                400);
        if (_authProbe is null)
            return new RunnerProviderAuthDto(provider, null, null, null, DateTimeOffset.UtcNow, "probe_unavailable");
        return await _authProbe.ProbeAsync(provider, ct);
    }

    private static string? CanonicalAuthProvider(string? provider)
    {
        if (string.Equals(provider, ClaudeAuthProbe.ProviderName, StringComparison.OrdinalIgnoreCase))
            return ClaudeAuthProbe.ProviderName;
        if (string.Equals(provider, GrokAuthProbe.ProviderName, StringComparison.OrdinalIgnoreCase))
            return GrokAuthProbe.ProviderName;
        if (string.Equals(provider, ICodexRunnerBackend.AuthProviderName, StringComparison.OrdinalIgnoreCase))
            return ICodexRunnerBackend.AuthProviderName;
        return null;
    }

    /// <summary>
    /// CARD-0628 D-7 backstop. The server's pre-flight should already have failed a task bound to
    /// a signed-out runner; this is the runner refusing to start Claude onto its sign-in screen
    /// when that pre-flight did not run (an older server, the setting off, a named agent). Only a
    /// definite "signed out" refuses: an unknown answer, or no probe, admits.
    /// </summary>
    private async Task RejectSignedOutClaudeAsync(RunnerLaunchRequest launch, CancellationToken ct)
    {
        if (!_settings.ClaudeAuthProbeEnabled || _authProbe is null || !IsClaudeExe(launch.Exe))
            return;
        var answer = await _authProbe.ProbeAsync(ClaudeAuthProbe.ProviderName, ct);
        if (answer.LoggedIn != false)
            return;
        throw new PhoneHomeAdmissionException(
            PhoneHomeProblemTypes.ProviderSignInRequired,
            $"Claude Code is not signed in on runner '{_settings.RunnerId}' (CLAUDE_CONFIG_DIR={_settings.ClaudeHome}). "
            + $"Provision {ClaudeAuthProbe.OAuthTokenVariable} (from `claude setup-token`) in the runner's environment, "
            + $"or run `claude auth login` as uid 1654 with CLAUDE_CONFIG_DIR={_settings.ClaudeHome}, then re-dispatch.",
            409);
    }

    /// <summary>
    /// Refuse a missing or unreadable Grok store, or one with only expired credentials
    /// lacking a refresh marker. Grok handles refresh after launch. Unknown still admits.
    /// </summary>
    private async Task RejectSignedOutGrokAsync(RunnerLaunchRequest launch, CancellationToken ct)
    {
        if (!_settings.GrokAuthProbeEnabled || _authProbe is null || !IsGrokExe(launch.Exe))
            return;
        var answer = await _authProbe.ProbeAsync(GrokAuthProbe.ProviderName, ct);
        if (answer.LoggedIn != false)
            return;
        throw new PhoneHomeAdmissionException(
            PhoneHomeProblemTypes.ProviderSignInRequired,
            $"Grok is not signed in on runner '{_settings.RunnerId}' (GROK_HOME={_settings.GrokHome}). "
            + $"Run `grok login` as uid 1654 with GROK_HOME={_settings.GrokHome}, then re-dispatch.",
            409);
    }

    /// <summary>
    /// CARD-0660 D-7/D-9. Same backstop for Codex: only a definite "signed out" (no
    /// <c>CODEX_HOME/auth.json</c>) refuses; unknown, no probe, or the setting off admits. The
    /// probe reads metadata only, so this message never carries the file's contents.
    /// </summary>
    private async Task RejectSignedOutCodexAsync(RunnerLaunchRequest launch, CancellationToken ct)
    {
        if (!_settings.CodexAuthProbeEnabled || _authProbe is null || !IsCodexExe(launch.Exe))
            return;
        var answer = await _authProbe.ProbeAsync(ICodexRunnerBackend.AuthProviderName, ct);
        if (answer.LoggedIn != false)
            return;
        throw new PhoneHomeAdmissionException(
            PhoneHomeProblemTypes.ProviderSignInRequired,
            $"Codex is not signed in on runner '{_settings.RunnerId}' (CODEX_HOME={_settings.CodexHome}). "
            + $"Run `codex login --device-auth` as uid 1654 with CODEX_HOME={_settings.CodexHome}, then re-dispatch.",
            409);
    }

    /// <summary>
    /// CARD-0640. The image's own <c>grok</c>, by bare name or the exact path the runner
    /// Dockerfile installs it to. Any other path, even one ending in <c>/grok</c>
    /// (<c>/opt/evil/grok</c>, a <c>..</c> escape, a relative <c>./grok</c>), is not this image's.
    /// </summary>
    internal static bool IsGrokExe(string? exe) =>
        string.Equals(exe, "grok", StringComparison.Ordinal)
        || string.Equals(exe, ImageGrokPath, StringComparison.Ordinal);

    /// <summary>Where <c>docker/session-runner-grok/Dockerfile</c> installs the Grok CLI.</summary>
    internal const string ImageGrokPath = "/usr/local/bin/grok";

    /// <summary>
    /// CARD-0628 D-5: the image's own <c>claude</c>, by bare name or the exact path the runner
    /// Dockerfile installs it to. Any other path, even one ending in <c>/claude</c>
    /// (<c>/opt/evil/claude</c>, a <c>..</c> escape, a relative <c>./claude</c>), is not this image's.
    /// </summary>
    internal static bool IsClaudeExe(string? exe) =>
        string.Equals(exe, "claude", StringComparison.Ordinal)
        || string.Equals(exe, ImageClaudePath, StringComparison.Ordinal);

    /// <summary>Where <c>docker/session-runner-grok/Dockerfile</c> installs Claude Code.</summary>
    internal const string ImageClaudePath = "/usr/local/bin/claude";

    /// <summary>
    /// CARD-0660 D-7: the image's own native <c>codex</c>, by bare name or the exact link the runner
    /// Dockerfile installs. The desktop's <c>codex.cmd</c>, another directory's <c>codex</c>, a
    /// relative <c>./codex</c> or a <c>..</c> escape is not this image's.
    /// </summary>
    internal static bool IsCodexExe(string? exe) =>
        string.Equals(exe, "codex", StringComparison.Ordinal)
        || string.Equals(exe, ImageCodexPath, StringComparison.Ordinal);

    /// <summary>Where <c>docker/session-runner-grok/Dockerfile</c> links the native Codex CLI.</summary>
    internal const string ImageCodexPath = "/usr/local/bin/codex";

    /// <summary>
    /// CARD-0660 D-7 (review of ff170389): an admitted bare <c>codex</c> launches as
    /// <see cref="ImageCodexPath"/>, so which binary runs never depends on a PATH lookup in the
    /// child's environment. Every other field, the launch's own PATH included, is unchanged.
    /// </summary>
    internal static RunnerLaunchRequest WithImageCodexPath(RunnerLaunchRequest launch) =>
        string.Equals(launch.Exe, "codex", StringComparison.Ordinal) ? launch with { Exe = ImageCodexPath } : launch;

    /// <summary>
    /// A native Windows runner: an admitted bare <c>claude</c>, <c>codex</c> or <c>grok</c> starts the
    /// executable this host configured under <see cref="PhoneHomeSettings.Executables"/>, so the
    /// process never depends on a PATH lookup in the child's environment. Runs after admission and
    /// the sign-in probes, which are keyed on the bare name. Anything else is unchanged.
    /// </summary>
    internal static RunnerLaunchRequest WithConfiguredExecutable(
        RunnerLaunchRequest launch, IReadOnlyDictionary<string, string>? executables) =>
        executables is not null && launch.Exe is { } exe
            && PhoneHomeSettings.KnownExecutableNames.Contains(exe)
            && executables.TryGetValue(exe, out var path) && !string.IsNullOrWhiteSpace(path)
            ? launch with { Exe = path }
            : launch;

    internal void RejectUnsupportedLaunch(RunnerLaunchRequest launch)
    {
        // CARD-0604 D-2 / CARD-0628 D-5 / CARD-0660 D-7: grok, claude, codex, or an image-owned executable from the allow list.
        // The runner keeps its own copy of that list: it is the image's contract, and the server telling it to run
        // some other path is exactly what this refusal exists for.
        var isGrok = IsGrokExe(launch.Exe);
        var isAllowedRaw = !string.IsNullOrWhiteSpace(launch.Exe)
            && _settings.RawExeAllowList.Any(allowed => string.Equals(allowed, launch.Exe, StringComparison.Ordinal));
        var isClaude = IsClaudeExe(launch.Exe);
        var isCodex = IsCodexExe(launch.Exe);
        if (!isGrok && !isClaude && !isCodex && !isAllowedRaw)
            throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.UnsupportedTarget, "Only an image-owned executable may launch.", 409);

        // CARD-0604 D-15: the workspace root itself, or a mirror worktree directly under it. A
        // path that merely starts with the same characters ("/workspace") is not under "/work",
        // and "/work/worktrees/../.." must not escape it.
        // CARD-1695: one standing checkout directly under <AllowedCwd>/agents/<segment>.
        if (!IsAdmittedCwd(launch.Cwd))
            throw new PhoneHomeAdmissionException(
                PhoneHomeProblemTypes.UnsupportedTarget,
                $"cwd must be '{_settings.AllowedCwd}' or a worktree directly under '{_settings.AllowedCwd}/worktrees/' or a standing checkout directly under '{_settings.AllowedCwd}/agents/<segment>'.",
                409);
        RejectLinkedStandingCheckout(launch.Cwd);
        if (!string.Equals(launch.Backend, SessionBackends.PtyHost, StringComparison.OrdinalIgnoreCase)
            && launch.Backend is not null)
            throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.UnsupportedTarget, "Herdr and unknown backends are refused.", 409);
        if (launch.Herdr is not null)
            throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.UnsupportedTarget, "Herdr launches are refused.", 409);
        // CARD-0604 D-19 / G-37 (Cut B). A verification binding is admitted only when this
        // runner actually advertises a custody backend AND the binding names that exact backend
        // and this runner's own store. Cut A refused every binding outright because the runner
        // had no containment at all; refusing on capability rather than on principle is what
        // makes a Linux SourceLanding possible without ever fabricating a Windows receipt.
        if (launch.VerificationBinding is { } binding)
        {
            if (_runtime.VerificationCustodyBackend is not { } advertised)
                throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.UnsupportedTarget,
                    "This runner advertises no verification custody backend.", 409);
            if (!VerificationCustodyBackends.IsSupported(binding.Backend) || binding.Backend != advertised)
                throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.UnsupportedTarget,
                    "verification_custody_invalid_binding", 409);
            if (binding.RunnerStoreId != _runtime.RunnerStoreId)
                throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.StoreMismatch,
                    "verification_custody_invalid_binding", 409);
        }
        if (launch.MemoryLimitMb != 0)
            throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.UnsupportedTarget, "Memory limit must be zero.", 409);
        // CARD-0628 D-5 / CARD-0660: the three agents this image carries, each with a runtime tailer
        // (Codex's CodexTranscriptTailer reads the launch's CODEX_HOME). Anything else has none here.
        if (launch.TranscriptFormat is not null
            && !string.Equals(launch.TranscriptFormat, TranscriptFormats.Grok, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(launch.TranscriptFormat, TranscriptFormats.Claude, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(launch.TranscriptFormat, TranscriptFormats.Codex, StringComparison.OrdinalIgnoreCase))
            throw new PhoneHomeAdmissionException(
                PhoneHomeProblemTypes.UnsupportedTarget, "Only the Grok, Claude and Codex transcript formats are admitted.", 409);
    }

    /// <summary>
    /// CARD-0604 D-15/G-22. The allowed cwd, or a single-segment mirror directly under its
    /// <c>worktrees/</c> directory. Traversal, absolute escapes and sibling prefixes are refused.
    /// </summary>
    private async Task<PhoneHomeFrame> ReadWorkspaceRepositoryIdentityAsync(PhoneHomeFrame request, CancellationToken ct)
    {
        var body = request.Payload?.Deserialize<WorkspaceRepositoryIdentityRequest>(PhoneHomeFraming.Json)
            ?? throw new ArgumentException("Workspace repository identity body is required.");
        if (body.Version != 1 || !WorkspaceRepositoryIdentityRequest.Supported(_runtime.Capabilities()))
            return Result(request, new WorkspaceRepositoryIdentityResult(WorkspaceRepositoryIdentityOutcome.Held, "identity_unsupported"));
        return Result(request, await _runtime.ReadWorkspaceRepositoryIdentityAsync(body, ct));
    }

    /// <summary>
    /// CARD-1677 D-6. Phase A (the recent-use guard of D-2, every check, then <c>git worktree move</c>) runs under the mutation lock;
    /// phase B (the unforced <c>git worktree remove</c> of a multi-GiB tree) runs after the lock is
    /// released. Input uses only the runtime per-session gate, independently of both phases. Phase B runs only for a moved tree.
    /// </summary>
    private async Task<PhoneHomeFrame> RetainAsync(PhoneHomeFrame request, CancellationToken ct)
    {
        RequireRetentionCapability();
        var body = request.Payload?.Deserialize<PhoneHomeWorkspaceRetainRequest>(PhoneHomeFraming.Json)
            ?? throw new ArgumentException("Workspace retain body is required.");
        WorkspaceRetainStep? step = null;
        var locked = await MutateAsync(request, async () =>
        {
            // D-2: ordered with Mirror and Launch, so a re-dispatch after the server's reread is seen here.
            if (WorkspaceUse(body.Path ?? "") is { } use)
                return Result(request, new PhoneHomeWorkspaceRetainResponse(WorkspaceRetentionCodes.Kept, use.Reason, Detail: use.Detail));
            step = await _runtime.RetainWorkspaceCheckAndMoveAsync(body, ct);
            return Result(request, step.Final ?? new PhoneHomeWorkspaceRetainResponse(WorkspaceRetentionCodes.Kept));
        }, ct);
        if (step is not { Moved: true })
            return locked;
        return Result(request, await _runtime.RetainWorkspaceCompleteAsync(step, ct));
    }

    private async Task<PhoneHomeFrame> RetentionInventoryAsync(PhoneHomeFrame request, CancellationToken ct)
    {
        RequireRetentionCapability();
        return Result(request, await _runtime.WorkspaceRetentionInventoryAsync(ct));
    }

    /// <summary>
    /// CARD-1677 S2. Not a workspace mutation (it never touches the worktree root), so it never takes the mutation
    /// lock: a long sweep cannot stall a session's Input. Only a surface that advertises tempSweepV1 reaches it.
    /// </summary>
    private async Task<PhoneHomeFrame> TempSweepAsync(PhoneHomeFrame request, CancellationToken ct)
    {
        if (_runtime.Capabilities().Features?.Contains(RunnerCapabilityFeatures.TempSweepV1, StringComparer.Ordinal) != true)
            throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.UnsupportedOperation,
                "Temp sweep is not supported on this runner.", 501);
        var body = request.Payload?.Deserialize<PhoneHomeTempSweepRequest>(PhoneHomeFraming.Json)
            ?? throw new ArgumentException("Temp sweep body is required.");
        return Result(request, await _runtime.TempSweepAsync(body, ct));
    }

    // A surface that does not advertise retention never reaches its (refusing) members or any engine.
    private void RequireRetentionCapability()
    {
        if (_runtime.Capabilities().Features?.Contains(RunnerCapabilityFeatures.WorkspaceRetentionV1, StringComparer.Ordinal) != true)
            throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.UnsupportedOperation,
                "Workspace retention is not supported on this runner.", 501);
    }

    internal bool IsAdmittedCwd(string? cwd) =>
        RunnerWorkspaceCwd.IsAdmitted(cwd, _settings.AllowedCwd, OperatingSystem.IsWindows());

    private string? SlotIdForPath(string path) => _settings.WorkspaceSlots.Enabled
        && RunnerWorkspaceSlotPool.SlotIdForLeaf(Path.GetFileName(Path.TrimEndingDirectorySeparator(path)).ToLowerInvariant()) is { } id
        && RunnerWorkspaceSlotPool.Within(RunnerWorkspaceService.WorkspaceRoots(_settings.AllowedCwd).Worktrees, path)
            ? id : null;

    private WorkspaceSlotRecord RequireLeasedSlot(string path)
    {
        if (Workspace().SlotPool!.SlotContaining(path) is not { State: WorkspaceSlotStates.Leased, ReleaseRequested: false } slot)
            throw new PhoneHomeAdmissionException(DirectWorkspaceSlotLaunchGate.NotLeased,
                "A workspace slot must be leased before use.", 409);
        return slot;
    }

    private bool ConflictsWithPool(LaunchRun run, string? slotId = null, Guid? taskId = null)
    {
        // Recovery and maintenance skip leased slots without a release request. Only a release
        // of this slot or a mirror replay for its task can select the lease checked at admission.
        if (run.Slot is { } slot)
            return slot.Id == slotId || slot.TaskId == taskId;

        // A non-slot launch can still cover the entire pool or reach it through an alias.
        var cwd = run.Launch.Cwd;
        return RunnerWorkspaceSlotPool.Within(cwd, Workspace().WorktreeRoot)
            || RunnerWorkspaceUseGate.Normalize(cwd) is not { } resolved
            || !RunnerWorkspaceService.PathsEqual(cwd, resolved);
    }

    /// <summary>
    /// CARD-1825. A standing launch lstats <c>&lt;AllowedCwd&gt;/agents</c> and the leaf.
    /// A symlink or junction at either path is refused, as is a leaf that is not a real directory.
    /// Worktree and root launches are not inspected.
    /// </summary>
    private void RejectLinkedStandingCheckout(string? cwd)
    {
        if (!RunnerWorkspaceAdmission.TryGetStandingCheckout(
                cwd, _settings.AllowedCwd, OperatingSystem.IsWindows(), out var agentsDirectory, out var checkout))
            return;
        if (StandingCheckoutLink.IsSymlinkOrJunction(agentsDirectory))
            throw new PhoneHomeAdmissionException(
                PhoneHomeProblemTypes.UnsupportedTarget,
                $"standing agents directory '{agentsDirectory}' must be a real directory, not a symlink or junction.",
                409);
        if (!StandingCheckoutLink.IsRealDirectory(checkout))
            throw new PhoneHomeAdmissionException(
                PhoneHomeProblemTypes.UnsupportedTarget,
                $"standing checkout '{checkout}' must be a real directory, not a symlink, junction, or other file.",
                409);
    }

    private bool CanReleaseTerminal => OperatingSystem.IsLinux() && _settings.Enabled
        && _settings.WorkspaceSlots.Enabled && ReleaseAuthority is not null;

    private async Task<PhoneHomeFrame> ReleaseTerminalAsync(PhoneHomeFrame request, CancellationToken ct)
    {
        if (!CanReleaseTerminal)
            return Error(request, PhoneHomeProblemTypes.UnsupportedOperation, "workspace_slot_release_unsupported", 409);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        var token = deadline.Token;
        try
        {
            return await MutateAsync(request, async () =>
            {
                var lease = request.Payload?.Deserialize<TerminalSlotRelease>(PhoneHomeFraming.Json);
                if (lease is null || lease.RunnerId != _settings.RunnerId || !TryReadRegistrationStore(out var store)
                    || lease.RunnerStoreId != store)
                    return Error(request, PhoneHomeProblemTypes.UnsupportedTarget, "runner_store_mismatch", 409);

                // No pool maintenance here. It can settle a pending release before strict admission.
                var check = new SlotReleaseAuthorityCheck(lease, request.Epoch, request.RequestId);
                var answer = await Workspace().SlotPool!.ReleaseTerminalAsync(lease,
                    path => WorkspaceUse(path)?.Reason == WorkspaceRetentionCodes.WorkspaceInUse,
                    cancellation => ReleaseAuthority!.RequireReleaseAsync(check, cancellation), token);
                return Result(request, answer);
            }, token);
        }
        catch (RetentionAuthorityUnavailableException)
        {
            return Error(request, PhoneHomeProblemTypes.Unavailable, "release_authority_unavailable", 503);
        }
        catch (PhoneHomeAdmissionException ex)
        {
            return Error(request, ex.Code, TerminalSlotRelease.RefusalCode(ex.Message), 409);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning("Terminal release {RequestId} could not be confirmed ({Error})", request.RequestId, ex.GetType().Name);
            return Error(request, PhoneHomeProblemTypes.Unavailable, "workspace_slot_release_unavailable", 503);
        }
    }

    private (string Reason, string Detail)? WorkspaceUse(string path)
    {
        var live = _runtime.List().Where(session => session.Status != "Exited").Select(session => session.SessionId);
        return _workspaceActivity.Covers(path, TimeSpan.FromMinutes(_settings.RetentionRecentUseMinutes), live);
    }

    /// <summary>
    /// Runs <paramref name="action"/> under the mutation lock. <paramref name="ct"/> ends only the wait
    /// for the lock and any conflicting launch reservation. Nothing here stops an action that has started.
    /// </summary>
    private Task<T> MutateAsync<T>(PhoneHomeFrame request, Func<Task<T>> action, CancellationToken ct,
        Func<LaunchRun, bool>? conflicts = null) => MutateAsync(request, _ => action(), ct, conflicts);

    private async Task<T> MutateAsync<T>(PhoneHomeFrame request, Func<RunSlotCleanup, Task<T>> action,
        CancellationToken ct, Func<LaunchRun, bool>? conflicts = null, LaunchRun? admission = null)
    {
        long waiting = 0, acquired = 0;
        await EnterAsync(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            return await action(OutsideAsync);
        }
        finally { Exit(); }

        async Task OutsideAsync(Func<Task> cleanup)
        {
            Exit();
            try { await cleanup(); }
            // Even on disconnect the caller still owns a reservation to unwind under this gate.
            finally { await EnterAsync(CancellationToken.None); }
        }

        async Task EnterAsync(CancellationToken token)
        {
            waiting = _time.GetTimestamp();
            while (true)
            {
                await MutationLock.WaitAsync(token);
                acquired = _time.GetTimestamp();
                Task? pending;
                try { pending = BlockingStart(admission, request.Operation, conflicts); }
                catch
                {
                    MutationLock.Release();
                    throw;
                }
                if (pending is null)
                    break;
                MutationLock.Release();
                await pending.WaitAsync(token);
            }
            admission?.Timing.Acquired(waiting, acquired);
        }

        void Exit()
        {
            var waitMs = (long)_time.GetElapsedTime(waiting, acquired).TotalMilliseconds;
            var released = _time.GetTimestamp();
            var holdMs = (long)_time.GetElapsedTime(acquired, released).TotalMilliseconds;
            MutationLock.Release();
            admission?.Timing.Released(holdMs, released);
            if (waitMs >= 250 || holdMs >= 250)
                _logger.LogInformation(
                    "Runner lock timing lock={LockName} owner={OwnerLabel} waitMs={WaitMs} holdMs={HoldMs} requestId={RequestId}",
                    "workspace-mutation", request.Operation, waitMs, holdMs, request.RequestId);
        }
    }

    // Called under MutationLock. Only admission sets Reserved, and removal from _launches
    // follows the entire start, including any generation withdrawal and host teardown.
    private Task? BlockingStart(LaunchRun? admission, PhoneHomeOperation? operation, Func<LaunchRun, bool>? conflicts)
    {
        var pending = _launches.Keys.Where(run => run.Reserved).ToArray();
        if (pending.Length == 0) return null;
        foreach (var run in pending)
        {
            var current = run.Launch;
            // CARD-2084: only release of another session can pass Linux custody placement.
            if (current.VerificationBinding is { } binding
                && !(operation == PhoneHomeOperation.ReleaseSlot && binding.Backend == VerificationCustodyBackends.LinuxCgroup))
                return run.Finished;
            if (conflicts is not null && !conflicts(run))
                continue;
            if (admission is null || admission.Launch.VerificationBinding is not null
                || current.SessionId == admission.Launch.SessionId
                || RunnerWorkspaceUseGate.Overlaps(current.Cwd, admission.Launch.Cwd))
                return run.Finished;
        }
        if (admission is null) return null;

        // Starting sessions already occupy a runtime seat. Read the list before the count:
        // a registration in between can only make us wait, never give away the same seat twice.
        var sessions = _runtime.List();
        var unlisted = pending.Count(run => !sessions.Any(s => s.SessionId == run.Launch.SessionId && s.Status != "Exited"));
        return _runtime.OwnedSessionCount + unlisted >= _capacity.Capacity
            ? Task.WhenAny(pending.Select(run => run.Finished)) : null;
    }

    // Input is serialized by SessionRunnerRuntime's per-session launch gate. It neither
    // creates nor releases a session/workspace owner, so it must not wait for repository IO.
    // Retention still serializes with Launch/Mirror and checks live/recent workspace owners.
    private async Task<PhoneHomeFrame> InputAsync(PhoneHomeFrame request, CancellationToken ct)
    {
        var body = request.Payload?.Deserialize<RunnerInputRequest>(PhoneHomeFraming.Json)
            ?? throw new ArgumentException("Input body is required.");
        await WriteSpillIfPresentAsync(request, ct);
        await _runtime.SendTaskInputAsync(ReadSessionId(request), body, ct);
        return Result(request, new { ok = true });
    }

    private async Task<PhoneHomeFrame> ConditionalInputAsync(PhoneHomeFrame request, CancellationToken ct)
    {
        var body = request.Payload?.Deserialize<RunnerConditionalInputRequest>(PhoneHomeFraming.Json)
            ?? throw new ArgumentException("Conditional input body is required.");
        await WriteSpillIfPresentAsync(request, ct);
        return Result(request, await _runtime.SendConditionalInputAsync(ReadSessionId(request), body, ct));
    }

    // CARD-2780: these two change one session only, and wait for as long as its host does not read.
    private async Task<PhoneHomeFrame> ClearBufferAsync(PhoneHomeFrame request, CancellationToken ct)
    {
        await _runtime.ClearLiveBufferAsync(ReadSessionId(request), ct);
        return Result(request, new { ok = true });
    }

    private async Task<PhoneHomeFrame> ResizeAsync(PhoneHomeFrame request, CancellationToken ct)
    {
        var body = request.Payload?.Deserialize<RunnerResizeRequest>(PhoneHomeFraming.Json)
            ?? throw new ArgumentException("Resize body is required.");
        await _runtime.ResizeAsync(ReadSessionId(request), body.Cols, body.Rows, ct);
        return Result(request, new { ok = true });
    }

    // Strict version 1 body (the HTTP route's parser) bound to this runner's store; a foreign store
    // is refused before the runtime is entered.
    private RunnerAbsenceRequest ReadAbsenceRequest(PhoneHomeFrame request)
    {
        var parsed = request.Payload is { ValueKind: JsonValueKind.Object } payload
            ? AbsenceEvidenceRoutes.ParseRequest(System.Text.Encoding.UTF8.GetBytes(payload.GetRawText()))
            : null;
        if (parsed is null)
            throw new PhoneHomeAdmissionException(RunnerAbsenceRefusalCodes.InvalidRequest, "Malformed absence evidence body.", 400);
        var store = _runtime.RunnerStoreId;
        if (store == Guid.Empty || parsed.RunnerStoreId != store)
            throw new PhoneHomeAdmissionException(RunnerAbsenceRefusalCodes.BindingMismatch,
                "Absence evidence names another runner store.", 409);
        return parsed;
    }

    private static PhoneHomeFrame AbsenceFrame<T>(PhoneHomeFrame request, RunnerAbsenceOutcome<T> outcome) where T : class =>
        outcome.Value is { } value
            ? Result(request, value)
            : Error(request, outcome.Refusal!.Code, outcome.Refusal.Reason, outcome.Refusal.Status);

    // CARD-1764. A missing or malformed cursor is zero: the full transcript.
    private static long ReadSince(PhoneHomeFrame request) =>
        request.Payload is { ValueKind: JsonValueKind.Object } payload
        && payload.TryGetProperty(TranscriptSince.SinceName, out var since)
        && since.ValueKind == JsonValueKind.Number
        && since.TryGetInt64(out var value)
        && value > 0
            ? value
            : 0;

    private static string? ReadStream(PhoneHomeFrame request) =>
        request.Payload is { ValueKind: JsonValueKind.Object } payload
        && payload.TryGetProperty(TranscriptSince.StreamName, out var stream)
        && stream.ValueKind == JsonValueKind.String
            ? stream.GetString()
            : null;

    private static bool ReadTranscriptPage(PhoneHomeFrame request) =>
        request.Payload is { ValueKind: JsonValueKind.Object } payload
        && payload.TryGetProperty(TranscriptPage.QueryName, out var page)
        && page.ValueKind == JsonValueKind.Number
        && page.TryGetInt32(out var value) && value == 1;

    private static bool ReadScreenOnly(PhoneHomeFrame request) =>
        request.Payload is { ValueKind: JsonValueKind.Object } payload
        && payload.TryGetProperty("screenOnly", out var flag) && flag.ValueKind == JsonValueKind.True;

    private static string? ReadIfNoneMatch(PhoneHomeFrame request)
    {
        if (request.Payload is not { ValueKind: JsonValueKind.Object } payload
            || !payload.TryGetProperty("ifNoneMatch", out var match)
            || match.ValueKind != JsonValueKind.String)
            return null;
        var text = match.GetString();
        return string.IsNullOrEmpty(text) ? null : text;
    }

    private static PhoneHomeFrame ConditionalFrame<T>(PhoneHomeFrame request, PtyRead<T> read, JsonTypeInfo<T> type)
        where T : class
    {
        if (read.NotModified)
        {
            return new PhoneHomeFrame(
                PhoneHomeFrameKind.Result, request.Epoch, request.RequestId, request.Operation,
                JsonSerializer.SerializeToElement(new PtyNotModified(true), PhoneHomeFraming.Json),
                Match: read.ETag);
        }

        var frame = Result(request, read.Body!, type);
        return string.IsNullOrEmpty(read.ETag) ? frame : frame with { Match = read.ETag };
    }

    private sealed record PtyNotModified(bool NotModified);

    private static Guid ReadSessionId(PhoneHomeFrame request)
    {
        if (request.Payload is { } payload && payload.ValueKind == JsonValueKind.Object
            && payload.TryGetProperty("sessionId", out var id))
            return id.GetGuid();
        throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.UnsupportedTarget, "sessionId is required.", 400);
    }

    /// <summary>
    /// CARD-2126. The snapshot a heartbeat may carry. A missing source is not probed.
    /// A sample without <c>At</c> or <c>Current</c> is omitted so the server stores nothing.
    /// </summary>
    internal RunnerHostStatsDto? HeartbeatHostStats()
    {
        if (_hostStats is null)
            return null;
        var sample = _hostStats.Snapshot();
        return sample.At is null || sample.Current is null ? null : sample;
    }

    private PhoneHomeFrame HostStatsResult(PhoneHomeFrame request)
    {
        if (_hostStats is null)
            return Error(request, PhoneHomeProblemTypes.UnsupportedOperation, "Host stats are not supported on this runner.", 400);
        return Result(request, _hostStats.Snapshot());
    }

    private PhoneHomeFrame HostLoadHistoryResult(PhoneHomeFrame request)
    {
        if (_hostLoad is null)
            return Error(request, PhoneHomeProblemTypes.UnsupportedOperation, "Host load history is unsupported.", 400);
        var body = request.Payload?.Deserialize<PhoneHomeHostLoadHistoryRequest>(PhoneHomeFraming.Json)
            ?? new PhoneHomeHostLoadHistoryRequest();
        try { return Result(request, _hostLoad.ReadHistory(body.After, body.Limit)); }
        catch (ArgumentException) { return Error(request, "invalid_host_load_query", "Invalid history cursor or limit.", 400); }
        catch (IOException) { return Error(request, "host_load_history_unavailable", "History is unavailable.", 503); }
    }

    private PhoneHomeFrame HostStatsSeriesResult(PhoneHomeFrame request)
    {
        if (_hostStats is null)
            return Error(request, PhoneHomeProblemTypes.UnsupportedOperation, "Host stats are not supported on this runner.", 400);
        var body = request.Payload?.Deserialize<PhoneHomeHostSeriesRequest>(PhoneHomeFraming.Json)
            ?? throw new ArgumentException("Host stats series body is required.");
        try
        {
            return Result(request, _hostStats.Series(body.Metric, body.Window));
        }
        catch (ArgumentException ex)
        {
            return Error(request, HostStatsRoutes.InvalidQueryCode, ex.Message, 400);
        }
    }

    private static PhoneHomeFrame Result(PhoneHomeFrame request, object payload) =>
        new(PhoneHomeFrameKind.Result, request.Epoch, request.RequestId, request.Operation,
            JsonSerializer.SerializeToElement(payload, PhoneHomeFraming.Json));

    private static PhoneHomeFrame Result<T>(PhoneHomeFrame request, T payload, JsonTypeInfo<T> type) =>
        new(PhoneHomeFrameKind.Result, request.Epoch, request.RequestId, request.Operation,
            JsonSerializer.SerializeToElement(payload, RunnerReadJson.Use(type)));

    private static PhoneHomeFrame AlreadyExited(PhoneHomeFrame request, RunnerSessionDto exited) =>
        new(PhoneHomeFrameKind.Error, request.Epoch, request.RequestId, request.Operation,
            JsonSerializer.SerializeToElement(exited, PhoneHomeFraming.Json),
            ErrorCode: PhoneHomeProblemTypes.SessionAlreadyExited,
            ErrorDetail: $"Session '{exited.SessionId}' already ran under this generation and exited "
                + $"(exit code {exited.ExitCode?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown"}, reason {exited.ExitReason}).",
            StatusCode: 409);

    private static PhoneHomeFrame Error(PhoneHomeFrame request, string code, string detail, int status) =>
        new(PhoneHomeFrameKind.Error, request.Epoch, request.RequestId, request.Operation,
            ErrorCode: code, ErrorDetail: detail, StatusCode: status);

    private SemaphoreSlim MutationLock => _slots.MutationLock;
}
