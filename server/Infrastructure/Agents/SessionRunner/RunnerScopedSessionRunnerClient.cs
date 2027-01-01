using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Infrastructure.Agents.SessionRunner;

/// <summary>
/// CARD-0679 D-6: the client a remote adapter holds. It resolves the runner's CURRENT connection
/// on every call, exactly as <see cref="RoutingSessionRunnerClient"/> does by session binding, so
/// an adapter created before a reconnect reaches the replacement connection afterwards. It used to
/// hold the one <see cref="PhoneHomeRunnerClient"/> Resolve returned at creation, and every later
/// call (the clean-up kill included) went to a disposed connection and failed its dispatch gate.
/// Resolve refuses while the runner has no usable connection, which is a typed
/// <c>phone_home_unavailable</c>, never a request on a dead socket.
/// </summary>
public sealed class RunnerScopedSessionRunnerClient : ISessionRunnerClient, IVerificationWorkspaceTransport
{
    public Task<WorkspaceRepositoryIdentityResult> ReadWorkspaceRepositoryIdentityAsync(WorkspaceRepositoryIdentityRequest request, CancellationToken ct) =>
        Current.ReadWorkspaceRepositoryIdentityAsync(request, ct);
    public Task<TerminalSeatObservation> ObserveTerminalSeatAsync(
        Guid sessionId, TerminalSeatObservationRequest request, CancellationToken ct) =>
        Current.ObserveTerminalSeatAsync(sessionId, request, ct);

    public Task<WorkspaceParkResult> ParkWorkspaceAsync(WorkspaceParkCommand request, CancellationToken ct) =>
        Current.ParkWorkspaceAsync(request, ct);

    public Task<TerminalSeatReleaseResult> ReleaseTerminalSeatAsync(
        Guid sessionId, TerminalSeatReleaseRequest request, CancellationToken ct) =>
        Current.ReleaseTerminalSeatAsync(sessionId, request, ct);

    private readonly ISessionRunnerDirectory _directory;

    public RunnerScopedSessionRunnerClient(ISessionRunnerDirectory directory, string runnerId)
    {
        _directory = directory;
        RunnerId = runnerId;
    }

    public string RunnerId { get; }

    private ISessionRunnerClient Current => _directory.Resolve(RunnerId);

    private IVerificationWorkspaceTransport CurrentTransport =>
        Current as IVerificationWorkspaceTransport
        ?? throw new ServiceUnavailableException(
            $"Runner '{RunnerId}' has no verification workspace transport.", PhoneHomeProblemTypes.Unavailable);

    public Task<VerificationCustodyStatus> ReadVerificationCustodyAsync(
        VerificationExecutionBinding binding, bool seal, CancellationToken ct) =>
        Current.ReadVerificationCustodyAsync(binding, seal, ct);

    public Task<VerificationCustodyStatus> RecoverDeadVerificationCustodyAsync(
        VerificationExecutionBinding binding, CancellationToken ct) =>
        Current.RecoverDeadVerificationCustodyAsync(binding, ct);

    public Task<DecisionPathInspectionResult?> InspectDecisionPathsAsync(DecisionPathInspectionRequest request, CancellationToken ct) =>
        Current.InspectDecisionPathsAsync(request, ct);

    public Task<bool> CancelLaunchGenerationAsync(Guid sessionId, DateTime generation, Guid runnerStoreId, CancellationToken ct) =>
        Current.CancelLaunchGenerationAsync(sessionId, generation, runnerStoreId, ct);

    public Task<RunnerBuildSlotAnswer?> AcquireBuildSlotAsync(BuildSlotRequest request, CancellationToken ct) =>
        Current.AcquireBuildSlotAsync(request, ct);

    public Task<bool> ReleaseBuildSlotAsync(Guid leaseId, CancellationToken ct) => Current.ReleaseBuildSlotAsync(leaseId, ct);

    public Task<RunnerHostStatsDto?> GetHostStatsAsync(CancellationToken ct) => Current.GetHostStatsAsync(ct);

    public Task<RunnerHostSeriesDto?> GetHostSeriesAsync(string metric, string window, CancellationToken ct) =>
        Current.GetHostSeriesAsync(metric, window, ct);

    public Task<HostLoadHistoryPage?> GetHostLoadHistoryAsync(string? after, int limit, CancellationToken ct) =>
        Current.GetHostLoadHistoryAsync(after, limit, ct);

    public long? ConnectionEpoch => Current.ConnectionEpoch;

    public Task<RunnerHostPollResult<RunnerHostStatsDto>> PollHostStatsAsync(CancellationToken ct) => Current.PollHostStatsAsync(ct);

    public Task<RunnerHostPollResult<HostLoadHistoryPage>> PollHostHistoryAsync(string? after, CancellationToken ct) =>
        Current.PollHostHistoryAsync(after, ct);

    public Task<RunnerCapabilitiesDto?> GetCapabilitiesAsync(CancellationToken ct) => Current.GetCapabilitiesAsync(ct);

    public Task<RunnerCapabilitiesProbe> ProbeCapabilitiesAsync(CancellationToken ct) => Current.ProbeCapabilitiesAsync(ct);

    public Task<RunnerCapabilitiesDto?> ReadLaunchCapabilitiesAsync(CancellationToken ct) =>
        Current.ReadLaunchCapabilitiesAsync(ct);
    public Task<RunnerCodexCliVersionDto?> GetCodexCliVersionAsync(RunnerCodexCliProbeRequest request, CancellationToken ct) =>
        Current.GetCodexCliVersionAsync(request, ct);

    public Task<RunnerProviderAuthDto?> GetProviderAuthAsync(string provider, CancellationToken ct) =>
        Current.GetProviderAuthAsync(provider, ct);

    public Task<string?> GetHealthAsync(CancellationToken ct) => Current.GetHealthAsync(ct);

    public Task<RunnerCapabilityMismatch?> GetTranscriptCapabilityMismatchAsync(AgentKind kind, CancellationToken ct) =>
        Current.GetTranscriptCapabilityMismatchAsync(kind, ct);

    public Task<SessionRunnerSessionDto> StartAsync(Guid sessionId, AgentLaunchSpec spec, CancellationToken ct) =>
        Current.StartAsync(sessionId, spec, ct);

    public Task<HerdrPaneInspectDto> InspectHerdrPaneAsync(string paneId, CancellationToken ct) =>
        Current.InspectHerdrPaneAsync(paneId, ct);

    public Task<HerdrPaneDisposalPreview> PreviewHerdrPaneDisposalAsync(
        HerdrPaneDisposalPreviewRequest request, CancellationToken ct) =>
        Current.PreviewHerdrPaneDisposalAsync(request, ct);

    public Task<HerdrPaneDisposalReceipt> DisposeHerdrPaneAsync(HerdrPaneDisposalRequest request, CancellationToken ct) =>
        Current.DisposeHerdrPaneAsync(request, ct);

    public Task<HerdrPaneDisposalPreview> GetHerdrPaneDisposalPreviewAsync(Guid previewId, CancellationToken ct) =>
        Current.GetHerdrPaneDisposalPreviewAsync(previewId, ct);

    public Task<HerdrPaneDisposalReceipt> GetHerdrPaneDisposalAsync(Guid operationId, CancellationToken ct) =>
        Current.GetHerdrPaneDisposalAsync(operationId, ct);

    public Task<SessionRunnerSessionDto> AttachHerdrAsync(HerdrAttachRequest request, CancellationToken ct) =>
        Current.AttachHerdrAsync(request, ct);

    public Task<HerdrPlacementCheckResult> CheckHerdrPlacementAsync(
        HerdrPlacementCheckRequest request, CancellationToken ct) =>
        Current.CheckHerdrPlacementAsync(request, ct);

    public Task<string?> GetSessionBackendCapabilityMismatchAsync(CancellationToken ct) =>
        Current.GetSessionBackendCapabilityMismatchAsync(ct);

    public Task<IReadOnlyList<SessionRunnerSessionDto>> ListAsync(CancellationToken ct) => Current.ListAsync(ct);

    public Task<SessionRunnerSessionDto> GetAsync(Guid sessionId, CancellationToken ct) => Current.GetAsync(sessionId, ct);

    public Task<SessionRunnerBufferDto> GetBufferAsync(Guid sessionId, CancellationToken ct) =>
        Current.GetBufferAsync(sessionId, ct);

    public Task<SessionRunnerSnapshotDto> GetSnapshotAsync(Guid sessionId, CancellationToken ct) =>
        Current.GetSnapshotAsync(sessionId, ct);

    public Task<SessionRunnerSnapshotDto> GetScreenSnapshotAsync(Guid sessionId, CancellationToken ct) =>
        Current.GetScreenSnapshotAsync(sessionId, ct);

    public Task<SessionRunnerTranscriptDto> GetTranscriptAsync(Guid sessionId, CancellationToken ct) =>
        Current.GetTranscriptAsync(sessionId, ct);

    public Task<SessionRunnerTranscriptDto> GetReceiptTranscriptAsync(
        Guid sessionId, long since, string? stream, CancellationToken ct) =>
        Current.GetReceiptTranscriptAsync(sessionId, since, stream, ct);

    public Task<SessionRunnerAbsencePrepareResult> PrepareAbsenceEvidenceAsync(
        Guid sessionId, DateTime acceptedStartedAt, Guid? expectedRunnerStoreId, CancellationToken ct) =>
        Current.PrepareAbsenceEvidenceAsync(sessionId, acceptedStartedAt, expectedRunnerStoreId, ct);

    public Task<SessionRunnerAbsenceEvidenceResult> CertifyAbsenceAsync(
        Guid sessionId, DateTime acceptedStartedAt, Guid? expectedRunnerStoreId, CancellationToken ct) =>
        Current.CertifyAbsenceAsync(sessionId, acceptedStartedAt, expectedRunnerStoreId, ct);

    public Task<IReadOnlyList<RunnerTaskConversation>> GetTaskTranscriptRangesAsync(
        Guid sessionId, Guid taskId, CancellationToken ct) =>
        Current.GetTaskTranscriptRangesAsync(sessionId, taskId, ct);

    public Task<RunnerTranscriptRangePage?> ReadTaskTranscriptRangeAsync(
        Guid sessionId, RunnerTranscriptRangeRequest request, CancellationToken ct) =>
        Current.ReadTaskTranscriptRangeAsync(sessionId, request, ct);

    public Task SendTaskInputAsync(Guid sessionId, RunnerInputRequest request, CancellationToken ct) =>
        Current.SendTaskInputAsync(sessionId, request, ct);

    public Task SendInputAsync(Guid sessionId, string input, CancellationToken ct) =>
        Current.SendInputAsync(sessionId, input, ct);

    public Task<RunnerConditionalInputResult> SendConditionalInputAsync(
        Guid sessionId, RunnerConditionalInputRequest request, CancellationToken ct) =>
        Current.SendConditionalInputAsync(sessionId, request, ct);

    public Task ClearLiveBufferAsync(Guid sessionId, CancellationToken ct) => Current.ClearLiveBufferAsync(sessionId, ct);

    public Task ResizeAsync(Guid sessionId, int cols, int rows, CancellationToken ct) =>
        Current.ResizeAsync(sessionId, cols, rows, ct);

    public Task<SessionRunnerSessionDto> KillAsync(Guid sessionId, CancellationToken ct) => Current.KillAsync(sessionId, ct);

    public Task<SessionRunnerSessionDto> ReleaseSlotAsync(Guid sessionId, string reason, CancellationToken ct) =>
        Current.ReleaseSlotAsync(sessionId, reason, ct);

    public Task<RunnerKillGenerationResult> KillGenerationAsync(
        Guid sessionId, DateTime expectedAcceptedStartedAt, CancellationToken ct) =>
        Current.KillGenerationAsync(sessionId, expectedAcceptedStartedAt, ct);

    public Task<RunnerKillGenerationResult> StopGenerationAsync(
        Guid sessionId, RunnerKillGenerationRequest request, CancellationToken ct) =>
        Current.StopGenerationAsync(sessionId, request, ct);

    public Task<CompactionContinuationStopResult> StopCompactionContinuationAsync(
        Guid sessionId, CompactionContinuationStopRequest request, CancellationToken ct) =>
        Current.StopCompactionContinuationAsync(sessionId, request, ct);

    public Task<CompactionTailObservation> ObserveCompactionAsync(Guid sessionId, CancellationToken ct) =>
        Current.ObserveCompactionAsync(sessionId, ct);

    public IAsyncEnumerable<SessionRunnerEvent> StreamEventsAsync(CancellationToken ct) => Current.StreamEventsAsync(ct);

    public Task<PhoneHomeVerificationCreateResponse> CreateAsync(
        PhoneHomeVerificationCreateRequest request, CancellationToken ct) =>
        CurrentTransport.CreateAsync(request, ct);

    public Task<PhoneHomeVerificationValidateResponse> ValidateAsync(
        PhoneHomeVerificationValidateRequest request, CancellationToken ct) =>
        CurrentTransport.ValidateAsync(request, ct);

    public Task<PhoneHomeVerificationInspectResponse> InspectAsync(
        PhoneHomeVerificationInspectRequest request, CancellationToken ct) =>
        CurrentTransport.InspectAsync(request, ct);

    public Task<PhoneHomeVerificationReadRestorationResponse> ReadRestorationAsync(
        PhoneHomeVerificationReadRestorationRequest request, CancellationToken ct) =>
        CurrentTransport.ReadRestorationAsync(request, ct);

    public Task<PhoneHomeVerificationRemoveResponse> RemoveAsync(
        PhoneHomeVerificationRemoveRequest request, CancellationToken ct) =>
        CurrentTransport.RemoveAsync(request, ct);
}
