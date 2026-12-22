using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Tests.TestHelpers.Ports;

/// <summary>
/// CARD-1729 Phase 9, round (d): in-memory <see cref="IStandingBootAttentionStore"/> over plain lists, with the EF
/// store's filters (live statuses, open task statuses, LivenessProbeFailed receipts by prefix).
/// </summary>
internal sealed class InMemoryStandingBootAttentionStore : IStandingBootAttentionStore
{
    private static readonly SessionStatus[] Live = [SessionStatus.Starting, SessionStatus.Running, SessionStatus.Stopping];
    private static readonly AgentTaskStatus[] Open =
        [AgentTaskStatus.Queued, AgentTaskStatus.Dispatched, AgentTaskStatus.Working, AgentTaskStatus.Blocked];

    public List<Agent> Agents { get; } = [];
    public List<AgentSession> Sessions { get; } = [];
    public List<AgentTask> Tasks { get; } = [];
    public List<AgentIncident> Incidents { get; } = [];
    public Exception? ReceiptFault { get; set; }
    public int Reads { get; private set; }

    public Task<List<StandingBootPointerRow>> ListStandingPointersAsync(CancellationToken ct)
    {
        Reads++;
        return Task.FromResult(Agents
            .Where(a => a.PersistentSessionId != null
                && Agents.Any(b => b.AlwaysOn && b.PersistentSessionId == a.PersistentSessionId))
            .Select(a => new StandingBootPointerRow(a.Id, a.Name, a.AlwaysOn, a.PersistentSessionId)).ToList());
    }

    public Task<List<AgentSession>> ListLiveSessionsAsync(IReadOnlyCollection<Guid> sessionIds, CancellationToken ct)
    {
        Reads++;
        return Task.FromResult(Sessions.Where(s => sessionIds.Contains(s.Id) && Live.Contains(s.Status)).ToList());
    }

    public Task<List<Guid>> ListOpenTaskSessionIdsAsync(IReadOnlyCollection<Guid> sessionIds, CancellationToken ct)
    {
        Reads++;
        return Task.FromResult(Tasks
            .Where(t => t.AgentSessionId is Guid id && sessionIds.Contains(id) && Open.Contains(t.Status))
            .Select(t => t.AgentSessionId!.Value).Distinct().ToList());
    }

    public Task<List<StandingBootReceiptRow>> ListReceiptsAsync(IReadOnlyCollection<Guid> sessionIds, CancellationToken ct)
    {
        Reads++;
        if (ReceiptFault is not null)
            throw ReceiptFault;
        return Task.FromResult(Receipts()
            .Where(i => sessionIds.Contains(i.SessionId!.Value))
            .Select(i => new StandingBootReceiptRow(i.Id, i.SessionId!.Value, i.FailureReason!)).ToList());
    }

    public Task<List<AgentSession>> ListLiveSessionsWithReceiptsAsync(CancellationToken ct)
    {
        Reads++;
        var holders = Receipts().Select(i => i.SessionId!.Value).ToHashSet();
        return Task.FromResult(Sessions.Where(s => Live.Contains(s.Status) && holders.Contains(s.Id)).ToList());
    }

    private IEnumerable<AgentIncident> Receipts() => Incidents.Where(i => i.SessionId != null
        && i.Kind == AgentIncidentKind.LivenessProbeFailed
        && i.FailureReason != null
        && i.FailureReason.StartsWith(StandingBootReceiptKey.Prefix, StringComparison.Ordinal));
}
