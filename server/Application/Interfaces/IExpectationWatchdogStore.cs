using Antiphon.Server.Application.Settings;

namespace Antiphon.Server.Application.Interfaces;

public interface IExpectationWatchdogStore
{
    Task<Dictionary<string, DateTime?>> ReadScanCursorsAsync(List<string> ids, CancellationToken ct);
    Task<DateTime?> ReadLastScanAsync(string directiveId, CancellationToken ct);
    Task<string> ResolveConfigDigestAsync(ExpectationDirectiveSettings directive, ExpectationTimingSettings timing, CancellationToken ct);
    Task<List<WatchdogOpenEpisode>> ReadOpenEpisodesAsync(string directiveId, string digest, List<string> subjects, CancellationToken ct);
    Task<List<WatchdogNudgeHistory>> ReadHistoryAsync(string directiveId, DateTime since, CancellationToken ct);
    Task<List<WatchdogRecentNudge>> ReadRecentNudgesAsync(string directiveId, CancellationToken ct);
    Task<string?> ReadSessionPointerAsync(Guid agentId, CancellationToken ct);
    Task<List<Guid>> ReadTaskSessionIdsAsync(List<Guid> taskIds, CancellationToken ct);
    Task<List<Guid>> ReadLiveOwnerSessionIdsAsync(Guid agentId, CancellationToken ct);
    Task AddNudgeAuditAsync(Guid nudgeId, string text, string author, DateTime now, CancellationToken ct);
}

public sealed record WatchdogOpenEpisode(Guid Id, string SubjectKey, DateTime FirstObservedAt);
public sealed record WatchdogNudgeHistory(string EpisodeIdsJson, DateTime CreatedAt, DateTime? AnsweredAt);
public sealed record WatchdogRecentNudge(Guid Id, DateTime CreatedAt);
