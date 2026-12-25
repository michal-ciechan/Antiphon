using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>Runtime action reads and writes scoped to the caller's unit of work.</summary>
public interface ISessionRuntimeActionStore
{
    Task<DateTime?> GenerationAsync(Guid sessionId, CancellationToken ct);
    Task<long?> LatestSequenceAsync(Guid sessionId, CancellationToken ct);
    // The action reads return tracked rows so the worker can acknowledge phases through IUnitOfWork.
    Task<SessionRuntimeAction?> FindAsync(Guid sessionId, long sequence, string kind, CancellationToken ct);
    Task<RuntimeActionTask?> FindActiveTaskAsync(Guid sessionId, CancellationToken ct);
    Task<List<Guid>> ReadDueSessionsAsync(DateTime now, Guid? cursor, int pageSize, CancellationToken ct);
    Task<SessionRuntimeAction?> ReadHeadAsync(Guid sessionId, DateTime now, int queuePhase, string channelDebt, CancellationToken ct);
    Task<bool> HasNewerQueueRequestAsync(Guid sessionId, SessionRuntimeAction action, int queuePhase, CancellationToken ct);
    Task<int> RecordFailureAsync(Guid id, int attempts, DateTime due, string reason, CancellationToken ct);
    Task<int> DeferLaterRepliesAsync(Guid sessionId, SessionRuntimeAction action, string channelDebt, DateTime due, CancellationToken ct);
    Task<TranscriptEntry> ReadTranscriptAsync(Guid id, CancellationToken ct);
    Task<bool> HasPendingRoutingAsync(SessionRuntimeAction action, int queuePhase, string channelDebt, CancellationToken ct);
    Task ReloadAsync(SessionRuntimeAction action, CancellationToken ct);
    Task<DateTime?> ReadEarlierReplyDueAsync(SessionRuntimeAction action, string? key, string channelDebt, CancellationToken ct);
    Task<bool> HasReplyDebtAsync(SessionRuntimeAction action, string channelDebt, CancellationToken ct);
    Task<List<string?>> ReadConversationKeysAsync(Guid sessionId, Guid[] ids, CancellationToken ct);
    Task<DateTime?> ReadLateReplyDueAsync(SessionRuntimeAction action, string? key, string channelDebt, CancellationToken ct);
    Task<RuntimeActionDebt?> ReadDebtAsync(Guid sessionId, CancellationToken ct);
    void Add(SessionRuntimeAction action);
    void Remove(SessionRuntimeAction action);
}

public sealed record RuntimeActionTask(Guid Id, int Attempt);
public sealed record RuntimeActionDebt(int Count, long Frontier);
