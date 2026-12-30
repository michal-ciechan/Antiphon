using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// CARD-0384: harness runner-client fake with a PlacementCheck script hook, recorded check
/// calls, and a StartRefusal hook that throws <see cref="ConflictException"/> from StartAsync.
/// </summary>
internal sealed class FakeSessionRunnerClient : ISessionRunnerClient
{
    private readonly List<HerdrPlacementCheckRequest> _checkCalls = [];
    private readonly object _gate = new();

    public Func<HerdrPlacementCheckRequest, Task<HerdrPlacementCheckResult>>? PlacementCheck { get; set; }

    public Func<ConflictException>? StartRefusal { get; set; }
    public Func<CancellationToken, Task<IReadOnlyList<SessionRunnerSessionDto>>>? ListOverride { get; set; }
    public Func<Guid, CancellationToken, Task<SessionRunnerSessionDto>>? GetOverride { get; set; }
    public Func<Task<SessionRunnerSessionDto>>? ReleaseSlotOverride { get; set; }

    public IReadOnlyList<string>? ExtraFeatures { get; set; }
    public bool AdvertiseHerdr { get; set; } = true;
    public bool AdvertiseGrokRules { get; set; }
    public Guid? VerificationStoreId { get; set; }
    public string VerificationCustodyBackend { get; set; } = VerificationCustodyBackends.WindowsJob;
    public Func<Guid, GrokRulesReceipt?>? RulesReceipt { get; set; }
    /// <summary>
    /// CARD-2463: scripts a failed capabilities read, the way the HTTP client reports one (null
    /// capabilities with a classified reason). Null (the default) answers with the advertised set.
    /// </summary>
    public RunnerCapabilitiesProbe? CapabilityFailure { get; set; }

    public bool AdvertiseHerdrAttach { get; set; } = true;

    public bool AdvertiseHerdrNamedTabPlacement { get; set; } = true;

    public bool AdvertiseSessionGeneration { get; set; } = true;
    public bool AdvertiseConditionalInput { get; set; } = true;
    public bool AdvertiseCompactionStop { get; set; }
    public CompactionTailObservation? CompactionObservation { get; set; }
    public List<CompactionContinuationStopRequest> CompactionStops { get; } = [];
    public CompactionContinuationStopResult? CompactionStopResult { get; set; }

    /// <summary>
    /// CARD-0606: a stop result computed FROM the request, so an ordinary success fake echoes the
    /// attempt the coordinator actually asked about instead of inventing a fresh id. An explicitly
    /// supplied <see cref="CompactionStopResult"/> still wins, which is how a crossed-response test
    /// hands back a prior attempt's success on purpose.
    /// </summary>
    public Func<CompactionContinuationStopRequest, CompactionContinuationStopResult>? CompactionStopResultFor { get; set; }
    public int KillCalls { get; private set; }
    public Func<Guid, DateTime?, Task<RunnerKillGenerationResult>>? StopOverride { get; set; }
    public List<(Guid SessionId, DateTime Expected)> KillGenerationCalls { get; } = [];
    public List<(Guid SessionId, RunnerConditionalInputRequest Request)> ConditionalInputCalls { get; } = [];
    public RunnerConditionalInputResult? ConditionalInputResult { get; set; }

    public IReadOnlyList<HerdrPlacementCheckRequest> CheckCalls
    {
        get { lock (_gate) return _checkCalls.ToList(); }
    }

    /// <summary>CARD-0589: scripts the runner's /build-slots answer; null (the default) is an unreachable runner.</summary>
    public Func<BuildSlotRequest, RunnerBuildSlotAnswer?>? BuildSlotAcquire { get; set; }
    public Action<Guid>? BuildSlotReleased { get; set; }
    public List<Guid> ReleasedBuildSlots { get; } = [];

    public Task<RunnerBuildSlotAnswer?> AcquireBuildSlotAsync(BuildSlotRequest request, CancellationToken ct) =>
        Task.FromResult(BuildSlotAcquire?.Invoke(request));

    public Task<bool> ReleaseBuildSlotAsync(Guid leaseId, CancellationToken ct)
    {
        lock (_gate)
            ReleasedBuildSlots.Add(leaseId);
        BuildSlotReleased?.Invoke(leaseId);
        return Task.FromResult(true);
    }

    /// <summary>
    /// CARD-2463 Review f6f28f14 D-2: when set, <see cref="CapabilityFailure"/> applies only to
    /// capability probes after this many have answered (counted by <see cref="CapabilityReads"/>,
    /// from the fake's creation); the earlier probes answer normally. Direct
    /// <see cref="GetCapabilitiesAsync"/> reads are not counted and do not fail in this mode.
    /// </summary>
    public int? CapabilityFailureAfterReads { get; set; }
    private int _capabilityReads;
    public int CapabilityReads => Volatile.Read(ref _capabilityReads);

    public async Task<RunnerCapabilitiesProbe> ProbeCapabilitiesAsync(CancellationToken ct)
    {
        var read = Interlocked.Increment(ref _capabilityReads);
        if (CapabilityFailure is { } failure && (CapabilityFailureAfterReads is not int after || read > after))
            return failure;
        return RunnerCapabilitiesProbe.From(await AnswerCapabilitiesAsync(ct));
    }

    public Task<RunnerCapabilitiesDto?> GetCapabilitiesAsync(CancellationToken ct)
    {
        if (CapabilityFailure is not null && CapabilityFailureAfterReads is null)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult<RunnerCapabilitiesDto?>(null);
        }
        return AnswerCapabilitiesAsync(ct);
    }

    private Task<RunnerCapabilitiesDto?> AnswerCapabilitiesAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        IReadOnlyList<string> backends = AdvertiseHerdr
            ? [SessionBackends.PtyHost, SessionBackends.Herdr]
            : [SessionBackends.PtyHost];
        var features = new List<string>();
        if (ExtraFeatures is not null) features.AddRange(ExtraFeatures);
        if (VerificationStoreId is not null) features.Add(RunnerCapabilityFeatures.VerificationCustodyV1);
        if (AdvertiseGrokRules) features.Add(GrokRulesTransport.Capability);
        if (AdvertiseHerdr && AdvertiseHerdrAttach)
            features.Add(RunnerCapabilityFeatures.HerdrAttach);
        if (AdvertiseHerdr && AdvertiseHerdrNamedTabPlacement)
            features.Add(RunnerCapabilityFeatures.HerdrNamedTabPlacement);
        if (AdvertiseSessionGeneration)
            features.Add(RunnerCapabilityFeatures.SessionGenerationV1);
        if (AdvertiseConditionalInput)
            features.Add(RunnerCapabilityFeatures.ConditionalMaintenanceInputV1);
        if (AdvertiseCompactionStop)
            features.Add(RunnerCapabilityFeatures.CompactionContinuationStopV1);
        return Task.FromResult<RunnerCapabilitiesDto?>(new(
            "ModernConPty",
            "modern",
            "harness fake runner",
            false,
            // What SessionRunnerRuntime.SupportedTranscriptFormats advertises. The fake needs only the contract.
            [TranscriptFormats.Claude, TranscriptFormats.Grok, TranscriptFormats.Codex],
            SessionBackends: backends,
            Features: features.Count == 0 ? null : features,
            VerificationCustodyBackend: VerificationStoreId is null ? null : VerificationCustodyBackend,
            RunnerStoreId: VerificationStoreId));
    }

    public Task<string?> GetSessionBackendCapabilityMismatchAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (AdvertiseHerdr)
            return Task.FromResult<string?>(null);
        return Task.FromResult<string?>(
            "The harness fake runner does not advertise herdr.");
    }

    /// <summary>
    /// CARD-0526: when set, pane-disposal RPCs go to this client (a real runner over HTTP), so a
    /// disposal dispatched from any harness path reaches a counted recipient. Null keeps the throwing defaults.
    /// </summary>
    public ISessionRunnerClient? HerdrDisposal { get; set; }

    private ISessionRunnerClient Disposal => HerdrDisposal ?? throw new NotSupportedException("This runner cannot dispose panes.");

    public Task<HerdrPaneDisposalPreview> PreviewHerdrPaneDisposalAsync(HerdrPaneDisposalPreviewRequest request, CancellationToken ct) =>
        Disposal.PreviewHerdrPaneDisposalAsync(request, ct);

    public Task<HerdrPaneDisposalReceipt> DisposeHerdrPaneAsync(HerdrPaneDisposalRequest request, CancellationToken ct) =>
        Disposal.DisposeHerdrPaneAsync(request, ct);

    public Task<HerdrPaneDisposalPreview> GetHerdrPaneDisposalPreviewAsync(Guid previewId, CancellationToken ct) =>
        Disposal.GetHerdrPaneDisposalPreviewAsync(previewId, ct);

    public Task<HerdrPaneDisposalReceipt> GetHerdrPaneDisposalAsync(Guid operationId, CancellationToken ct) =>
        Disposal.GetHerdrPaneDisposalAsync(operationId, ct);

    public async Task<HerdrPlacementCheckResult> CheckHerdrPlacementAsync(
        HerdrPlacementCheckRequest request, CancellationToken ct)
    {
        lock (_gate)
            _checkCalls.Add(request);
        if (PlacementCheck is { } hook)
            return await hook(request);
        return new HerdrPlacementCheckResult("create");
    }

    public Task<SessionRunnerSessionDto> StartAsync(Guid sessionId, AgentLaunchSpec spec, CancellationToken ct)
    {
        if (StartRefusal is { } refuse)
            throw refuse();
        throw new NotSupportedException("Harness launches go through IAgentProtocolAdapter, not StartAsync.");
    }

    public Task<IReadOnlyList<SessionRunnerSessionDto>> ListAsync(CancellationToken ct) =>
        ListOverride?.Invoke(ct) ?? Task.FromResult<IReadOnlyList<SessionRunnerSessionDto>>([]);

    public Task<SessionRunnerSessionDto> GetAsync(Guid sessionId, CancellationToken ct) =>
        GetOverride?.Invoke(sessionId, ct) ?? Task.FromResult(new SessionRunnerSessionDto(
            sessionId, null, DateTime.UtcNow, "Exited", 0, AgentExitReason.KilledByRequest, 0, GrokRulesReceipt: RulesReceipt?.Invoke(sessionId)));

    public Task<SessionRunnerBufferDto> GetBufferAsync(Guid sessionId, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<SessionRunnerSnapshotDto> GetSnapshotAsync(Guid sessionId, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<SessionRunnerTranscriptDto> GetTranscriptAsync(Guid sessionId, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task SendInputAsync(Guid sessionId, string input, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task ClearLiveBufferAsync(Guid sessionId, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task ResizeAsync(Guid sessionId, int cols, int rows, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<CompactionTailObservation> ObserveCompactionAsync(Guid sessionId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(CompactionObservation ?? CompactionTailObservation.Unsupported());
    }

    public Task<CompactionContinuationStopResult> StopCompactionContinuationAsync(
        Guid sessionId, CompactionContinuationStopRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        CompactionStops.Add(request);
        return Task.FromResult(CompactionStopResult
            ?? CompactionStopResultFor?.Invoke(request)
            ?? new CompactionContinuationStopResult(
                sessionId, request.AttemptId, false, CompactionStopOutcomes.Unsupported, null));
    }

    public List<(Guid SessionId, string Reason)> SlotReleases { get; } = [];

    public async Task<SessionRunnerSessionDto> KillAsync(Guid sessionId, CancellationToken ct)
    {
        KillCalls++;
        if (StopOverride is not null) await StopOverride(sessionId, null);
        return new SessionRunnerSessionDto(
            sessionId, null, DateTime.UtcNow, "Exited", 0, AgentExitReason.KilledByRequest, 0);
    }

    /// <summary>
    /// The operator slot release. This does not call <see cref="KillAsync"/>: a ghost-seat
    /// witness has to tell the runner primitive apart from a raw session kill.
    /// </summary>
    public Task<SessionRunnerSessionDto> ReleaseSlotAsync(Guid sessionId, string reason, CancellationToken ct)
    {
        SlotReleases.Add((sessionId, reason));
        return ReleaseSlotOverride?.Invoke() ?? Task.FromResult(new SessionRunnerSessionDto(
            sessionId, null, DateTime.UtcNow, "Exited", 0, AgentExitReason.KilledByRequest, 0));
    }

    public Task<RunnerKillGenerationResult> KillGenerationAsync(
        Guid sessionId, DateTime expectedAcceptedStartedAt, CancellationToken ct)
    {
        KillGenerationCalls.Add((sessionId, expectedAcceptedStartedAt));
        if (StopOverride is not null) return StopOverride(sessionId, expectedAcceptedStartedAt);
        return Task.FromResult(new RunnerKillGenerationResult(
            sessionId, true, KillGenerationOutcomes.Killed, expectedAcceptedStartedAt));
    }

    public Task<RunnerConditionalInputResult> SendConditionalInputAsync(
        Guid sessionId, RunnerConditionalInputRequest request, CancellationToken ct)
    {
        if (!AdvertiseConditionalInput)
            return Task.FromResult(new RunnerConditionalInputResult(
                sessionId, ConditionalInputOutcomes.Unsupported, null, null));
        ConditionalInputCalls.Add((sessionId, request));
        return Task.FromResult(ConditionalInputResult
            ?? new RunnerConditionalInputResult(
                sessionId, ConditionalInputOutcomes.Written, request.ExpectedAcceptedStartedAt, request.ExpectedLastSequence));
    }

    public Func<VerificationExecutionBinding, bool, CancellationToken, Task<VerificationCustodyStatus>>? VerificationCustody { get; set; }

    public Task<VerificationCustodyStatus> ReadVerificationCustodyAsync(
        VerificationExecutionBinding binding, bool seal, CancellationToken ct) =>
        VerificationCustody?.Invoke(binding, seal, ct)
        ?? Task.FromResult(new VerificationCustodyStatus(binding, VerificationCustodyState.UnsupportedBackend,
            "verification_custody_unsupported_backend"));

    public IAsyncEnumerable<SessionRunnerEvent> StreamEventsAsync(CancellationToken ct) =>
        EmptyEvents(ct);

    private static async IAsyncEnumerable<SessionRunnerEvent> EmptyEvents(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask;
        yield break;
    }

    public Task<IReadOnlyList<RunnerTaskConversation>> GetTaskTranscriptRangesAsync(Guid sessionId, Guid taskId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<RunnerTaskConversation>>([]);

    public Task<RunnerTranscriptRangePage?> ReadTaskTranscriptRangeAsync(Guid sessionId, RunnerTranscriptRangeRequest request, CancellationToken ct) =>
        Task.FromResult<RunnerTranscriptRangePage?>(null);
}
