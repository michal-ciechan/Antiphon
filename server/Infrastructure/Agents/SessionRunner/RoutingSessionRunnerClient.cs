using System.Collections.Concurrent;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Agents;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Infrastructure.Agents.SessionRunner;

public sealed class RoutingSessionRunnerClient : ISessionRunnerClient
{
    public async Task<WorkspaceRepositoryIdentityResult> ReadWorkspaceRepositoryIdentityAsync(WorkspaceRepositoryIdentityRequest request, CancellationToken ct) =>
        await (await Route(request.SessionId, ct)).ReadWorkspaceRepositoryIdentityAsync(request, ct);
    public async Task<TerminalSeatObservation> ObserveTerminalSeatAsync(
        Guid sessionId, TerminalSeatObservationRequest request, CancellationToken ct) =>
        await (await Route(sessionId, ct)).ObserveTerminalSeatAsync(sessionId, request, ct);

    public async Task<WorkspaceParkResult> ParkWorkspaceAsync(WorkspaceParkCommand request, CancellationToken ct) =>
        await (await Route(request.SessionId, ct)).ParkWorkspaceAsync(request, ct);

    public async Task<TerminalSeatReleaseResult> ReleaseTerminalSeatAsync(
        Guid sessionId, TerminalSeatReleaseRequest request, CancellationToken ct) =>
        await (await Route(sessionId, ct)).ReleaseTerminalSeatAsync(sessionId, request, ct);

    private static readonly TimeSpan BindingTtl = TimeSpan.FromSeconds(60);
    private const int BindingCap = 4096;

    private readonly ISessionRunnerDirectory _directory;
    private readonly TimeProvider _clock;
    private readonly Action<Guid?> _dropBinding;
    private readonly ConcurrentDictionary<Guid, (SessionRunnerBinding Binding, DateTimeOffset At)> _bindings = new();

    public RoutingSessionRunnerClient(ISessionRunnerDirectory directory, TimeProvider? clock = null)
    {
        _directory = directory;
        _clock = clock ?? TimeProvider.System;
        _dropBinding = DropBinding;
        RunnerBindingInvalidation.Subscribe(_dropBinding);
    }

    public Task<RunnerCapabilitiesDto?> GetCapabilitiesAsync(CancellationToken ct) =>
        _directory.Local.GetCapabilitiesAsync(ct);

    public Task<RunnerCapabilitiesDto?> ReadLaunchCapabilitiesAsync(CancellationToken ct) =>
        _directory.Local.ReadLaunchCapabilitiesAsync(ct);

    // Descriptor probes without a session identity address this routing facade's local surface.
    // Remote admission uses the explicitly runner-scoped client returned by the directory.
    public Task<RunnerCodexCliVersionDto?> GetCodexCliVersionAsync(RunnerCodexCliProbeRequest request, CancellationToken ct) =>
        _directory.Local.GetCodexCliVersionAsync(request, ct);

    public Task<string?> GetHealthAsync(CancellationToken ct) => _directory.Local.GetHealthAsync(ct);

    // CARD-0589: the build budget belongs to the host this server builds on, i.e. the local runner.
    public Task<RunnerBuildSlotAnswer?> AcquireBuildSlotAsync(BuildSlotRequest request, CancellationToken ct) =>
        _directory.Local.AcquireBuildSlotAsync(request, ct);

    public Task<bool> ReleaseBuildSlotAsync(Guid leaseId, CancellationToken ct) =>
        _directory.Local.ReleaseBuildSlotAsync(leaseId, ct);

    public Task<IReadOnlyList<SessionRunnerSessionDto>> ListAsync(CancellationToken ct) =>
        _directory.Local.ListAsync(ct);

    public async Task<SessionRunnerSessionDto> StartAsync(Guid sessionId, AgentLaunchSpec spec, CancellationToken ct) =>
        await (await Route(sessionId, ct)).StartAsync(sessionId, spec, ct);

    public async Task<SessionRunnerSessionDto> GetAsync(Guid sessionId, CancellationToken ct) =>
        await (await Route(sessionId, ct)).GetAsync(sessionId, ct);

    public async Task<SessionRunnerBufferDto> GetBufferAsync(Guid sessionId, CancellationToken ct) =>
        await (await Route(sessionId, ct)).GetBufferAsync(sessionId, ct);

    public async Task<SessionRunnerSnapshotDto> GetSnapshotAsync(Guid sessionId, CancellationToken ct) =>
        await (await Route(sessionId, ct)).GetSnapshotAsync(sessionId, ct);

    public async Task<SessionRunnerTranscriptDto> GetTranscriptAsync(Guid sessionId, CancellationToken ct) =>
        await (await Route(sessionId, ct)).GetTranscriptAsync(sessionId, ct);

    public async Task<SessionRunnerTranscriptDto> GetReceiptTranscriptAsync(
        Guid sessionId, long since, string? stream, CancellationToken ct) =>
        await (await Route(sessionId, ct)).GetReceiptTranscriptAsync(sessionId, since, stream, ct);

    // CARD-1153: the owning runner's transport answers; a remote owner is never judged locally.
    public async Task<SessionRunnerAbsencePrepareResult> PrepareAbsenceEvidenceAsync(
        Guid sessionId, DateTime acceptedStartedAt, Guid? expectedRunnerStoreId, CancellationToken ct)
    {
        try
        {
            return await (await Route(sessionId, ct)).PrepareAbsenceEvidenceAsync(sessionId, acceptedStartedAt, expectedRunnerStoreId, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return SessionRunnerAbsencePrepareResult.Unsupported("absence_prepare_route_failed: " + ex.GetType().Name);
        }
    }

    public async Task<SessionRunnerAbsenceEvidenceResult> CertifyAbsenceAsync(
        Guid sessionId, DateTime acceptedStartedAt, Guid? expectedRunnerStoreId, CancellationToken ct)
    {
        try
        {
            return await (await Route(sessionId, ct)).CertifyAbsenceAsync(sessionId, acceptedStartedAt, expectedRunnerStoreId, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return SessionRunnerAbsenceEvidenceResult.Unknown("absence_certify_route_failed: " + ex.GetType().Name);
        }
    }

    public async Task<IReadOnlyList<RunnerTaskConversation>> GetTaskTranscriptRangesAsync(
        Guid sessionId, Guid taskId, CancellationToken ct) =>
        await (await Route(sessionId, ct)).GetTaskTranscriptRangesAsync(sessionId, taskId, ct);

    public async Task<RunnerTranscriptRangePage?> ReadTaskTranscriptRangeAsync(
        Guid sessionId, RunnerTranscriptRangeRequest request, CancellationToken ct) =>
        await (await Route(sessionId, ct)).ReadTaskTranscriptRangeAsync(sessionId, request, ct);

    public async Task SendTaskInputAsync(Guid sessionId, RunnerInputRequest request, CancellationToken ct) =>
        await (await Route(sessionId, ct)).SendTaskInputAsync(sessionId, request, ct);

    public async Task SendInputAsync(Guid sessionId, string input, CancellationToken ct) =>
        await (await Route(sessionId, ct)).SendInputAsync(sessionId, input, ct);

    public async Task<RunnerConditionalInputResult> SendConditionalInputAsync(
        Guid sessionId, RunnerConditionalInputRequest request, CancellationToken ct) =>
        await (await Route(sessionId, ct)).SendConditionalInputAsync(sessionId, request, ct);

    public async Task ClearLiveBufferAsync(Guid sessionId, CancellationToken ct) =>
        await (await Route(sessionId, ct)).ClearLiveBufferAsync(sessionId, ct);

    public async Task ResizeAsync(Guid sessionId, int cols, int rows, CancellationToken ct) =>
        await (await Route(sessionId, ct)).ResizeAsync(sessionId, cols, rows, ct);

    public async Task<SessionRunnerSessionDto> KillAsync(Guid sessionId, CancellationToken ct) =>
        await (await Route(sessionId, ct)).KillAsync(sessionId, ct);

    public async Task<SessionRunnerSessionDto> ReleaseSlotAsync(Guid sessionId, string reason, CancellationToken ct) =>
        await (await Route(sessionId, ct)).ReleaseSlotAsync(sessionId, reason, ct);

    public async Task<CompactionContinuationStopResult> StopCompactionContinuationAsync(
        Guid sessionId, CompactionContinuationStopRequest request, CancellationToken ct) =>
        await (await Route(sessionId, ct)).StopCompactionContinuationAsync(sessionId, request, ct);

    public async Task<CompactionTailObservation> ObserveCompactionAsync(Guid sessionId, CancellationToken ct) =>
        await (await Route(sessionId, ct)).ObserveCompactionAsync(sessionId, ct);

    public async Task<RunnerKillGenerationResult> KillGenerationAsync(
        Guid sessionId, DateTime expectedAcceptedStartedAt, CancellationToken ct) =>
        await (await Route(sessionId, ct)).KillGenerationAsync(sessionId, expectedAcceptedStartedAt, ct);

    public IAsyncEnumerable<SessionRunnerEvent> StreamEventsAsync(CancellationToken ct) =>
        _directory.Local.StreamEventsAsync(ct);

    private async Task<ISessionRunnerClient> Route(Guid sessionId, CancellationToken ct)
    {
        if (!TryGetFresh(sessionId, out var binding))
        {
            binding = await _directory.GetBindingAsync(sessionId, ct);
            Remember(sessionId, binding);
        }

        return binding switch
        {
            SessionRunnerBinding.Missing => throw new NotFoundException("Session", sessionId),
            SessionRunnerBinding.Local => _directory.Local,
            SessionRunnerBinding.Remote remote => _directory.Resolve(remote.Owner.RunnerId),
            _ => _directory.Local,
        };
    }

    private bool TryGetFresh(Guid sessionId, out SessionRunnerBinding binding)
    {
        if (_bindings.TryGetValue(sessionId, out var entry) && _clock.GetUtcNow() - entry.At < BindingTtl)
        {
            binding = entry.Binding;
            return true;
        }

        _bindings.TryRemove(sessionId, out _);
        binding = null!;
        return false;
    }

    private void Remember(Guid sessionId, SessionRunnerBinding binding)
    {
        if (binding is SessionRunnerBinding.Missing)
            return;

        if (!_bindings.ContainsKey(sessionId) && _bindings.Count >= BindingCap)
        {
            var now = _clock.GetUtcNow();
            foreach (var pair in _bindings)
            {
                if (now - pair.Value.At >= BindingTtl)
                    _bindings.TryRemove(pair.Key, out _);
            }

            if (_bindings.Count >= BindingCap)
                _bindings.Clear();
        }

        _bindings[sessionId] = (binding, _clock.GetUtcNow());
    }

    private void DropBinding(Guid? sessionId)
    {
        if (sessionId is null)
            _bindings.Clear();
        else
            _bindings.TryRemove(sessionId.Value, out _);
    }
}
