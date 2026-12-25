using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the untracked reads behind <c>ExpectationWatchdogStatusService</c>.
/// </summary>
public interface IExpectationWatchdogStatusStore
{
    /// <summary>The board's id, or <see cref="Guid.Empty"/> when there is no such board.</summary>
    Task<Guid> FindBoardIdAsync(Guid boardId, CancellationToken ct);

    /// <summary>The directive's config digest with its current operator channel address.</summary>
    Task<string> ResolveConfigDigestAsync(ExpectationDirectiveSettings directive, ExpectationTimingSettings timing,
        CancellationToken ct);

    /// <summary>The directive's watch state, or null.</summary>
    Task<ExpectationWatchState?> FindWatchStateAsync(string directiveId, CancellationToken ct);

    /// <summary>The directive's episodes, newest first, skipping <paramref name="skip"/> and taking one past <paramref name="take"/>.</summary>
    Task<List<ExpectationStatusEpisode>> ListEpisodesAsync(string directiveId, int skip, int take, CancellationToken ct);

    /// <summary>The directive's nudges, newest first, skipping <paramref name="skip"/> and taking <paramref name="take"/>.</summary>
    Task<List<ExpectationStatusNudge>> ListNudgesAsync(string directiveId, int skip, int take, CancellationToken ct);

    /// <summary>The ids of the board's cards.</summary>
    Task<List<Guid>> ListBoardCardIdsAsync(Guid boardId, CancellationToken ct);

    /// <summary>The runner and status of every task bound to one of <paramref name="cardIds"/>.</summary>
    Task<List<ExpectationStatusTaskRow>> ListCardTasksAsync(List<Guid> cardIds, CancellationToken ct);
}

public sealed record ExpectationStatusTaskRow(string? RunnerId, AgentTaskStatus Status);
