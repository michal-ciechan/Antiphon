using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>Scoped recovery rows and the evidence used to adopt and retry them.</summary>
public interface IApiErrorRecoveryStore
{
    void Add(ApiErrorRecovery recovery);

    Task ReloadAsync(ApiErrorRecovery recovery, CancellationToken ct);

    Task<Dictionary<(Guid SessionId, string Uuid), string?>> LoadSiblingsAsync(IReadOnlyCollection<(Guid SessionId, string? Uuid)> stubs, CancellationToken ct);

    Task<(string? Text, DateTime? Timestamp, DateTime? CreatedAt, string? TimeZoneId)> LoadTurnEndAsync(Guid sessionId, long stubSequence, CancellationToken ct);

    Task<(string? Text, DateTime? Timestamp, string? TimeZoneId)> LoadSiblingAsync(Guid sessionId, string? stubUuid, CancellationToken ct);

    bool IsUniqueAdoptionConflict(Exception exception);

    Task<ApiErrorRecovery?> FindAdoptedAsync(Guid sessionId, long stubSequence, CancellationToken ct);

    Task<ApiErrorRecovery> ReadAdoptedAsync(Guid sessionId, long stubSequence, CancellationToken ct);

    Task<List<ApiErrorRecovery>> LoadOlderUnresolvedAsync(Guid sessionId, long stubSequence, CancellationToken ct);

    Task<List<ApiErrorStubRow>> LoadRecentStubsAsync(DateTime cutoff, CancellationToken ct);

    Task<bool> HasOpenTaskAsync(Guid sessionId, CancellationToken ct);

    Task<List<Guid>> LoadDueIdsAsync(DateTime now, CancellationToken ct);

    Task<ApiErrorRecovery?> FindRecoveryAsync(Guid recoveryId, CancellationToken ct);

    Task<AgentSession?> LoadSessionAsync(Guid sessionId, CancellationToken ct);

    Task<TranscriptEntry?> LoadStubAsync(Guid sessionId, long stubSequence, CancellationToken ct);

    Task<bool> HasNewerStubAsync(Guid sessionId, long stubSequence, CancellationToken ct);

    Task<Guid?> FindOpenTaskIdAsync(Guid sessionId, CancellationToken ct);

    /// <summary>
    /// CARD-0373 S4: Floor is the later of the session's last healthy TurnEnd and its last
    /// <see cref="ApiErrorRecoveryReasons.TransientParked"/> stub (0 when neither); Rows are its
    /// recovery rows after Floor, in stub order.
    /// </summary>
    Task<ApiErrorParkWindow> LoadParkWindowAsync(Guid sessionId, CancellationToken ct);

    Task<bool> IsQuotaBlockedAsync(Guid taskId, CancellationToken ct);

    Task<int> CountWallDeathsAsync(Guid sessionId, CancellationToken ct);

    Task<ApiErrorWallTask?> FindWallTaskAsync(Guid sessionId, CancellationToken ct);

    Task<bool> IsHoldClearedAsync(Guid holdId, CancellationToken ct);

    Task<long> LoadLatestStubSequenceAsync(Guid sessionId, CancellationToken ct);

    Task<ModelAvailabilityHold?> FindHoldAsync(Guid holdId, CancellationToken ct);

    Task<AgentKind?> LoadSessionKindAsync(Guid sessionId, CancellationToken ct);

    Task<List<Guid>> LoadRulesMessageIdsAsync(Guid sessionId, CancellationToken ct);

    Task<List<ApiErrorLaterEntry>> LoadLaterTranscriptAsync(Guid sessionId, long stubSequence, CancellationToken ct);

    Task<AgentTaskStatus?> LoadLatestTaskStatusAsync(Guid sessionId, CancellationToken ct);

    Task<ApiErrorAgentModel?> FindAgentModelAsync(Guid sessionId, CancellationToken ct);

    Task<AgentModelLevel?> LoadLatestTaskModelLevelAsync(Guid sessionId, CancellationToken ct);

    Task<bool> HasAdoptionIncidentAsync(Guid sessionId, CancellationToken ct);

    Task<bool> HasDeadTimeIncidentAsync(Guid sessionId, string reason, CancellationToken ct);

    Task<Guid?> FindAgentIdAsync(Guid sessionId, CancellationToken ct);

    Task<bool> HasChannelAsync(Guid agentId, CancellationToken ct);
}

public readonly record struct ApiErrorStubRow(
    Guid AgentSessionId, long Sequence, string? Uuid, string? ApiErrorClass,
    int? ApiErrorStatus, string? Text, DateTime? Timestamp, DateTime CreatedAt);

public sealed record ApiErrorWallTask(Guid Id, AgentTaskStatus Status);
public sealed record ApiErrorLaterEntry(string Kind, string? Text, bool? IsApiError, string? StopReason, long Sequence);
public sealed record ApiErrorAgentModel(string? ModelId, AgentModelLevel ModelLevel);

/// <summary>A turn prompt (housekeeping records excluded) of one session, by transcript sequence.</summary>
public sealed record ApiErrorPromptRow(long Sequence, string? Text);

public sealed record ApiErrorParkRow(long StubSequence, ApiErrorClassification Classification, DateTime DetectedAt);
public sealed record ApiErrorParkWindow(long Floor, IReadOnlyList<ApiErrorParkRow> Rows);


public interface IApiErrorRecoveryPromptReader
{
    Task<bool> HasTurnPromptAfterAsync(Guid sessionId, long sequence, CancellationToken ct);

    /// <summary>The session's turn prompts after <paramref name="afterSequence"/>, in order.</summary>
    Task<IReadOnlyList<ApiErrorPromptRow>> LoadTurnPromptsAfterAsync(Guid sessionId, long afterSequence, CancellationToken ct);
}

/// <summary>Uses the recovery store's scoped unit of work for all capacity operations.</summary>
public interface IApiErrorRecoveryCapacity
{
    bool IsEnabled { get; }

    Task SupersedeTaskWaitsAsync(Guid taskId, string reason, CancellationToken ct);

    Task<CapacityRecoveryWait> EnsureWaitAsync(CapacityWaitRegistration registration, CancellationToken ct);

    Task BumpWaveAsync(AgentKind kind, DateTime observedAt, CancellationToken ct);
}
