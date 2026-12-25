using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Tests.TestHelpers.Ports;

// Supports empty-head discovery and debt observation. Routing and PostgreSQL head ordering
// belong to the persistence-backed tests.
internal sealed class InMemoryRuntimeActionScanStore(InMemoryRows<SessionRuntimeAction> rows) : ISessionRuntimeActionStore
{
    private int _discoveryReads;
    public int DiscoveryReads => Volatile.Read(ref _discoveryReads);
    public int DebtReads { get; private set; }

    public Task<DateTime?> GenerationAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();

    public Task<long?> LatestSequenceAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();

    public Task<SessionRuntimeAction?> FindAsync(Guid sessionId, long sequence, string kind, CancellationToken ct) => throw new NotSupportedException();

    public Task<RuntimeActionTask?> FindActiveTaskAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();

    public Task<List<Guid>> ReadDueSessionsAsync(DateTime now, Guid? cursor, int pageSize, CancellationToken ct) {
        var due = rows.Snapshot()
            .Where(action => action.DueAt <= now && (cursor is null || action.AgentSessionId.CompareTo(cursor.Value) > 0))
            .Select(action => action.AgentSessionId).Distinct().Order().Take(pageSize).ToList();
        Interlocked.Increment(ref _discoveryReads);
        return Task.FromResult(due);
    }

    public Task<SessionRuntimeAction?> ReadHeadAsync(Guid sessionId, DateTime now, int queuePhase, string channelDebt, CancellationToken ct) => Task.FromResult<SessionRuntimeAction?>(null);

    public Task<bool> HasNewerQueueRequestAsync(Guid sessionId, SessionRuntimeAction action, int queuePhase, CancellationToken ct) => throw new NotSupportedException();

    public Task<int> RecordFailureAsync(Guid id, int attempts, DateTime due, string reason, CancellationToken ct) => throw new NotSupportedException();

    public Task<int> DeferLaterRepliesAsync(Guid sessionId, SessionRuntimeAction action, string channelDebt, DateTime due, CancellationToken ct) => throw new NotSupportedException();

    public Task<TranscriptEntry> ReadTranscriptAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();

    public Task<bool> HasPendingRoutingAsync(SessionRuntimeAction action, int queuePhase, string channelDebt, CancellationToken ct) => throw new NotSupportedException();

    public Task ReloadAsync(SessionRuntimeAction action, CancellationToken ct) => throw new NotSupportedException();

    public Task<DateTime?> ReadEarlierReplyDueAsync(SessionRuntimeAction action, string? key, string channelDebt, CancellationToken ct) => throw new NotSupportedException();

    public Task<bool> HasReplyDebtAsync(SessionRuntimeAction action, string channelDebt, CancellationToken ct) => throw new NotSupportedException();

    public Task<List<string?>> ReadConversationKeysAsync(Guid sessionId, Guid[] ids, CancellationToken ct) => throw new NotSupportedException();

    public Task<DateTime?> ReadLateReplyDueAsync(SessionRuntimeAction action, string? key, string channelDebt, CancellationToken ct) => throw new NotSupportedException();

    public Task<RuntimeActionDebt?> ReadDebtAsync(Guid sessionId, CancellationToken ct) {
        DebtReads++;
        var actions = rows.Snapshot().Where(action => action.AgentSessionId == sessionId).ToList();
        return Task.FromResult(actions.Count == 0 ? null : new RuntimeActionDebt(actions.Count, actions.Max(action => action.Sequence)));
    }

    public void Add(SessionRuntimeAction action) => throw new NotSupportedException();

    public void Remove(SessionRuntimeAction action) => throw new NotSupportedException();
}
