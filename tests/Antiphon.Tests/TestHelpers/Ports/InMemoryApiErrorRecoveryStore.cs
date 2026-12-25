using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Tests.TestHelpers.Ports;

// Single-writer adoption and retry fake. Wall repairs, holds, incidents and provider locks
// are exercised by the PostgreSQL tests.
internal sealed class InMemoryApiErrorRecoveryStore : IApiErrorRecoveryStore
{
    private readonly InMemoryUnitOfWork _unitOfWork;
    private readonly Dictionary<Guid, ApiErrorRecovery> _tracked = [];
    private readonly List<ApiErrorRecovery> _added = [];
    private InMemoryRows<ApiErrorRecovery> Recoveries => _unitOfWork.Database.RowsOf<ApiErrorRecovery>();
    private InMemoryRows<TranscriptEntry> Transcript => _unitOfWork.Database.RowsOf<TranscriptEntry>();

    public InMemoryApiErrorRecoveryStore(InMemoryUnitOfWork unitOfWork)
    {
        _unitOfWork = unitOfWork;
        unitOfWork.Participate(Flush, Discard);
    }

    private void Flush()
    {
        foreach (var row in _tracked.Values)
            Recoveries.Update(row);
        foreach (var row in _added)
            Recoveries.Insert(row);
        _added.Clear();
    }

    private void Discard()
    {
        _tracked.Clear();
        _added.Clear();
    }

    private ApiErrorRecovery Track(ApiErrorRecovery row)
    {
        _tracked.TryAdd(row.Id, row);
        return _tracked[row.Id];
    }

    public void Add(ApiErrorRecovery recovery) => _added.Add(recovery);

    public Task ReloadAsync(ApiErrorRecovery recovery, CancellationToken ct)
    {
        // In these single-writer cases only the set-based claim can change the row between reads.
        recovery.NextAttemptAt = Recoveries.Snapshot().Single(row => row.Id == recovery.Id).NextAttemptAt;
        return Task.CompletedTask;
    }

    public Task<ApiErrorRecovery?> FindAdoptedAsync(Guid sessionId, long stubSequence, CancellationToken ct) =>
        Task.FromResult(Recoveries.FirstOrDefault(row => row.AgentSessionId == sessionId && row.StubSequence == stubSequence)
            is { } row ? Track(row) : null);

    public Task<ApiErrorRecovery?> FindRecoveryAsync(Guid recoveryId, CancellationToken ct) =>
        Task.FromResult(Recoveries.FirstOrDefault(row => row.Id == recoveryId) is { } row ? Track(row) : null);

    public Task<List<ApiErrorRecovery>> LoadOlderUnresolvedAsync(Guid sessionId, long stubSequence, CancellationToken ct) =>
        Task.FromResult(Recoveries.Snapshot().Where(row => row.AgentSessionId == sessionId
            && row.StubSequence < stubSequence && row.ResolvedAt == null).Select(Track).ToList());

    public Task<List<Guid>> LoadDueIdsAsync(DateTime now, CancellationToken ct) =>
        Task.FromResult(Recoveries.Snapshot().Where(row => row.ResolvedAt == null && row.NextAttemptAt <= now)
            .Select(row => row.Id).ToList());

    public Task<List<ApiErrorStubRow>> LoadRecentStubsAsync(DateTime cutoff, CancellationToken ct) =>
        Task.FromResult(Transcript.Snapshot().Where(row => row.IsApiError == true
                && row.Kind == TranscriptKinds.TurnEnd && row.CreatedAt >= cutoff)
            .OrderBy(row => row.AgentSessionId).ThenBy(row => row.Sequence)
            .Select(row => new ApiErrorStubRow(row.AgentSessionId, row.Sequence, row.Uuid, row.ApiErrorClass,
                row.ApiErrorStatus, row.Text, row.Timestamp, row.CreatedAt)).ToList());

    public Task<Dictionary<(Guid SessionId, string Uuid), string?>> LoadSiblingsAsync(
        IReadOnlyCollection<(Guid SessionId, string? Uuid)> stubs, CancellationToken ct) =>
        Task.FromResult(Transcript.Snapshot().Where(row => row.IsApiError == true
                && row.Kind == TranscriptKinds.AssistantText && !string.IsNullOrWhiteSpace(row.Uuid)
                && stubs.Contains((row.AgentSessionId, row.Uuid)))
            .GroupBy(row => (row.AgentSessionId, row.Uuid!))
            .ToDictionary(group => group.Key, group => group.OrderBy(row => row.Sequence).First().Text));

    public Task<(string? Text, DateTime? Timestamp, DateTime? CreatedAt, string? TimeZoneId)> LoadTurnEndAsync(
        Guid sessionId, long stubSequence, CancellationToken ct)
    {
        var row = Transcript.FirstOrDefault(t => t.AgentSessionId == sessionId && t.Sequence == stubSequence
            && t.Kind == TranscriptKinds.TurnEnd);
        return Task.FromResult((row?.Text, row?.Timestamp, row?.CreatedAt, row?.ApiErrorTimeZoneId));
    }

    public Task<(string? Text, DateTime? Timestamp, string? TimeZoneId)> LoadSiblingAsync(
        Guid sessionId, string? stubUuid, CancellationToken ct)
    {
        var row = Transcript.Snapshot().Where(t => !string.IsNullOrWhiteSpace(stubUuid)
                && t.AgentSessionId == sessionId && t.Uuid == stubUuid && t.Kind == TranscriptKinds.AssistantText
                && t.IsApiError == true).OrderBy(t => t.Sequence).FirstOrDefault();
        return Task.FromResult((row?.Text, row?.Timestamp, row?.ApiErrorTimeZoneId));
    }

    public Task<AgentSession?> LoadSessionAsync(Guid sessionId, CancellationToken ct) =>
        Task.FromResult(_unitOfWork.Database.RowsOf<AgentSession>().FirstOrDefault(row => row.Id == sessionId));

    public Task<TranscriptEntry?> LoadStubAsync(Guid sessionId, long stubSequence, CancellationToken ct) =>
        Task.FromResult(Transcript.FirstOrDefault(row => row.AgentSessionId == sessionId && row.Sequence == stubSequence));

    public Task<bool> HasNewerStubAsync(Guid sessionId, long stubSequence, CancellationToken ct) =>
        Task.FromResult(Transcript.Any(row => row.AgentSessionId == sessionId && row.Sequence > stubSequence
            && row.Kind == TranscriptKinds.TurnEnd && row.IsApiError == true));

    public Task<Guid?> FindOpenTaskIdAsync(Guid sessionId, CancellationToken ct) =>
        Task.FromResult(_unitOfWork.Database.RowsOf<AgentTask>().Snapshot().Where(row => row.AgentSessionId == sessionId
                && row.Status is AgentTaskStatus.Dispatched or AgentTaskStatus.Working)
            .Select(row => (Guid?)row.Id).FirstOrDefault());

    public Task<IReadOnlyList<ApiErrorParkRow>> LoadParkRowsAsync(Guid sessionId, CancellationToken ct)
    {
        var session = Transcript.Snapshot().Where(row => row.AgentSessionId == sessionId
            && row.Kind == TranscriptKinds.TurnEnd).ToList();
        var floor = Math.Max(
            session.Where(row => row.IsApiError != true).Select(row => row.Sequence).DefaultIfEmpty().Max(),
            Recoveries.Snapshot().Where(row => row.AgentSessionId == sessionId
                    && row.ResolvedReason == ApiErrorRecoveryReasons.TransientParked)
                .Select(row => row.StubSequence).DefaultIfEmpty().Max());
        return Task.FromResult<IReadOnlyList<ApiErrorParkRow>>(Recoveries.Snapshot()
            .Where(row => row.AgentSessionId == sessionId && row.StubSequence > floor)
            .OrderBy(row => row.StubSequence)
            .Select(row => new ApiErrorParkRow(row.StubSequence, row.Classification, row.DetectedAt, row.AttemptCount, row.LastEnqueuedAt)).ToList());
    }

    public async Task<bool> HasOpenTaskAsync(Guid sessionId, CancellationToken ct) =>
        await FindOpenTaskIdAsync(sessionId, ct) is not null;

    public Task<bool> IsQuotaBlockedAsync(Guid taskId, CancellationToken ct) =>
        Task.FromResult(_unitOfWork.Database.RowsOf<AgentTask>().Any(row => row.Id == taskId
            && row.Status == AgentTaskStatus.Blocked && row.FailureCode == AgentTaskFailureCode.SubscriptionQuotaExceeded));

    public bool IsUniqueAdoptionConflict(Exception exception) => false;

    public Task<bool> HasAdoptionIncidentAsync(Guid sessionId, CancellationToken ct) => Task.FromResult(false);
    public Task<Guid?> FindAgentIdAsync(Guid sessionId, CancellationToken ct) => Task.FromResult<Guid?>(null);
    public Task<ApiErrorRecovery> ReadAdoptedAsync(Guid sessionId, long stubSequence, CancellationToken ct) => throw new NotSupportedException();
    public Task<int> CountWallDeathsAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
    public Task<ApiErrorWallTask?> FindWallTaskAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
    public Task<bool> IsHoldClearedAsync(Guid holdId, CancellationToken ct) => throw new NotSupportedException();
    public Task<long> LoadLatestStubSequenceAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
    public Task<ModelAvailabilityHold?> FindHoldAsync(Guid holdId, CancellationToken ct) => throw new NotSupportedException();
    public Task<AgentKind?> LoadSessionKindAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
    public Task<List<Guid>> LoadRulesMessageIdsAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
    public Task<List<ApiErrorLaterEntry>> LoadLaterTranscriptAsync(Guid sessionId, long stubSequence, CancellationToken ct) => throw new NotSupportedException();
    public Task<AgentTaskStatus?> LoadLatestTaskStatusAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
    public Task<ApiErrorAgentModel?> FindAgentModelAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
    public Task<AgentModelLevel?> LoadLatestTaskModelLevelAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
    public Task<bool> HasDeadTimeIncidentAsync(Guid sessionId, string reason, CancellationToken ct) => Task.FromResult(false);
    public Task<bool> HasChannelAsync(Guid agentId, CancellationToken ct) => throw new NotSupportedException();
}
