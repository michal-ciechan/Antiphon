using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Agents;
using Microsoft.Extensions.Options;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

public sealed record ExpectationWatchdogStatus(
    Guid BoardId,
    bool Enabled,
    string? DirectiveId,
    DateTimeOffset? ActiveUntilUtc,
    string? ConfigDigest,
    IReadOnlyList<ExpectationConfigurationFault> ConfigurationFaults,
    DateTime? LastSuccessfulScanAt,
    string? LastObservationError,
    IReadOnlyList<ExpectationStatusLane> Lanes,
    IReadOnlyList<ExpectationStatusEpisode> Episodes,
    IReadOnlyList<ExpectationStatusNudge> Nudges,
    int Skip,
    int Take,
    bool HasMore);

public sealed record ExpectationStatusLane(string RunnerId, int Target, int Running, int Queued, int Blocked);

/// <summary>
/// Board-scoped, sanitized operational history; no transcript or channel address. CARD-1729 Phase 9: the reads go
/// through <see cref="IExpectationWatchdogStatusStore"/>.
/// </summary>
public sealed class ExpectationWatchdogStatusService(IExpectationWatchdogStatusStore store,
    ExpectationObservationAdapter observation, IOptions<ExpectationWatchdogSettings> options,
    TimeProvider time)
{
    public async Task<ExpectationWatchdogStatus> GetAsync(Guid boardId, int skip, int take, CancellationToken ct)
    {
        var board = await store.FindBoardIdAsync(boardId, ct);
        if (board == Guid.Empty)
            throw new NotFoundException("Board", boardId);
        var settings = options.Value;
        var directive = settings.Directives.FirstOrDefault(d => d.BoardId == boardId);
        if (directive is null)
            return new ExpectationWatchdogStatus(boardId, false, null, null, null, [], null, null,
                [], [], [], skip, take, false);

        var digest = await store.ResolveConfigDigestAsync(directive, settings.Timing, ct);
        var faults = ExpectationDirectiveReferences.Evaluate(directive,
            await observation.ReferencesAsync(directive, ct));
        var state = await store.FindWatchStateAsync(directive.Id, ct);
        var episodes = await store.ListEpisodesAsync(directive.Id, skip, take, ct);
        var nudges = await store.ListNudgesAsync(directive.Id, skip, take, ct);
        var cardIds = await store.ListBoardCardIdsAsync(boardId, ct);
        var tasks = await store.ListCardTasksAsync(cardIds, ct);
        var lanes = directive.Targets.Select(target =>
        {
            var key = ExpectationSubjects.RunnerKey(target.RunnerId);
            var matching = tasks.Where(t => ExpectationSubjects.RunnerKey(t.RunnerId) == key).ToList();
            return new ExpectationStatusLane(key, target.InFlightTarget,
                matching.Count(t => t.Status is AgentTaskStatus.Dispatched or AgentTaskStatus.Working),
                matching.Count(t => t.Status == AgentTaskStatus.Queued),
                matching.Count(t => t.Status == AgentTaskStatus.Blocked));
        }).ToList();
        return new ExpectationWatchdogStatus(boardId,
            ExpectationDirectiveActivity.HasEffects(settings, directive, time.GetUtcNow()),
            directive.Id, directive.ActiveUntilUtc, digest, faults,
            state?.LastSuccessfulScanAt, state?.LastObservationError,
            lanes, episodes.Take(take).ToList(), nudges, skip, take, episodes.Count > take);
    }
}
