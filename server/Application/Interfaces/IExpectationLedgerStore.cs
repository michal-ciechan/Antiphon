using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public interface IExpectationLedgerStore
{
    Task<Guid?> LatestNudgeIdAsync(string directiveId, CancellationToken ct);
    Task<List<Guid>> OpenEpisodeIdsAsync(string directiveId, List<Guid> wanted, CancellationToken ct);
    Task<ExpectationWatchState> GetStateAsync(string directiveId, CancellationToken ct);
    Task<List<ExpectationEpisode>> LockOpenEpisodesForDigestAsync(string id, string digest, CancellationToken ct);
    Task<List<ExpectationEpisode>> LockOpenEpisodesOutsideDigestAsync(string id, string digest, CancellationToken ct);
    Task<ExpectationWatchState?> LockStateAsync(string directiveId, CancellationToken ct);
    Task<ExpectationEpisode?> LockOpenEpisodeAsync(string directiveId, int kindValue, string subjectKey, CancellationToken ct);
    Task<int?> MaxNudgeOrdinalAsync(string directiveId, CancellationToken ct);

    void Add(AgentTaskEvent row);
    void Add(CardComment row);
    void Add(ExpectationNudge row);
    void Add(ExpectationEpisode row);
    void Add(ExpectationWatchState row);
}
