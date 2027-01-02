using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Interfaces;

public interface ISessionRunnerClient : IRunnerHostPollClient, IRunnerTaskTranscriptReader
{
    Task<DecisionPathInspectionResult?> InspectDecisionPathsAsync(DecisionPathInspectionRequest request, CancellationToken ct) =>
        Task.FromResult<DecisionPathInspectionResult?>(null);
    Task<WorkspaceRepositoryIdentityResult> ReadWorkspaceRepositoryIdentityAsync(WorkspaceRepositoryIdentityRequest request, CancellationToken ct) =>
        Task.FromResult(new WorkspaceRepositoryIdentityResult(WorkspaceRepositoryIdentityOutcome.Held, "identity_unsupported"));
    Task<WorkspaceParkResult> ParkWorkspaceAsync(WorkspaceParkCommand request, CancellationToken ct) =>
        Task.FromResult(new WorkspaceParkResult(WorkspaceParkOutcome.Held, "park_unsupported"));
    Task<TerminalSeatObservation> ObserveTerminalSeatAsync(
        Guid sessionId, TerminalSeatObservationRequest request, CancellationToken ct) =>
        throw new NotSupportedException("Terminal seat observation is unsupported.");

    Task<TerminalSeatReleaseResult> ReleaseTerminalSeatAsync(
        Guid sessionId, TerminalSeatReleaseRequest request, CancellationToken ct) =>
        Task.FromResult(new TerminalSeatReleaseResult(sessionId, request.ActionId,
            TerminalSeatReleaseOutcome.Unsupported, null));

    Task<VerificationCustodyStatus> ReadVerificationCustodyAsync(VerificationExecutionBinding binding, bool seal, CancellationToken ct)
        => Task.FromResult(new VerificationCustodyStatus(binding, VerificationCustodyState.UnsupportedBackend,
            "verification_custody_unsupported_backend"));

    Task<VerificationCustodyStatus> RecoverDeadVerificationCustodyAsync(VerificationExecutionBinding binding, CancellationToken ct)
        => Task.FromResult(new VerificationCustodyStatus(binding, VerificationCustodyState.UnsupportedBackend,
            PhoneHomeProblemTypes.UnsupportedOperation));

    /// <summary>
    /// What the runner's pty-hosts are actually served by — the evidence <c>PtyDeliveryProfile</c>
    /// needs before it will use the raised (paste-path) delivery ceilings.
    ///
    /// <para>Default implementation returns null, meaning "this client cannot say". Callers MUST
    /// treat null as no evidence either way and never as proof of the modern backend: the in-proc
    /// and fake clients used by tests all land here.</para>
    /// </summary>
    Task<RunnerCapabilitiesDto?> GetCapabilitiesAsync(CancellationToken ct) =>
        Task.FromResult<RunnerCapabilitiesDto?>(null);

    /// <summary>
    /// CARD-1424 D-7: <see cref="GetCapabilitiesAsync"/> plus why it failed. The default reports
    /// <see cref="RunnerCapabilitiesProbe.NoAnswer"/> (ambiguous) on null. Caller cancellation propagates.
    /// </summary>
    async Task<RunnerCapabilitiesProbe> ProbeCapabilitiesAsync(CancellationToken ct) =>
        RunnerCapabilitiesProbe.From(await GetCapabilitiesAsync(ct));

    /// <summary>
    /// CARD-2445: the capability read a launch gate uses. A classified non-definite refusal that
    /// is not <see cref="RunnerCapabilitiesProbe.NoAnswer"/> defers the launch. A null answer
    /// with no classified failure stays no evidence for the caller's feature check. Production
    /// clients retry inside the probe deadline and keep a cached snapshot.
    /// </summary>
    async Task<RunnerCapabilitiesDto?> ReadLaunchCapabilitiesAsync(CancellationToken ct)
    {
        var probe = await ProbeCapabilitiesAsync(ct);
        if (probe.Capabilities is null
            && !probe.Definite
            && probe.FailureReason != RunnerCapabilitiesProbe.NoAnswer)
            throw new RunnerLaunchDeferredException("capabilities", probe.FailureReason ?? "transport");
        return probe.Capabilities;
    }

    /// <summary>Old clients have no descriptor-specific CLI evidence. Caller cancellation propagates.</summary>
    Task<RunnerCodexCliVersionDto?> GetCodexCliVersionAsync(RunnerCodexCliProbeRequest request, CancellationToken ct) =>
        Task.FromResult<RunnerCodexCliVersionDto?>(null);

    Task<RunnerProviderAuthDto?> GetProviderAuthAsync(string provider, CancellationToken ct) =>
        Task.FromResult<RunnerProviderAuthDto?>(null);

    Task<RunnerHostStatsDto?> GetHostStatsAsync(CancellationToken ct) =>
        Task.FromResult<RunnerHostStatsDto?>(null);

    Task<RunnerHostSeriesDto?> GetHostSeriesAsync(string metric, string window, CancellationToken ct) =>
        Task.FromResult<RunnerHostSeriesDto?>(null);

    Task<HostLoadHistoryPage?> GetHostLoadHistoryAsync(string? after, int limit, CancellationToken ct) =>
        Task.FromResult<HostLoadHistoryPage?>(null);

    Task<RunnerHostPollResult<RunnerHostStatsDto>> IRunnerHostPollClient.PollHostStatsAsync(CancellationToken ct) =>
        ReadLegacyPollAsync(GetHostStatsAsync, ct);

    Task<RunnerHostPollResult<HostLoadHistoryPage>> IRunnerHostPollClient.PollHostHistoryAsync(
        string? after, CancellationToken ct) =>
        ReadLegacyPollAsync(token => GetHostLoadHistoryAsync(after, 120, token), ct);

    private static async Task<RunnerHostPollResult<T>> ReadLegacyPollAsync<T>(
        Func<CancellationToken, Task<T?>> read, CancellationToken ct) where T : class
    {
        try { return new(RunnerHostPollStatus.Received, await read(ct)); }
        catch (HostStatsUnsupportedException) { return new(RunnerHostPollStatus.Unsupported); }
    }

    /// <summary>
    /// Body of the runner's <c>GET /health</c> (CARD-0179). Null means this client cannot say —
    /// the diagnostics bundle records that in errors.txt rather than failing the zip.
    /// </summary>
    Task<string?> GetHealthAsync(CancellationToken ct) =>
        Task.FromResult<string?>(null);

    /// <summary>
    /// Positive-evidence-only transcript compatibility verdict (CARD-0112). Null means either the
    /// runner cannot answer or it explicitly supports the requested format; neither absence nor a
    /// failed probe is evidence that a launch is unsafe.
    /// </summary>
    Task<RunnerCapabilityMismatch?> GetTranscriptCapabilityMismatchAsync(AgentKind kind, CancellationToken ct) =>
        Task.FromResult<RunnerCapabilityMismatch?>(null);

    Task<SessionRunnerSessionDto> StartAsync(Guid sessionId, AgentLaunchSpec spec, CancellationToken ct);

    /// <summary>
    /// CARD-0213: read-only herdr pane snapshot. Default throws so existing fakes compile;
    /// production <c>SessionRunnerHttpClient</c> and the in-proc test client implement it.
    /// </summary>
    Task<HerdrPaneInspectDto> InspectHerdrPaneAsync(string paneId, CancellationToken ct) =>
        throw new NotSupportedException("This session-runner client cannot inspect herdr panes.");

    Task<HerdrPaneDisposalPreview> PreviewHerdrPaneDisposalAsync(
        HerdrPaneDisposalPreviewRequest request, CancellationToken ct) =>
        throw new NotSupportedException("This runner cannot preview pane disposal.");

    Task<HerdrPaneDisposalReceipt> DisposeHerdrPaneAsync(
        HerdrPaneDisposalRequest request, CancellationToken ct) =>
        throw new NotSupportedException("This runner cannot dispose panes.");

    Task<HerdrPaneDisposalPreview> GetHerdrPaneDisposalPreviewAsync(Guid previewId, CancellationToken ct) =>
        throw new NotSupportedException("This runner cannot retrieve disposal previews.");

    Task<HerdrPaneDisposalReceipt> GetHerdrPaneDisposalAsync(Guid operationId, CancellationToken ct) =>
        throw new NotSupportedException("This runner cannot read disposal receipts.");

    /// <summary>CARD-0213: bind a standing session to an operator pane. Default throws.</summary>
    Task<SessionRunnerSessionDto> AttachHerdrAsync(HerdrAttachRequest request, CancellationToken ct) =>
        throw new NotSupportedException("This session-runner client cannot attach herdr panes.");

    /// <summary>
    /// CARD-0384: read-only named-tab placement check. No default: answering <c>create</c> claims the
    /// pane is absent. Production posts <c>POST /herdr/placement/check</c>.
    /// </summary>
    Task<HerdrPlacementCheckResult> CheckHerdrPlacementAsync(
        HerdrPlacementCheckRequest request, CancellationToken ct);

    /// <summary>
    /// Null when this runner can host herdr. A message means refuse (old runner / no herdr).
    /// Default null so in-proc fakes do not block attach unless they override.
    /// </summary>
    Task<string?> GetSessionBackendCapabilityMismatchAsync(CancellationToken ct) =>
        Task.FromResult<string?>(null);

    /// <summary>Read-only page evidence supplied by the routing client. Never initiates a list.</summary>
    DesktopSessionObservation? ObservedSessions => null;

    Task<IReadOnlyList<SessionRunnerSessionDto>> ListAsync(CancellationToken ct);
    /// <summary>Reads runner session status and its recorded task conversation history, when available.</summary>
    Task<SessionRunnerSessionDto> GetAsync(Guid sessionId, CancellationToken ct);
    Task<SessionRunnerBufferDto> GetBufferAsync(Guid sessionId, CancellationToken ct);
    Task<SessionRunnerSnapshotDto> GetSnapshotAsync(Guid sessionId, CancellationToken ct);
    /// <summary>
    /// Rendered screen, sequence, generation and dialog from one observation. RawOutput can be
    /// empty even when the session has history. Older clients and runners return the full frame.
    /// </summary>
    Task<SessionRunnerSnapshotDto> GetScreenSnapshotAsync(Guid sessionId, CancellationToken ct) =>
        GetSnapshotAsync(sessionId, ct);

    Task<SessionRunnerTranscriptDto> GetTranscriptAsync(Guid sessionId, CancellationToken ct);

    Task<SessionRunnerTranscriptDto> GetReceiptTranscriptAsync(
        Guid sessionId, long since, string? stream, CancellationToken ct) => GetTranscriptAsync(sessionId, ct);

    /// <summary>
    /// CARD-1153 D-1: prepare absence evidence for a freshly allocated cold-dispatch id. One bounded
    /// attempt; an unsupported or failed prepare never gates the launch. Default: unsupported.
    /// </summary>
    Task<SessionRunnerAbsencePrepareResult> PrepareAbsenceEvidenceAsync(
        Guid sessionId, DateTime acceptedStartedAt, Guid? expectedRunnerStoreId, CancellationToken ct) =>
        Task.FromResult(SessionRunnerAbsencePrepareResult.Unsupported("absence_evidence_unsupported"));

    /// <summary>
    /// CARD-1153 D-2/D-4: request and validate a never-created certificate. Only a Proven result
    /// is evidence; caller cancellation propagates. Default: unsupported, never proof.
    /// </summary>
    Task<SessionRunnerAbsenceEvidenceResult> CertifyAbsenceAsync(
        Guid sessionId, DateTime acceptedStartedAt, Guid? expectedRunnerStoreId, CancellationToken ct) =>
        Task.FromResult(SessionRunnerAbsenceEvidenceResult.Unsupported("absence_evidence_unsupported"));
    Task SendInputAsync(Guid sessionId, string input, CancellationToken ct);
    Task SendTaskInputAsync(Guid sessionId, RunnerInputRequest request, CancellationToken ct) =>
        SendInputAsync(sessionId, request.Input, ct);

    /// <summary>
    /// CARD-0514: generation-and-sequence-conditional maintenance write.
    /// Default is Unsupported so untouched fakes never fall through to <see cref="SendInputAsync"/>.
    /// </summary>
    Task<RunnerConditionalInputResult> SendConditionalInputAsync(
        Guid sessionId, RunnerConditionalInputRequest request, CancellationToken ct) =>
        Task.FromResult(new RunnerConditionalInputResult(
            sessionId, ConditionalInputOutcomes.Unsupported, null, null));
    Task ClearLiveBufferAsync(Guid sessionId, CancellationToken ct);
    Task ResizeAsync(Guid sessionId, int cols, int rows, CancellationToken ct);
    Task<SessionRunnerSessionDto> KillAsync(Guid sessionId, CancellationToken ct);

    /// <summary>
    /// CARD-0653: free one runner seat. The reason is audited on the runner. Default is
    /// <see cref="KillAsync"/> so a local runner still stops the process.
    /// </summary>
    Task<SessionRunnerSessionDto> ReleaseSlotAsync(Guid sessionId, string reason, CancellationToken ct) =>
        KillAsync(sessionId, ct);

    /// <summary>
    /// CARD-0502: kill only the runner object whose accepted generation matches.
    /// No default: <see cref="KillGenerationOutcomes.Missing"/> is a finished stop, so a client that
    /// forgets the method must not compile. Production posts <c>POST /sessions/{id}/kill-generation</c>.
    /// </summary>
    Task<RunnerKillGenerationResult> KillGenerationAsync(
        Guid sessionId, DateTime expectedAcceptedStartedAt, CancellationToken ct);

    /// <summary>Desktop operator stop. Older clients retain strict generation matching.</summary>
    Task<RunnerKillGenerationResult> StopGenerationAsync(
        Guid sessionId, RunnerKillGenerationRequest request, CancellationToken ct) =>
        KillGenerationAsync(sessionId, request.ExpectedAcceptedStartedAt, ct);

    /// <summary>Acknowledges both a launch fence and absence of a live process for this generation.</summary>
    Task<bool> CancelLaunchGenerationAsync(Guid sessionId, DateTime generation, Guid runnerStoreId, CancellationToken ct) =>
        Task.FromResult(false);

    /// <summary>
    /// CARD-0079. Default is Unsupported so an untouched fake never falls through to
    /// <see cref="KillAsync"/> or <see cref="KillGenerationAsync"/>.
    /// </summary>
    Task<CompactionContinuationStopResult> StopCompactionContinuationAsync(
        Guid sessionId, CompactionContinuationStopRequest request, CancellationToken ct) =>
        Task.FromResult(new CompactionContinuationStopResult(
            sessionId, request.AttemptId, false, CompactionStopOutcomes.Unsupported, null));

    /// <summary>
    /// CARD-0079 fresh tail read. Default is Unsupported so an untouched fake cannot
    /// confirm silence. Production gets <c>GET /sessions/{id}/compaction-observation</c>.
    /// </summary>
    Task<CompactionTailObservation> ObserveCompactionAsync(Guid sessionId, CancellationToken ct) =>
        Task.FromResult(CompactionTailObservation.Unsupported());

    /// <summary>
    /// CARD-0589: ask the runner for a host build slot (<c>POST /build-slots</c>). Null when the
    /// runner cannot be asked (unreachable, or an old runner without the route); the default so
    /// untouched fakes read as unreachable and never as a grant.
    /// </summary>
    Task<RunnerBuildSlotAnswer?> AcquireBuildSlotAsync(BuildSlotRequest request, CancellationToken ct) =>
        Task.FromResult<RunnerBuildSlotAnswer?>(null);

    /// <summary>CARD-0589: <c>DELETE /build-slots/{leaseId}</c>; false when it was not released.</summary>
    Task<bool> ReleaseBuildSlotAsync(Guid leaseId, CancellationToken ct) => Task.FromResult(false);

    IAsyncEnumerable<SessionRunnerEvent> StreamEventsAsync(CancellationToken ct);
}
