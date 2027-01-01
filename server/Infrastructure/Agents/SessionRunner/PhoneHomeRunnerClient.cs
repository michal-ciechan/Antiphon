using System.Runtime.CompilerServices;
using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Infrastructure.Agents.SessionRunner;

public sealed class PhoneHomeRunnerClient : IPhoneHomeRunnerClient, IVerificationWorkspaceTransport, ICompletedCardWorkspaceClient
{
    public async Task<DecisionPathInspectionResult?> InspectDecisionPathsAsync(DecisionPathInspectionRequest request, CancellationToken ct)
    {
        if ((await GetCapabilitiesAsync(ct))?.Features?.Contains(RunnerCapabilityFeatures.DecisionPathInspectionV1,
                StringComparer.Ordinal) != true) return null;
        var frame = await _connection.RequestAsync(PhoneHomeOperation.DecisionPathInspect, request, ct);
        return frame.Kind == PhoneHomeFrameKind.Error ? null : Read<DecisionPathInspectionResult>(frame);
    }
    public async Task<CompletedCardWorkspaceInspectionResponse> InspectCompletedCardWorkspaceAsync(
        CompletedCardWorkspaceInspectRequest request, CancellationToken ct)
    {
        var validation = CompletedCardWorkspaceContract.ValidateInspect(JsonSerializer.Serialize(request, PhoneHomeFraming.Json));
        if (!validation.IsValid) return new("", "", [], validation.Reason);
        if (!await SupportsCompletedCardWorkspaceAsync(ct)) return new("", "", [], PhoneHomeProblemTypes.UnsupportedOperation);
        var frame = await _connection.RequestAsync(PhoneHomeOperation.CompletedCardWorkspaceInspect, request, ct);
        if (frame.Kind == PhoneHomeFrameKind.Error && frame.ErrorCode == PhoneHomeProblemTypes.UnsupportedOperation)
            return new("", "", [], PhoneHomeProblemTypes.UnsupportedOperation);
        return Read<CompletedCardWorkspaceInspectionResponse>(frame) ?? throw Missing("completed-card-workspace-inspect");
    }

    public async Task<CompletedCardWorkspaceRemovalResponse> RemoveCompletedCardWorkspaceAsync(
        CompletedCardWorkspaceCommand command, CancellationToken ct)
    {
        var validation = CompletedCardWorkspaceContract.Validate(JsonSerializer.Serialize(command, PhoneHomeFraming.Json));
        if (!validation.IsValid) return new(false, validation.Reason, null);
        if (!await SupportsCompletedCardWorkspaceAsync(ct)) return new(false, PhoneHomeProblemTypes.UnsupportedOperation, null);
        var frame = await _connection.RequestAsync(PhoneHomeOperation.CompletedCardWorkspaceRemove, command, ct);
        if (frame.Kind == PhoneHomeFrameKind.Error && frame.ErrorCode == PhoneHomeProblemTypes.UnsupportedOperation)
            return new(false, PhoneHomeProblemTypes.UnsupportedOperation, null);
        var result = Read<CompletedCardWorkspaceRemovalResponse>(frame) ?? throw Missing("completed-card-workspace-remove");
        if (result.Complete && result.Receipt is not { DirectoryRemoved: true, RegistrationRemoved: true })
            return new(false, "recipient_receipt_unreadable", null);
        return result;
    }

    private async Task<bool> SupportsCompletedCardWorkspaceAsync(CancellationToken ct) =>
        (await GetCapabilitiesAsync(ct))?.Features?.Contains(RunnerCapabilityFeatures.CompletedCardWorkspaceV1,
            StringComparer.Ordinal) == true;

    public async Task<WorkspaceRepositoryIdentityResult> ReadWorkspaceRepositoryIdentityAsync(WorkspaceRepositoryIdentityRequest request, CancellationToken ct)
    {
        if (request.Version != 1 || !WorkspaceRepositoryIdentityRequest.Supported(await GetCapabilitiesAsync(ct)))
            return new(WorkspaceRepositoryIdentityOutcome.Held, "identity_unsupported");
        var frame = await _connection.RequestAsync(PhoneHomeOperation.WorkspaceRepositoryIdentity, request, ct);
        if (frame.Kind == PhoneHomeFrameKind.Error)
            return new(WorkspaceRepositoryIdentityOutcome.Held, "identity_unsupported");
        return Read<WorkspaceRepositoryIdentityResult>(frame)
            ?? new(WorkspaceRepositoryIdentityOutcome.Unknown, "identity_inspection_unavailable");
    }
    public async Task<WorkspaceParkResult> ParkWorkspaceAsync(WorkspaceParkCommand request, CancellationToken ct)
    {
        if (request.Version != 1 || !WorkspaceParkCommand.Supported(await GetCapabilitiesAsync(ct)))
            return new(WorkspaceParkOutcome.Held, "park_unsupported");
        var frame = await _connection.RequestAsync(PhoneHomeOperation.WorkspacePark, request, ct);
        if (frame.Kind == PhoneHomeFrameKind.Error)
            return new(WorkspaceParkOutcome.Held, "park_unsupported");
        return Read<WorkspaceParkResult>(frame)
            ?? new(WorkspaceParkOutcome.Unknown, "park_inspection_unavailable");
    }
    public async Task<TerminalSeatObservation> ObserveTerminalSeatAsync(
        Guid sessionId, TerminalSeatObservationRequest request, CancellationToken ct)
    {
        var frame = await _connection.RequestAsync(PhoneHomeOperation.ObserveTerminalSeat,
            new PhoneHomeTerminalSeatObservationRequest(sessionId, request), ct);
        if (frame.Kind == PhoneHomeFrameKind.Error)
            throw new NotSupportedException("Terminal seat observation is unsupported.");
        return Read<TerminalSeatObservation>(frame)
            ?? throw Missing("terminal-seat-observation");
    }

    public async Task<TerminalSeatReleaseResult> ReleaseTerminalSeatAsync(
        Guid sessionId, TerminalSeatReleaseRequest request, CancellationToken ct)
    {
        if ((request.ParkVersion != 1 || request.Publication is not null)
            && !request.Supported(await GetCapabilitiesAsync(ct)))
            return new(sessionId, request.ActionId, TerminalSeatReleaseOutcome.Unsupported, null);
        var frame = await _connection.RequestAsync(PhoneHomeOperation.ReleaseTerminalSeat,
            new PhoneHomeTerminalSeatReleaseRequest(sessionId, request), ct);
        if (frame.Kind == PhoneHomeFrameKind.Error)
            return new(sessionId, request.ActionId, TerminalSeatReleaseOutcome.Unsupported, null);
        return Read<TerminalSeatReleaseResult>(frame)
            ?? new(sessionId, request.ActionId, TerminalSeatReleaseOutcome.Unresolved, null);
    }

    private readonly PhoneHomeLiveConnection _connection;
    private readonly RunnerContractMapper _mapper = new();
    private readonly Antiphon.Server.Application.Services.RemoteSpillCourier? _spills;
    private readonly Func<bool>? _isCurrent;
    private readonly TimeProvider _time;

    public PhoneHomeRunnerClient(
        PhoneHomeLiveConnection connection,
        Antiphon.Server.Application.Services.RemoteSpillCourier? spills = null, Func<bool>? isCurrent = null,
        TimeProvider? time = null)
    {
        _connection = connection;
        _time = time ?? connection.Clock;
        _spills = spills;
        _isCurrent = isCurrent;
    }

    public async Task<RunnerCapabilitiesDto?> GetCapabilitiesAsync(CancellationToken ct)
    {
        var frame = await _connection.RequestAsync(PhoneHomeOperation.Capabilities, null, ct);
        return Read<RunnerCapabilitiesDto>(frame);
    }

    /// <summary>CARD-2790: judged by what the runner reported when it connected, so the dispatch tick never waits for it.</summary>
    public Task<RunnerCapabilityMismatch?> GetTranscriptCapabilityMismatchAsync(AgentKind kind, CancellationToken ct) =>
        Task.FromResult(SessionRunnerHttpClient.TranscriptMismatch(kind, _connection.Capabilities,
            $"Runner '{_connection.RunnerId}'", "Update that runner."));

    public async Task<RunnerCodexCliVersionDto?> GetCodexCliVersionAsync(RunnerCodexCliProbeRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_isCurrent?.Invoke() == false) return null;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8), _connection.Clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        try
        {
            var frame = await _connection.RequestAsync(PhoneHomeOperation.CodexCliVersion, request, linked.Token);
            if (_isCurrent?.Invoke() == false || !_connection.SocketOpen || frame.Epoch != _connection.Epoch
                || frame.Operation != PhoneHomeOperation.CodexCliVersion || frame.Kind != PhoneHomeFrameKind.Result) return null;
            return Read<RunnerCodexCliVersionDto>(frame);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is PhoneHomeTransportException or JsonException or OperationCanceledException)
        { return null; }
    }

    public async Task<RunnerProviderAuthDto?> GetProviderAuthAsync(string provider, CancellationToken ct)
    {
        var frame = await _connection.RequestAsync(
            PhoneHomeOperation.ProviderAuth, new PhoneHomeProviderAuthRequest(provider), ct);
        return Read<RunnerProviderAuthDto>(frame);
    }

    public async Task<CodexQuotaReadResult?> ReadCodexQuotaAsync(CodexQuotaReadRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!request.IsValid || _connection.RunnerStoreId != request.RunnerStoreId || _isCurrent?.Invoke() == false
            || _connection.Capabilities?.Features?.Contains(CodexQuotaReadRequest.Feature, StringComparer.Ordinal) != true)
            return null;

        try
        {
            var frame = await _connection.RequestAsync(PhoneHomeOperation.ReadCodexQuota, request, ct);
            if (_isCurrent?.Invoke() == false || !_connection.SocketOpen || frame.Epoch != _connection.Epoch)
                return new(request, CodexQuotaReadStatus.BindingSuperseded);
            if (frame is not { Kind: PhoneHomeFrameKind.Result, Operation: PhoneHomeOperation.ReadCodexQuota })
                return null;

            var result = Read<CodexQuotaReadResult>(frame);
            return result?.Request == request ? result : new(request, CodexQuotaReadStatus.BindingSuperseded);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is PhoneHomeTransportException or JsonException)
        {
            return null;
        }
    }

    public Task<PhoneHomeRepoCommandStatus?> RunRepoCommandAsync(PhoneHomeRunRepoCommandRequest request, CancellationToken ct) =>
        RepoCommandRequestAsync(PhoneHomeOperation.RunRepoCommand, request, request.RunId, ct);

    public Task<PhoneHomeRepoCommandStatus?> RepoCommandStatusAsync(PhoneHomeRepoCommandStatusRequest request, CancellationToken ct) =>
        RepoCommandRequestAsync(PhoneHomeOperation.RepoCommandStatus, request, request.RunId, ct);

    /// <summary>GitHub #257: one repo-command request; null when the runner has not opted in, is not current, or did not answer.</summary>
    private async Task<PhoneHomeRepoCommandStatus?> RepoCommandRequestAsync(PhoneHomeOperation operation, object request, Guid runId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_isCurrent?.Invoke() == false
            || _connection.Capabilities?.Features?.Contains(RunnerCapabilityFeatures.ScheduledCommandsV1, StringComparer.Ordinal) != true)
            return null;
        try
        {
            var frame = await _connection.RequestAsync(operation, request, ct);
            if (frame is not { Kind: PhoneHomeFrameKind.Result } || frame.Operation != operation)
                return null;
            var status = Read<PhoneHomeRepoCommandStatus>(frame);
            return status?.RunId == runId ? status : null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is PhoneHomeTransportException or JsonException)
        {
            return null;
        }
    }

    /// <summary>GitHub #264: one settings push; null when the runner does not take overrides, is not current, or did not answer.</summary>
    public async Task<PhoneHomeApplySettingsResult?> ApplySettingsAsync(PhoneHomeApplySettingsRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_isCurrent?.Invoke() == false
            || _connection.Capabilities?.Features?.Contains(RunnerCapabilityFeatures.SettingOverridesV1, StringComparer.Ordinal) != true)
            return null;
        try
        {
            var frame = await _connection.RequestAsync(PhoneHomeOperation.ApplySettings, request, ct);
            if (frame is not { Kind: PhoneHomeFrameKind.Result, Operation: PhoneHomeOperation.ApplySettings })
                return null;
            var result = Read<PhoneHomeApplySettingsResult>(frame);
            return result?.Digest == request.Digest ? result : null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is PhoneHomeTransportException or JsonException)
        {
            return null;
        }
    }

    public async Task<RunnerRetireResult> RetireAsync(bool force, string reason, CancellationToken ct)
    {
        var frame = await _connection.RequestAsync(PhoneHomeOperation.Retire,
            new RunnerRetireRequest(force, reason), ct);
        return Read<RunnerRetireResult>(frame) ?? throw Missing("retire");
    }

    public async Task<RunnerHostStatsDto?> GetHostStatsAsync(CancellationToken ct)
    {
        var frame = await _connection.RequestAsync(PhoneHomeOperation.HostStats, null, ct);
        HostStatsError(frame);
        return Read<RunnerHostStatsDto>(frame);
    }

    public async Task<HostLoadHistoryPage?> GetHostLoadHistoryAsync(string? after, int limit, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_connection.Capabilities?.Features?.Contains(RunnerCapabilityFeatures.HostLoadHistoryV1, StringComparer.Ordinal) != true)
            throw new HostStatsUnsupportedException();
        var frame = await _connection.RequestAsync(PhoneHomeOperation.HostLoadHistory,
            new PhoneHomeHostLoadHistoryRequest(after, limit), ct);
        HostStatsError(frame);
        if (frame.Kind == PhoneHomeFrameKind.Error) throw new IOException("host_load_history_unavailable");
        return Read<HostLoadHistoryPage>(frame);
    }

    public async Task<RunnerHostSeriesDto?> GetHostSeriesAsync(string metric, string window, CancellationToken ct)
    {
        var frame = await _connection.RequestAsync(PhoneHomeOperation.HostStatsSeries,
            new PhoneHomeHostSeriesRequest(metric, window), ct);
        HostStatsError(frame);
        return Read<RunnerHostSeriesDto>(frame);
    }

    public long? ConnectionEpoch => _connection.Epoch;

    public Task<RunnerHostPollResult<RunnerHostStatsDto>> PollHostStatsAsync(CancellationToken ct) =>
        ReadHostPollAsync<RunnerHostStatsDto>(PhoneHomeOperation.HostStats, null, ct);

    public Task<RunnerHostPollResult<HostLoadHistoryPage>> PollHostHistoryAsync(string? after, CancellationToken ct) =>
        _connection.Capabilities?.Features?.Contains(RunnerCapabilityFeatures.HostLoadHistoryV1, StringComparer.Ordinal) == true
            ? ReadHostPollAsync<HostLoadHistoryPage>(PhoneHomeOperation.HostLoadHistory,
                new PhoneHomeHostLoadHistoryRequest(after, 120), ct)
            : Task.FromResult(new RunnerHostPollResult<HostLoadHistoryPage>(RunnerHostPollStatus.Unsupported));

    private async Task<RunnerHostPollResult<T>> ReadHostPollAsync<T>(
        PhoneHomeOperation operation, object? payload, CancellationToken ct) where T : class
    {
        PhoneHomeFrame frame;
        try
        {
            frame = await _connection.RequestAsync(operation, payload, ct);
        }
        catch (PhoneHomeTransportException ex) when (ex.Code is PhoneHomeProblemTypes.ConnectionClosedBeforeSend
            or PhoneHomeProblemTypes.ConnectionClosedInFlight or PhoneHomeProblemTypes.RequestTimeout)
        {
            return new(ex.Code == PhoneHomeProblemTypes.RequestTimeout
                ? RunnerHostPollStatus.TimedOut : RunnerHostPollStatus.Offline);
        }

        if (frame.Kind == PhoneHomeFrameKind.Error)
        {
            if (frame.ErrorCode == PhoneHomeProblemTypes.UnsupportedOperation)
                return new(RunnerHostPollStatus.Unsupported);
            if (frame.StatusCode == 503)
                return new(RunnerHostPollStatus.Offline);
        }
        return new(RunnerHostPollStatus.Received, Read<T>(frame));
    }

    private static void HostStatsError(PhoneHomeFrame frame)
    {
        if (frame.Kind == PhoneHomeFrameKind.Error && frame.ErrorCode == PhoneHomeProblemTypes.UnsupportedOperation)
            throw new HostStatsUnsupportedException();
    }

    public async Task<string?> GetHealthAsync(CancellationToken ct)
    {
        var frame = await _connection.RequestAsync(PhoneHomeOperation.Health, null, ct);
        if (frame.Kind == PhoneHomeFrameKind.Error)
            return null;
        return frame.Payload?.GetRawText();
    }

    public async Task<IReadOnlyList<SessionRunnerSessionDto>> ListAsync(CancellationToken ct)
    {
        var frame = await _connection.RequestAsync(PhoneHomeOperation.List, null, ct);
        var dtos = Read<IReadOnlyList<RunnerSessionDto>>(frame) ?? throw Missing("list");
        _connection.NoteListed(dtos);
        return dtos.Select(_mapper.Map).ToArray();
    }

    public async Task<SessionRunnerSessionDto> GetAsync(Guid sessionId, CancellationToken ct)
    {
        var frame = await _connection.RequestAsync(PhoneHomeOperation.Get, new { sessionId }, ct);
        return _mapper.Map(Read<RunnerSessionDto>(frame) ?? throw Missing("get"));
    }

    public async Task<SessionRunnerSessionDto> StartAsync(Guid sessionId, AgentLaunchSpec spec, CancellationToken ct)
    {
        var request = _mapper.ToLaunchRequest(sessionId, spec);
        var constrained = RunnerPlatformWire.IsSpecific(spec.RequiredPlatform);
        var operation = constrained ? PhoneHomeOperation.LaunchPlatformConstrained : PhoneHomeOperation.Launch;
        var sent = _connection.BeginInventoryRead();
        var frame = await _connection.RequestAsync(operation, request, ct);
        if (constrained && frame.Kind == PhoneHomeFrameKind.Error
            && frame.ErrorCode is PhoneHomeProblemTypes.UnsupportedOperation)
        {
            throw new ConflictException(
                "The session runner does not enforce platform requirements.",
                Antiphon.Server.Application.Services.RunnerPlatformProblems.EnforcementUnsupported);
        }
        // CARD-0679 R5 repair: this generation already ran and exited on the runner (a re-sent
        // Launch whose first send landed). Typed, with the exit the runner recorded.
        if (frame is { Kind: PhoneHomeFrameKind.Error, ErrorCode: PhoneHomeProblemTypes.SessionAlreadyExited }
            && frame.Payload?.Deserialize<RunnerSessionDto>(PhoneHomeFraming.Json) is { } exited)
        {
            throw new RemoteLaunchAlreadyExitedException(
                _connection.RunnerId, sessionId, exited.ExitCode,
                RunnerContractMapper.MapExitReason(exited.ExitReason), exited.ExitReason, exited.ExitSignal, exited.ExitStopIntent);
        }

        var started = _mapper.Map(Read<RunnerSessionDto>(frame) ?? throw Missing("launch"));
        if (spec.AcceptedStartedAt is { } expected
            && !SessionGeneration.Equal(expected, started.AcceptedStartedAt))
        {
            throw new ConflictException(
                "The session runner did not echo the accepted launch generation.",
                SessionGeneration.NotEchoed);
        }

        // CARD-0679 D-10: the ack is the runner vouching for the session; the next List need not.
        // Unless the pump already saw this generation exit: the runner can write the exit event
        // before this continuation runs, and the ack must not make a dead session live again.
        if (started.Status is "Running" or "Starting")
            _connection.NoteSessionLive(sessionId, started.AcceptedStartedAt ?? spec.AcceptedStartedAt, sent);
        return started;
    }

    public Task<SessionRunnerBufferDto> GetBufferAsync(Guid sessionId, CancellationToken ct) =>
        ReadConditionalAsync(sessionId, PhoneHomeOperation.Buffer, _connection.PtyReads.Buffer, payload =>
        {
            var dto = RunnerReadJson.ReadElement(payload, RunnerReadJson.PhoneBuffer) ?? throw Missing("buffer");
            return new SessionRunnerBufferDto(dto.SessionId, dto.Buffer, dto.LastSequence);
        }, "buffer", ct);

    public Task<SessionRunnerSnapshotDto> GetSnapshotAsync(Guid sessionId, CancellationToken ct) =>
        ReadSnapshotAsync(sessionId, ct, screenOnly: false);

    public Task<SessionRunnerSnapshotDto> GetScreenSnapshotAsync(Guid sessionId, CancellationToken ct) =>
        ReadSnapshotAsync(sessionId, ct, screenOnly: _connection.Capabilities?.Features?.Contains(
            RunnerCapabilityFeatures.ScreenOnlySnapshotV1, StringComparer.Ordinal) == true);

    private Task<SessionRunnerSnapshotDto> ReadSnapshotAsync(Guid sessionId, CancellationToken ct, bool screenOnly) =>
        ReadConditionalAsync(sessionId, PhoneHomeOperation.Snapshot,
            screenOnly ? _connection.PtyReads.Screen : _connection.PtyReads.Snapshot, payload =>
        {
            var dto = RunnerReadJson.ReadElement(payload, RunnerReadJson.PhoneSnapshot) ?? throw Missing("snapshot");
            return new SessionRunnerSnapshotDto(dto.SessionId, dto.RawOutput, dto.RenderedScreen, dto.LastSequence,
                dto.StartedAt, dto.AcceptedStartedAt, dto.Dialog);
        }, "snapshot", ct, screenOnly);

    private async Task<T> ReadConditionalAsync<T>(
        Guid sessionId,
        PhoneHomeOperation operation,
        PtyReadHold<T> hold,
        Func<JsonElement?, T> read,
        string missing,
        CancellationToken ct,
        bool screenOnly = false) where T : class
    {
        var conditional = _connection.Capabilities?.Features?.Contains(
            RunnerCapabilityFeatures.PtyConditionalReadV1, StringComparer.Ordinal) == true;
        string? match = null;
        if (conditional && hold.TryGet(sessionId, out var etag, out _))
            match = etag;
        object Payload(string? ifNoneMatch) => (screenOnly, ifNoneMatch) switch
        {
            (true, null) => new { sessionId, screenOnly },
            (true, _) => new { sessionId, screenOnly, ifNoneMatch },
            (false, null) => new { sessionId },
            _ => new { sessionId, ifNoneMatch },
        };

        var frame = await _connection.RequestAsync(operation, Payload(match), ct);
        ThrowIfError(frame);
        if (PtyConditionalSignals.IsNotModified(frame.Payload))
        {
            if (match is not null
                && hold.TryGet(sessionId, out var current, out var held)
                && string.Equals(current, match, StringComparison.Ordinal)
                && (frame.Match is null || string.Equals(frame.Match, current, StringComparison.Ordinal)))
                return held;

            frame = await _connection.RequestAsync(operation, Payload(null), ct);
            ThrowIfError(frame);
            if (PtyConditionalSignals.IsNotModified(frame.Payload))
                throw new InvalidOperationException($"Phone-home repeated a conditional {missing} response with no held body.");
        }

        var body = read(frame.Payload);
        if (!string.IsNullOrEmpty(frame.Match))
            hold.Remember(sessionId, frame.Match, body);
        else
            hold.Forget(sessionId);
        return body;
    }

    // CARD-1153 D-3/D-4: the authenticated, runner/store-bound connection is the authentication;
    // the response must come back on the same, still-current connection for the same operation.
    private static readonly TimeSpan AbsenceDeadline = TimeSpan.FromSeconds(5);

    public async Task<SessionRunnerAbsencePrepareResult> PrepareAbsenceEvidenceAsync(
        Guid sessionId, DateTime acceptedStartedAt, Guid? expectedRunnerStoreId, CancellationToken ct)
    {
        var exchange = await ExchangeAbsenceAsync(PhoneHomeOperation.PrepareAbsenceEvidence,
            sessionId, acceptedStartedAt, expectedRunnerStoreId, ct);
        if (exchange.Unsupported is { } unsupported) return SessionRunnerAbsencePrepareResult.Unsupported(unsupported);
        if (exchange.Failure is { } failure || exchange.Payload is not { } payload) return new(false, exchange.Failure ?? "absence_prepare_empty");
        try
        {
            var ack = payload.Deserialize<RunnerAbsencePrepared>(PhoneHomeFraming.Json);
            return ack is not null && ack.SessionId == sessionId && ack.State == "Prepared"
                && ack.RequestNonce == exchange.Request.RequestNonce && ack.RunnerStoreId == exchange.Request.RunnerStoreId
                && SessionGeneration.Equal(ack.AcceptedStartedAt, acceptedStartedAt)
                ? new(true, "prepared")
                : new(false, "absence_prepare_ack_mismatch");
        }
        catch (JsonException) { return new(false, "absence_prepare_ack_malformed"); }
    }

    public async Task<SessionRunnerAbsenceEvidenceResult> CertifyAbsenceAsync(
        Guid sessionId, DateTime acceptedStartedAt, Guid? expectedRunnerStoreId, CancellationToken ct)
    {
        var exchange = await ExchangeAbsenceAsync(PhoneHomeOperation.CertifyAbsence,
            sessionId, acceptedStartedAt, expectedRunnerStoreId, ct);
        if (exchange.Unsupported is { } unsupported) return SessionRunnerAbsenceEvidenceResult.Unsupported(unsupported);
        if (exchange.Failure is { } failure) return SessionRunnerAbsenceEvidenceResult.Unknown(failure);
        System.Text.Json.Nodes.JsonNode? body;
        try { body = exchange.Payload is { } payload ? System.Text.Json.Nodes.JsonNode.Parse(payload.GetRawText()) : null; }
        catch (JsonException) { return SessionRunnerAbsenceEvidenceResult.Unknown("absence_certificate_malformed"); }
        return Antiphon.Server.Application.Services.RunnerAbsenceEvidenceValidator.Validate(body,
            new(sessionId, acceptedStartedAt, exchange.Request.RunnerStoreId, exchange.Request.RequestNonce),
            exchange.Authentication, exchange.SentAt, exchange.ReceivedAt, _time.GetUtcNow());
    }

    private sealed record AbsenceExchange(
        string? Unsupported, string? Failure, JsonElement? Payload,
        Antiphon.Server.Application.Services.RunnerAbsenceAuthentication Authentication,
        RunnerAbsenceRequest Request, DateTimeOffset SentAt, DateTimeOffset ReceivedAt);

    private async Task<AbsenceExchange> ExchangeAbsenceAsync(
        PhoneHomeOperation operation, Guid sessionId, DateTime acceptedStartedAt, Guid? expectedRunnerStoreId,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var missing = Antiphon.Server.Application.Services.RunnerAbsenceAuthentication.Missing;
        var store = _connection.RunnerStoreId;
        var request = new RunnerAbsenceRequest(RunnerAbsenceEvidence.Version, sessionId,
            SessionGeneration.Normalize(acceptedStartedAt), store, RunnerAbsenceEvidence.NewNonce(),
            _time.GetUtcNow().UtcDateTime);
        AbsenceExchange Unsupported(string reason) => new(reason, null, null, missing, request, default, default);
        AbsenceExchange Failed(string reason) => new(null, reason, null, missing, request, default, default);

        if (store == Guid.Empty) return Unsupported("absence_evidence_store_unknown");
        if (expectedRunnerStoreId is { } bound && bound != store) return Failed("absence_evidence_store_mismatch");
        using var deadline = new CancellationTokenSource(AbsenceDeadline, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        // F3: elapsed time, like the deadline, starts before capability discovery.
        var sentAt = _time.GetUtcNow();
        try
        {
            var capabilities = await GetCapabilitiesAsync(linked.Token);
            if (capabilities?.Features?.Contains(RunnerAbsenceEvidence.Feature) != true)
                return Unsupported("absence_evidence_capability_absent");
            if (capabilities.RunnerStoreId != store)
                return Failed("absence_evidence_store_mismatch");
            using var body = JsonDocument.Parse(RunnerAbsenceEvidence.RequestBody(request));
            var frame = await _connection.RequestAsync(operation, body.RootElement.Clone(), linked.Token);
            var receivedAt = _time.GetUtcNow();
            if (frame.Kind == PhoneHomeFrameKind.Error)
                return frame.ErrorCode == PhoneHomeProblemTypes.UnsupportedOperation
                    ? Unsupported("absence_evidence_operation_unsupported")
                    : Failed("absence_evidence_refused: " + frame.ErrorCode);
            if (frame.Kind != PhoneHomeFrameKind.Result || frame.Operation is { } op && op != operation)
                return Failed("absence_evidence_frame_mismatch");
            var current = _isCurrent?.Invoke() != false;
            return new(null, null, frame.Payload, current
                    ? Antiphon.Server.Application.Services.RunnerAbsenceAuthentication.Verified
                    : Antiphon.Server.Application.Services.RunnerAbsenceAuthentication.Mismatch,
                request, sentAt, receivedAt);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return Failed(deadline.IsCancellationRequested ? "absence_evidence_deadline" : "absence_evidence_transport: " + ex.GetType().Name);
        }
    }

    // CARD-1764. The cursor is sent only to a runner that advertises it; an unknown field could be refused.
    public Task<SessionRunnerTranscriptDto> GetTranscriptAsync(Guid sessionId, CancellationToken ct) =>
        TranscriptSinceRead.ReadAsync(sessionId, _connection.PtyReads.Transcript,
            cursorEnabled: _connection.Capabilities?.Features?.Contains(
                RunnerCapabilityFeatures.TranscriptSinceV1, StringComparer.Ordinal) == true,
            async (since, stream, token) =>
            {
                object payload = stream is null ? new { sessionId } : new { sessionId, since, stream };
                var frame = await _connection.RequestAsync(PhoneHomeOperation.Transcript, payload, token);
                ThrowIfError(frame);
                return RunnerReadJson.ReadElement(frame.Payload, RunnerReadJson.PhoneTranscript) ?? throw Missing("transcript");
            },
            _mapper.MapTranscript, ct);

    public async Task<SessionRunnerTranscriptDto> GetReceiptTranscriptAsync(
        Guid sessionId, long since, string? stream, CancellationToken ct)
    {
        try
        {
            var frame = await _connection.RequestReceiptTranscriptAsync(
                new { sessionId, since, stream, page = 1 }, ct);
            if (frame.Kind == PhoneHomeFrameKind.Error && frame.ErrorCode == PhoneHomeProblemTypes.MessageTooLarge)
                return new(sessionId, [], 0, PageRefusal: TranscriptPage.TooLarge);
            ThrowIfError(frame);
            var wire = RunnerReadJson.ReadElement(frame.Payload, RunnerReadJson.PhoneTranscript) ?? throw Missing("transcript");
            var mapped = _mapper.MapTranscript(wire);
            return TranscriptReadHold.Weigh(mapped.Entries) > TranscriptReadHold.DefaultMaxBytes
                ? new(sessionId, [], 0, PageRefusal: TranscriptPage.TooLarge)
                : TranscriptSinceRead.ReceiptPage(wire, since, stream, mapped);
        }
        catch (PhoneHomeTransportException ex) when (ex.Code is PhoneHomeProblemTypes.MessageTooLarge
            or PhoneHomeProblemTypes.ConnectionClosedInFlight)
        {
            return new(sessionId, [], 0, PageRefusal: TranscriptPage.TooLarge);
        }
    }

    public async Task<IReadOnlyList<RunnerTaskConversation>> GetTaskTranscriptRangesAsync(
        Guid sessionId, Guid taskId, CancellationToken ct)
    {
        var frame = await _connection.RequestAsync(PhoneHomeOperation.TaskTranscriptRanges, new { sessionId, taskId }, ct);
        return Read<RunnerTaskConversation[]>(frame) ?? [];
    }

    public async Task<RunnerTranscriptRangePage?> ReadTaskTranscriptRangeAsync(
        Guid sessionId, RunnerTranscriptRangeRequest request, CancellationToken ct)
    {
        var frame = await _connection.RequestAsync(PhoneHomeOperation.TaskTranscriptRange,
            new { sessionId, request.TaskId, request.Attempt, request.RangeId, request.Offset, request.Seal }, ct);
        var page = Read<RunnerTranscriptRangePage>(frame);
        return page is { NextOffset: 0, EndOffset: 0 } ? null : page;
    }

    public Task SendInputAsync(Guid sessionId, string input, CancellationToken ct) =>
        SendTaskInputAsync(sessionId, new RunnerInputRequest(input), ct);

    public async Task SendTaskInputAsync(Guid sessionId, RunnerInputRequest request, CancellationToken ct)
    {
        var input = request.Input;
        // CARD-0604 G-21. A body spilled for this session travels HERE, in the Input payload, and
        // the runner writes it inside the session's own cwd.
        //
        // D-3: it is cleared on the ACKNOWLEDGEMENT, never before. Removing it up front and then
        // awaiting the request meant a phone-home WebSocket that dropped mid-send destroyed the
        // only copy of the body: the runner never wrote the file, the dictionary no longer held
        // it, and the retry typed a pointer at a path that does not exist. Sending twice is
        // recoverable (the runner rewrites the same bytes at the same path); losing it is not.
        // The queue row is the source of truth. It survives a server restart, and its Id is
        // carried to the runner in the same Input frame as its own body and pointer.
        var durable = _spills is null ? null : await _spills.FindDurableAsync(sessionId, input, ct);
        if (durable is not null)
        {
            await SendInputWithSpillAsync(sessionId, input, durable.RunnerCwd, durable.Spill, ct, request.TaskLaunch);
            return;
        }
        if (_spills is not null && _spills.TryPeek(sessionId, input, out var staged))
        {
            await SendInputWithSpillAsync(sessionId, input, staged.RunnerCwd, staged.Spill, ct, request.TaskLaunch);
            // Only past the throw. Ack removes just this body, so a newer spill staged while the
            // frame was in flight survives, and a retyped pointer after a composer-evidence retry
            // still does not rewrite the file.
            _spills.Ack(sessionId, staged);
            return;
        }

        var frame = await InputWriteTrace.WriteAsync(input, () => _connection.RequestAsync(
            PhoneHomeOperation.Input, new { sessionId, input, request.TaskLaunch }, ct));
        ThrowIfError(frame);
    }

    /// <summary>
    /// CARD-0604 G-21. Input plus the body of a spilled file, written by the RUNNER inside
    /// <paramref name="runnerCwd"/>. The desktop never writes it: the session cannot see a Windows
    /// path, and a desktop write leaves a file no one reads behind a prompt pointing at nothing.
    /// </summary>
    public async Task SendInputWithSpillAsync(
        Guid sessionId, string input, string runnerCwd, PhoneHomeInputSpill spill, CancellationToken ct,
        RunnerTaskLaunch? taskLaunch = null)
    {
        var frame = await InputWriteTrace.WriteAsync(input, () => _connection.RequestAsync(
            PhoneHomeOperation.Input, new { sessionId, input, runnerCwd, spill, taskLaunch }, ct));
        ThrowIfError(frame);
    }

    /// <summary>CARD-0604 D-15: mirror an already-pushed task branch on the runner.</summary>
    public async Task<PhoneHomeWorkspaceMirrorResponse> MirrorWorkspaceAsync(
        PhoneHomeWorkspaceMirrorRequest request, CancellationToken ct)
    {
        var frame = await _connection.RequestAsync(PhoneHomeOperation.WorkspaceMirror, request, ct);
        ThrowIfError(frame);
        if (frame.Payload is null)
            throw Missing("workspace-mirror");
        var validation = PhoneHomeWorkspaceMirrorContract.ValidateResponse(frame.Payload.Value.GetRawText());
        if (!validation.IsValid)
            throw new InvalidOperationException("mirror binding refused: " + validation.Reason);
        return frame.Payload.Value.Deserialize<PhoneHomeWorkspaceMirrorResponse>(PhoneHomeFraming.Json)
            ?? throw Missing("workspace-mirror");
    }

    public async Task<PhoneHomeWorkspacePublishResponse> PublishWorkspaceAsync(
        PhoneHomeWorkspacePublishRequest request, CancellationToken ct)
    {
        var frame = await _connection.RequestAsync(PhoneHomeOperation.WorkspacePublish, request, ct);
        return Read<PhoneHomeWorkspacePublishResponse>(frame) ?? throw Missing("workspace-publish");
    }

    /// <summary>
    /// CARD-0604 D-19 (Cut B). Custody lives on the producer. The desktop asks the bound runner
    /// for it and imports the exact bytes; it never reconstructs a status from anything local.
    /// </summary>
    public Task<VerificationCustodyStatus> ReadVerificationCustodyAsync(
        VerificationExecutionBinding binding, bool seal, CancellationToken ct)
        => RequestVerificationCustodyAsync(new(binding, seal), ct);

    public Task<VerificationCustodyStatus> RecoverDeadVerificationCustodyAsync(
        VerificationExecutionBinding binding, CancellationToken ct)
    {
        // Older peers ignore unknown JSON fields. Send the recovery-only flag only to a peer
        // that advertised its meaning at registration.
        if (_connection.Capabilities?.Features?.Contains(RunnerCapabilityFeatures.VerificationDeadHostRecoveryV1,
                StringComparer.Ordinal) != true)
            return Task.FromResult(new VerificationCustodyStatus(binding, VerificationCustodyState.UnsupportedBackend,
                PhoneHomeProblemTypes.UnsupportedOperation));
        return RequestVerificationCustodyAsync(new(binding, Seal: false, DeadHostOnly: true), ct);
    }

    private async Task<VerificationCustodyStatus> RequestVerificationCustodyAsync(
        PhoneHomeReadCustodyRequest request, CancellationToken ct)
    {
        var frame = await _connection.RequestAsync(PhoneHomeOperation.ReadCustody, request, ct);
        return Read<VerificationCustodyStatus>(frame) ?? throw Missing("read-custody");
    }

    /// <summary>CARD-0604 D-19: managed verification creation on the runner, at the exact published sha.</summary>
    public async Task<PhoneHomeVerificationCreateResponse> CreateAsync(
        PhoneHomeVerificationCreateRequest request, CancellationToken ct)
    {
        var frame = await _connection.RequestAsync(PhoneHomeOperation.VerificationWorkspaceCreate, request, ct);
        return Read<PhoneHomeVerificationCreateResponse>(frame) ?? throw Missing("verification-create");
    }

    public async Task<PhoneHomeVerificationValidateResponse> ValidateAsync(
        PhoneHomeVerificationValidateRequest request, CancellationToken ct)
    {
        var frame = await _connection.RequestAsync(PhoneHomeOperation.VerificationWorkspaceValidate, request, ct);
        return Read<PhoneHomeVerificationValidateResponse>(frame) ?? throw Missing("verification-validate");
    }

    public async Task<PhoneHomeVerificationInspectResponse> InspectAsync(
        PhoneHomeVerificationInspectRequest request, CancellationToken ct)
    {
        var frame = await _connection.RequestAsync(PhoneHomeOperation.VerificationWorkspaceInspect, request, ct);
        return Read<PhoneHomeVerificationInspectResponse>(frame) ?? throw Missing("verification-inspect");
    }

    public async Task<PhoneHomeVerificationReadRestorationResponse> ReadRestorationAsync(
        PhoneHomeVerificationReadRestorationRequest request, CancellationToken ct)
    {
        var frame = await _connection.RequestAsync(PhoneHomeOperation.VerificationWorkspaceReadRestoration, request, ct);
        return Read<PhoneHomeVerificationReadRestorationResponse>(frame) ?? throw Missing("verification-restoration");
    }

    public async Task<PhoneHomeVerificationRemoveResponse> RemoveAsync(
        PhoneHomeVerificationRemoveRequest request, CancellationToken ct)
    {
        var frame = await _connection.RequestAsync(PhoneHomeOperation.VerificationWorkspaceRemove, request, ct);
        return Read<PhoneHomeVerificationRemoveResponse>(frame) ?? throw Missing("verification-remove");
    }

    /// <summary>CARD-0604 D-15: remove a mirror at retirement. Residue is reported, never forced away.</summary>
    /// <summary>CARD-0824 S1. Releases one leased workspace slot on the runner.</summary>
    public async Task<PhoneHomeWorkspaceSlotReleaseResponse> ReleaseWorkspaceSlotAsync(
        PhoneHomeWorkspaceSlotReleaseRequest request, CancellationToken ct)
    {
        var frame = await _connection.RequestAsync(PhoneHomeOperation.WorkspaceSlotRelease, request, ct);
        if (frame is { Kind: PhoneHomeFrameKind.Error, StatusCode: 409,
            ErrorDetail: WorkspaceSlotCodes.GenerationMismatch, Payload: { } payload })
        {
            try
            {
                if (payload.Deserialize<WorkspaceSlotSettlement>(PhoneHomeFraming.Json) is { } receipt && Matches(receipt))
                    return new(receipt.Outcome, receipt.SlotId, receipt.Generation);
            }
            catch (JsonException) { } // Unreadable evidence leaves the original bounded refusal in force.
        }

        var response = Read<PhoneHomeWorkspaceSlotReleaseResponse>(frame) ?? throw Missing("workspace-slot-release");
        if (response.SlotId != request.SlotId || response.Generation != request.Generation)
            throw new ConflictException(WorkspaceSlotCodes.GenerationMismatch);
        if (response is not { Outcome: "already_free", Settlement: { } prior })
            return response;
        if (!Matches(prior))
            throw new ConflictException(WorkspaceSlotCodes.GenerationMismatch);
        return response with { Outcome = prior.Outcome };

        bool Matches(WorkspaceSlotSettlement receipt) =>
            receipt.RunnerId == _connection.RunnerId && receipt.RunnerStoreId == _connection.RunnerStoreId
            && receipt.RunnerStoreId != Guid.Empty && receipt.SlotId == request.SlotId
            && receipt.Generation == request.Generation && receipt.TaskId == request.TaskId
            && receipt.Outcome is "released" or "quarantined";
    }

    public async Task<string> ReleaseTerminalAsync(TerminalSlotRelease lease, CancellationToken ct)
    {
        if (_connection.Capabilities?.Features?.Contains(RunnerCapabilityFeatures.WorkspaceSlotReleaseTerminalV1,
                StringComparer.Ordinal) != true)
            throw new ConflictException("This runner does not support terminal release.", "workspace_slot_release_unsupported");
        if (_connection.RunnerId != lease.RunnerId || _connection.RunnerStoreId != lease.RunnerStoreId)
            throw new ConflictException("The lease belongs to another runner store.", "workspace_slot_release_store_changed");
        try
        {
            if (!Current()) throw Unavailable();
            var frame = await _connection.RequestAsync(PhoneHomeOperation.WorkspaceSlotReleaseTerminal, lease, ct);
            if (!Current() || frame.Epoch != _connection.Epoch || frame.Operation != PhoneHomeOperation.WorkspaceSlotReleaseTerminal)
                throw Unavailable();
            if (frame.Kind == PhoneHomeFrameKind.Error)
            {
                if (frame.StatusCode == 503 && frame.ErrorDetail == "release_authority_unavailable")
                    throw new ServiceUnavailableException("The runner could not verify release authority.", frame.ErrorDetail);
                if (frame.StatusCode != 409) throw Unavailable();
                var reason = TerminalSlotRelease.RefusalCode(frame.ErrorDetail);
                throw new ConflictException("The runner held the workspace lease.", reason);
            }
            if (frame.Kind != PhoneHomeFrameKind.Result ||
                frame.Payload?.Deserialize<PhoneHomeWorkspaceSlotReleaseResponse>(PhoneHomeFraming.Json) is not { Settlement: { } proof } reply
                || reply.SlotId != lease.SlotId || reply.Generation != lease.Generation || reply.Outcome != proof.Outcome
                || !lease.Matches(proof))
                throw new ConflictException("The runner did not confirm the exact lease.", "workspace_slot_release_unconfirmed");
            return proof.Outcome;
        }
        catch (Exception ex) when (ex is PhoneHomeTransportException or JsonException)
        {
            throw Unavailable();
        }

        bool Current() => _connection.SocketOpen && _connection.DispatchEligible && _isCurrent?.Invoke() == true;
        static ServiceUnavailableException Unavailable() =>
            new("The runner's release outcome is unknown.", "workspace_slot_release_unavailable");
    }

    /// <summary>CARD-0824 S1. Cold-resets one named slot; a leased slot only records it as pending.</summary>
    public async Task<PhoneHomeWorkspaceSlotColdResetResponse> ColdResetWorkspaceSlotsAsync(
        PhoneHomeWorkspaceSlotColdResetRequest request, CancellationToken ct)
    {
        var frame = await _connection.RequestAsync(PhoneHomeOperation.WorkspaceSlotColdReset, request, ct);
        return Read<PhoneHomeWorkspaceSlotColdResetResponse>(frame) ?? throw Missing("workspace-slot-cold-reset");
    }

    /// <summary>CARD-1960. Releases one open quarantined slot directory (Pushed, AcceptLoss or Removed); the runner answers removed, refused or removal_failed.</summary>
    public async Task<PhoneHomeWorkspaceSlotQuarantineReleaseResponse> ReleaseWorkspaceSlotQuarantineAsync(
        PhoneHomeWorkspaceSlotQuarantineReleaseRequest request, CancellationToken ct)
    {
        var frame = await _connection.RequestAsync(PhoneHomeOperation.WorkspaceSlotQuarantineRelease, request, ct);
        return Read<PhoneHomeWorkspaceSlotQuarantineReleaseResponse>(frame) ?? throw Missing("workspace-slot-quarantine-release");
    }

    /// <summary>CARD-1677 S1. Read-only listing of the runner's worktree and retiring roots.</summary>
    public async Task<PhoneHomeWorkspaceRetentionInventoryResponse> GetWorkspaceRetentionInventoryAsync(CancellationToken ct)
    {
        var frame = await _connection.RequestAsync(PhoneHomeOperation.WorkspaceRetentionInventory, new { }, ct);
        return Read<PhoneHomeWorkspaceRetentionInventoryResponse>(frame) ?? throw Missing("workspace-retention-inventory");
    }

    /// <summary>CARD-1677 S1. One candidate mirror; the runner rechecks it and removes it only in Execute, never forced.</summary>
    public async Task<PhoneHomeWorkspaceRetainResponse> RetainWorkspaceAsync(
        PhoneHomeWorkspaceRetainRequest request, CancellationToken ct)
    {
        var frame = await _connection.RequestAsync(PhoneHomeOperation.WorkspaceRetain, request, ct);
        return Read<PhoneHomeWorkspaceRetainResponse>(frame) ?? throw Missing("workspace-retain");
    }

    /// <summary>CARD-1677 S2. One bounded temp sweep of the runner's registered families (DryRun or Execute).</summary>
    public async Task<PhoneHomeTempSweepResponse> TempSweepAsync(PhoneHomeTempSweepRequest request, CancellationToken ct)
    {
        var frame = await _connection.RequestAsync(PhoneHomeOperation.TempSweep, request, ct);
        return Read<PhoneHomeTempSweepResponse>(frame) ?? throw Missing("temp-sweep");
    }

    /// <summary>CARD-0824 S2. Deletes the runner's local refs for one delegate branch at or behind the leased SHA.</summary>
    public async Task<PhoneHomeWorkspaceBranchRefsDeleteResponse> DeleteWorkspaceBranchRefsAsync(
        PhoneHomeWorkspaceBranchRefsDeleteRequest request, CancellationToken ct)
    {
        var frame = await _connection.RequestAsync(PhoneHomeOperation.WorkspaceBranchRefsDelete, request, ct);
        return Read<PhoneHomeWorkspaceBranchRefsDeleteResponse>(frame) ?? throw Missing("workspace-branch-refs-delete");
    }

    /// <param name="beforeSend">CARD-0824 S4a round 3 Review B-2: read after the request's turn on the connection comes.</param>
    public async Task<PhoneHomeWorkspaceRemoveResponse> RemoveWorkspaceAsync(
        PhoneHomeWorkspaceRemoveRequest request, CancellationToken ct, Func<CancellationToken, ValueTask<string?>>? beforeSend = null)
    {
        var frame = await _connection.RequestAsync(PhoneHomeOperation.WorkspaceRemove, request, beforeSend, ct);
        return Read<PhoneHomeWorkspaceRemoveResponse>(frame) ?? throw Missing("workspace-remove");
    }

    public async Task<RunnerConditionalInputResult> SendConditionalInputAsync(
        Guid sessionId, RunnerConditionalInputRequest request, CancellationToken ct)
    {
        if (request.RequireClaudeDialogClear
            && (await GetCapabilitiesAsync(ct))?.Features?.Contains(ProviderDialogObservation.Capability) != true)
            return new(sessionId, ConditionalInputOutcomes.Unsupported);
        // Guarded task pointers need the same queue-owned bytes as ordinary Input.
        // Retain transient staging until the conditional write is positively acknowledged.
        var spill = _spills is null ? null : await _spills.FindDurableAsync(sessionId, request.Input, ct);
        var transient = false;
        if (spill is null && _spills is not null && _spills.TryPeek(sessionId, request.Input, out var staged))
        {
            spill = staged;
            transient = true;
        }
        var frame = await InputWriteTrace.WriteAsync(request.Input, () => _connection.RequestAsync(
            PhoneHomeOperation.ConditionalInput,
            new
            {
                sessionId,
                expectedAcceptedStartedAt = request.ExpectedAcceptedStartedAt,
                expectedLastSequence = request.ExpectedLastSequence,
                input = request.Input,
                requireClaudeDialogClear = request.RequireClaudeDialogClear,
                expectedInputRevision = request.ExpectedInputRevision,
                expectedRuntimeEpoch = request.ExpectedRuntimeEpoch,
                dialogIntent = request.DialogIntent,
                taskLaunch = request.TaskLaunch,
                runnerCwd = spill?.RunnerCwd,
                spill = spill?.Spill,
            },
            ct));
        if (frame.Kind == PhoneHomeFrameKind.Error && frame.ErrorCode == PhoneHomeProblemTypes.SpillWriteFailedBeforeInput)
            ThrowIfError(frame);
        if (frame.Kind == PhoneHomeFrameKind.Error)
            return new RunnerConditionalInputResult(sessionId, ConditionalInputOutcomes.Unknown, request.ExpectedAcceptedStartedAt, request.ExpectedLastSequence);
        var result = Read<RunnerConditionalInputResult>(frame)
            ?? new RunnerConditionalInputResult(sessionId, ConditionalInputOutcomes.Unknown, request.ExpectedAcceptedStartedAt, request.ExpectedLastSequence);
        if (transient && spill is not null && result.Outcome == ConditionalInputOutcomes.Written)
            _spills!.Ack(sessionId, spill);
        return result;
    }

    public async Task ClearLiveBufferAsync(Guid sessionId, CancellationToken ct)
    {
        ThrowIfError(await _connection.RequestAsync(PhoneHomeOperation.ClearBuffer, new { sessionId }, ct));
    }

    public async Task ResizeAsync(Guid sessionId, int cols, int rows, CancellationToken ct)
    {
        ThrowIfError(await _connection.RequestAsync(
            PhoneHomeOperation.Resize, new { sessionId, cols, rows }, ct));
    }

    public Task<SessionRunnerSessionDto> KillAsync(Guid sessionId, CancellationToken ct) =>
        ReleaseSlotAsync(sessionId, "session-stop", ct);

    public async Task<SessionRunnerSessionDto> ReleaseSlotAsync(Guid sessionId, string reason, CancellationToken ct)
    {
        var frame = await _connection.RequestAsync(
            PhoneHomeOperation.ReleaseSlot, new { sessionId, reason }, ct);
        var released = _mapper.Map(Read<RunnerSessionDto>(frame) ?? throw Missing("release-slot"));
        if (released.Status is not ("Running" or "Starting"))
            _connection.NoteSessionGone(sessionId, released.AcceptedStartedAt);
        return released;
    }

    public async Task<CompactionContinuationStopResult> StopCompactionContinuationAsync(
        Guid sessionId, CompactionContinuationStopRequest request, CancellationToken ct)
    {
        var frame = await _connection.RequestAsync(
            PhoneHomeOperation.StopCompactionContinuation,
            new
            {
                sessionId,
                attemptId = request.AttemptId,
                expectedAcceptedStartedAt = request.ExpectedAcceptedStartedAt,
                nativeBoundaryIdentity = request.NativeBoundaryIdentity,
                nativeContinuationIdentity = request.NativeContinuationIdentity,
                thresholdMinutes = request.ThresholdMinutes,
                bindingIdentity = request.BindingIdentity,
                transcriptRevision = request.TranscriptRevision,
                outputRevision = request.OutputRevision,
            },
            ct);
        if (frame.Kind == PhoneHomeFrameKind.Error)
            return new CompactionContinuationStopResult(
                sessionId, request.AttemptId, false, CompactionStopOutcomes.Unsupported, null);
        return Read<CompactionContinuationStopResult>(frame)
            ?? new CompactionContinuationStopResult(
                sessionId, request.AttemptId, false, CompactionStopOutcomes.Unsupported, null);
    }

    public async Task<CompactionTailObservation> ObserveCompactionAsync(Guid sessionId, CancellationToken ct)
    {
        var frame = await _connection.RequestAsync(PhoneHomeOperation.ObserveCompaction, new { sessionId }, ct);
        if (frame.Kind == PhoneHomeFrameKind.Error)
            return CompactionTailObservation.Unsupported();
        return Read<CompactionTailObservation>(frame) ?? CompactionTailObservation.Unsupported();
    }

    public bool KillStopsLaunch => _connection.Capabilities?.Features?.Contains(RunnerCapabilityFeatures.KillStopsLaunchV1) == true;

    public async Task<RunnerKillGenerationResult> KillGenerationAsync(
        Guid sessionId, DateTime expectedAcceptedStartedAt, CancellationToken ct)
    {
        var frame = await _connection.RequestAsync(
            PhoneHomeOperation.KillGeneration,
            new { sessionId, expectedAcceptedStartedAt },
            ct);
        var result = Read<RunnerKillGenerationResult>(frame) ?? throw Missing("kill-generation");
        // Older runners acknowledge even when their exit wait expires. Check this same
        // connection before publishing a tombstone that would suppress a later live List.
        if (result.Killed && (result.Outcome != KillGenerationOutcomes.Killed
            || (await ListAsync(ct)).Any(s => s.SessionId == sessionId && s.Status != "Exited")))
            return result with { Killed = false, Outcome = KillGenerationOutcomes.ExitUnconfirmed, ExitReason = null };

        if (result.SessionId == sessionId && (result.Killed || result.Outcome is
            KillGenerationOutcomes.AlreadyExited or KillGenerationOutcomes.Missing))
            _connection.NoteSessionGone(sessionId, expectedAcceptedStartedAt);
        return result;
    }

    public async Task<bool> CancelLaunchGenerationAsync(
        Guid sessionId, DateTime generation, Guid runnerStoreId, CancellationToken ct)
    {
        if (_connection.RunnerStoreId != runnerStoreId)
            return false;

        var frame = await _connection.RequestAsync(PhoneHomeOperation.KillGeneration,
            new { sessionId, expectedAcceptedStartedAt = generation, preventLaunch = true }, ct);
        if (Read<RunnerKillGenerationResult>(frame) is not { LaunchFenced: true } result
            || result.SessionId != sessionId)
            return false;

        if (result.Outcome != KillGenerationOutcomes.Mismatch)
            _connection.NoteSessionGone(sessionId, generation);
        return true;
    }

    public async IAsyncEnumerable<SessionRunnerEvent> StreamEventsAsync(
        [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var item in _connection.Events.ReadAllAsync(ct))
        {
            try
            {
                var frame = item.Frame;
                if (frame.EventName is null || frame.Payload is null) continue;
                var parsed = RunnerContractMapper.ParseEvent(frame.EventName, frame.Payload.Value.GetRawText());
                if (parsed is not null) yield return parsed;
            }
            finally { item.Release(); }
        }
    }

    private static T? Read<T>(PhoneHomeFrame frame)
    {
        ThrowIfError(frame);
        if (frame.Payload is null)
            return default;
        return frame.Payload.Value.Deserialize<T>(PhoneHomeFraming.Json);
    }

    private static void ThrowIfError(PhoneHomeFrame frame)
    {
        if (frame.Kind != PhoneHomeFrameKind.Error)
            return;
        var code = frame.ErrorCode ?? "phone_home_error";
        var detail = frame.ErrorDetail ?? "Phone-home command failed.";
        if (code == PhoneHomeProblemTypes.SpillWriteFailedBeforeInput)
            throw new RunnerSpillWriteException();
        if (code == HerdrProblemTypes.ResultUnknown)
            throw new IOException(detail);
        throw frame.StatusCode switch
        {
            404 => new RunnerProblemException(404, detail, code),
            409 => new ConflictException(detail, code),
            503 => new ServiceUnavailableException(detail, code),
            _ => new ConflictException(detail, code),
        };
    }

    private static InvalidOperationException Missing(string op) =>
        new($"Phone-home {op} returned an empty payload.");

    public Task<HerdrPlacementCheckResult> CheckHerdrPlacementAsync(HerdrPlacementCheckRequest request, CancellationToken ct) =>
        throw new NotSupportedException("A phone-home runner has no herdr pane to place.");

    public Task<string?> GetSessionBackendCapabilityMismatchAsync(CancellationToken ct) =>
        throw new NotSupportedException("A phone-home runner does not host herdr.");

    public Task<RunnerBuildSlotAnswer?> AcquireBuildSlotAsync(BuildSlotRequest request, CancellationToken ct) =>
        Task.FromResult<RunnerBuildSlotAnswer?>(null);

    public Task<bool> ReleaseBuildSlotAsync(Guid leaseId, CancellationToken ct) =>
        Task.FromResult(false);
}
