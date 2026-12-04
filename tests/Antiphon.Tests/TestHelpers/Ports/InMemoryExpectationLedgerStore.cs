using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Tests.TestHelpers.Ports;

// Single-writer ledger storage. PostgreSQL tests cover the predicate locks, uniqueness and foreign keys.
internal sealed class InMemoryExpectationLedgerStore(InMemoryUnitOfWork unitOfWork) : IExpectationLedgerStore
{
    private readonly SequentialTrackedRows<ExpectationWatchState> _states = new(unitOfWork, row => row.Id);
    private readonly SequentialTrackedRows<ExpectationEpisode> _episodes = new(unitOfWork, row => row.Id);
    private readonly SequentialTrackedRows<ExpectationNudge> _nudges = new(unitOfWork, row => row.Id);
    private readonly SequentialTrackedRows<AgentTaskEvent> _events = new(unitOfWork, row => row.Id);
    private readonly SequentialTrackedRows<CardComment> _comments = new(unitOfWork, row => row.Id);

    public InMemoryRows<ExpectationWatchState> States => _states.Rows;
    public InMemoryRows<ExpectationEpisode> Episodes => _episodes.Rows;
    public InMemoryRows<ExpectationNudge> Nudges => _nudges.Rows;
    public InMemoryRows<AgentTaskEvent> Events => _events.Rows;
    public InMemoryRows<CardComment> Comments => _comments.Rows;

    public Task<Guid?> LatestNudgeIdAsync(string directiveId, CancellationToken ct) =>
        Task.FromResult(Nudges.Snapshot().Where(row => row.DirectiveId == directiveId)
            .OrderByDescending(row => row.Ordinal).Select(row => (Guid?)row.Id).FirstOrDefault());

    public Task<List<Guid>> OpenEpisodeIdsAsync(string directiveId, List<Guid> wanted, CancellationToken ct) =>
        Task.FromResult(Episodes.Snapshot().Where(row => wanted.Contains(row.Id)
            && row.DirectiveId == directiveId && row.ResolvedAt == null).Select(row => row.Id).ToList());

    public Task<ExpectationWatchState> GetStateAsync(string directiveId, CancellationToken ct) =>
        Task.FromResult(_states.Track(States.Snapshot().Single(row => row.DirectiveId == directiveId)));

    public Task<List<ExpectationEpisode>> LockOpenEpisodesForDigestAsync(string id, string digest, CancellationToken ct) =>
        ReadOpenEpisodesAsync(row => row.DirectiveId == id && row.ConfigDigest == digest);

    public Task<List<ExpectationEpisode>> LockOpenEpisodesOutsideDigestAsync(string id, string digest, CancellationToken ct) =>
        ReadOpenEpisodesAsync(row => row.DirectiveId == id && row.ConfigDigest != digest);

    private Task<List<ExpectationEpisode>> ReadOpenEpisodesAsync(Func<ExpectationEpisode, bool> match) =>
        Task.FromResult(Episodes.Snapshot().Where(row => row.ResolvedAt == null).Where(match)
            .Select(_episodes.Track).ToList());

    public Task<ExpectationWatchState?> LockStateAsync(string directiveId, CancellationToken ct) =>
        Task.FromResult(_states.Find(row => row.DirectiveId == directiveId));

    public Task<ExpectationEpisode?> LockOpenEpisodeAsync(
        string directiveId, int kindValue, string subjectKey, CancellationToken ct) =>
        Task.FromResult(_episodes.Find(row => row.DirectiveId == directiveId && (int)row.Kind == kindValue
            && row.SubjectKey == subjectKey && row.ResolvedAt == null));

    public Task<int?> MaxNudgeOrdinalAsync(string directiveId, CancellationToken ct) =>
        Task.FromResult(Nudges.Snapshot().Where(row => row.DirectiveId == directiveId).Max(row => (int?)row.Ordinal));

    public void Add(AgentTaskEvent row) => _events.Add(row);
    public void Add(CardComment row) => _comments.Add(row);
    public void Add(ExpectationNudge row) => _nudges.Add(row);
    public void Add(ExpectationEpisode row) => _episodes.Add(row);
    public void Add(ExpectationWatchState row) => _states.Add(row);
}
