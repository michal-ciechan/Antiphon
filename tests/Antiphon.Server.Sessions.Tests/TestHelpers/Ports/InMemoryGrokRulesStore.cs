using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Tests.TestHelpers.Ports;

/// <summary>Single-writer reconciliation fixture. Only the reconciliation and prompt recognition paths are modeled.</summary>
internal sealed class InMemoryGrokRulesStore : IGrokRulesStore
{
    private readonly InMemoryRows<AgentSession> _sessions;
    private readonly InMemoryRows<SessionQueuedMessage> _rows;
    private readonly InMemoryRows<TranscriptEntry> _transcript;
    private readonly InMemoryRows<AgentIncident> _incidents;
    private readonly List<SessionQueuedMessage> _addedRows = [];
    private readonly List<AgentIncident> _addedIncidents = [];
    private AgentSession? _session;
    private List<SessionQueuedMessage> _trackedRows = [];

    public InMemoryGrokRulesStore(InMemoryUnitOfWork work)
    {
        _sessions = work.Database.RowsOf<AgentSession>();
        _rows = work.Database.RowsOf<SessionQueuedMessage>();
        _transcript = work.Database.RowsOf<TranscriptEntry>();
        _incidents = work.Database.RowsOf<AgentIncident>();
        work.Participate(Flush, Discard);
    }

    public Task<AgentSession?> FindSessionAsync(Guid sessionId, CancellationToken ct) =>
        Task.FromResult(_session = _sessions.FirstOrDefault(s => s.Id == sessionId));

    public Task ReloadSessionAsync(AgentSession session, CancellationToken ct)
    {
        // Nothing can modify the stored session between the read and lock in this fixture.
        return Task.CompletedTask;
    }

    public Task<List<SessionQueuedMessage>> ReadRefreshRowsAsync(Guid sessionId, CancellationToken ct) =>
        Task.FromResult(_trackedRows = _rows.Snapshot()
            .Where(m => m.AgentSessionId == sessionId && m.RulesRefreshKey is not null)
            .OrderBy(m => m.Sequence).ToList());

    public Task<List<GrokRulesTurnRow>> ReadTranscriptAsync(Guid sessionId, long floor, CancellationToken ct) =>
        Task.FromResult(_transcript.Snapshot().Where(e => e.AgentSessionId == sessionId && e.Sequence > floor)
            .OrderBy(e => e.Sequence)
            .Select(e => new GrokRulesTurnRow(e.Id, e.Sequence, e.Kind, e.Text, e.StopReason, e.IsApiError, e.CreatedAt))
            .ToList());

    /// <summary>Always the full reconciliation here; the question itself is tested on the database.</summary>
    public Task<bool> IsSettledAsync(Guid sessionId, string launchKey, long floor, CancellationToken ct) => Task.FromResult(false);

    public Task<bool> LacksLaunchBriefAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();

    public Task<long> ReadQueueSequenceAsync(Guid sessionId, CancellationToken ct) =>
        Task.FromResult(_rows.Snapshot().Where(m => m.AgentSessionId == sessionId).Select(m => m.Sequence).DefaultIfEmpty().Max());

    public Task<Guid?> FindAgentIdAsync(string sessionText, CancellationToken ct) => Task.FromResult<Guid?>(null);

    public Task<bool> IsRefreshMessageAsync(Guid sessionId, Guid id, CancellationToken ct) =>
        Task.FromResult(_rows.Any(m => m.Id == id && m.AgentSessionId == sessionId
            && m.Origin == QueuedMessageOrigin.System && m.RulesRefreshKey is not null));

    public Task<GrokRulesWait> ReadWaitAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();

    public Task<bool> HasIncidentAsync(Guid id, CancellationToken ct) => Task.FromResult(_incidents.Any(i => i.Id == id));

    public void AddIncident(AgentIncident incident) => _addedIncidents.Add(incident);

    public void AddRefreshRow(SessionQueuedMessage row) => _addedRows.Add(row);

    private void Flush()
    {
        if (_session is not null)
            _sessions.Update(_session);
        foreach (var row in _trackedRows)
            _rows.Update(row);
        foreach (var row in _addedRows)
            _rows.Insert(row);
        foreach (var incident in _addedIncidents)
            _incidents.Insert(incident);
        _addedRows.Clear();
        _addedIncidents.Clear();
    }

    private void Discard()
    {
        _session = null;
        _trackedRows.Clear();
        _addedRows.Clear();
        _addedIncidents.Clear();
    }

    public Task<List<Guid>> ReadRecoverableSessionIdsAsync(CancellationToken ct) => throw new NotSupportedException();

    public Task<AgentSession> GetSessionAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();

    public Task<long> ReadTranscriptFloorAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();

    public Task<bool> HasUncertainDeliveryAsync(Guid sessionId, string launchKey, CancellationToken ct) => throw new NotSupportedException();

    public Task LockLaunchBriefAsync(string lockKey, CancellationToken ct) => throw new NotSupportedException();

    public Task<AgentTask?> FindActiveTaskAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();

    public Task<List<SessionQueuedMessage>> ReadBriefCandidatesAsync(Guid sessionId, Guid taskId, CancellationToken ct) => throw new NotSupportedException();
}
