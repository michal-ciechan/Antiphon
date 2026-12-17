using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Services;

public sealed partial class ExternalTrackerSyncService
{
    internal async Task PickUpReviewsAsync(GitHubReviewPickupSettings settings, CancellationToken ct)
    {
        if (_pickups is null || _tokens is null
            || _trackers.GetValueOrDefault(TrackerKind.GitHubIssues) is not IGitHubReviewPickupReader reader)
            return;

        foreach (var board in await _store.ListTrackerBoardsAsync(null, ct))
        {
            if (board.ReviewPickupEnabledAtUtc is not { } since || board.ArchivedAt != null
                || board.Project.ArchivedAt != null || board.TrackerKind != TrackerKind.GitHubIssues)
                continue;
            try
            {
                if (!IssueTrackerConfigParser.TryParse(board, out var config, out _)
                    || config is not { ReviewPickupEnabled: true, Repository: { } raw }
                    || !config.BaseUrl.TrimEnd('/').Equals("https://api.github.com", StringComparison.OrdinalIgnoreCase)
                    || TrackerLandingColumn.TrackerOwnsNonTerminalColumn(config)
                    || TrackerLandingColumn.Resolve(board, config) is not
                        { CardStatus: CardStatus.Backlog, IsActive: false, IsTerminal: false })
                    continue;
                var repo = raw.Trim().ToLowerInvariant();
                if (!MatchesRepository(board.Project.GitRepositoryUrl, repo)
                    || await _tokens.ResolveAsync(config, board.ProjectId, ct) is not { } resolved)
                    continue;
                var decisions = await reader.ReadReviewsAsync(resolved, since, ct);
                foreach (var label in decisions)
                {
                    var row = new GitHubReviewPickup
                    {
                        Repository = repo, IssueNumber = label.Number, EventId = label.Id, BoardId = board.Id,
                        EnabledAtUtc = since, EventAtUtc = label.AtUtc, ActorId = label.ActorId,
                        Disposition = label.Denial is null ? ReviewPickupDisposition.Pending : ReviewPickupDisposition.Ignored
                    };
                    if (await _pickups.InsertAsync(row, ct) && label.Denial is not null)
                        _logger.LogWarning("{Repository}#{Number} event {Event} actor {Actor} denied: {Reason}",
                            repo, label.Number, label.Id, label.ActorId, label.Denial);
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning("GitHub review pickup deferred for board {BoardId} ({Type})", board.Id, ex.GetType().Name);
            }
        }
    }

    private static bool MatchesRepository(string url, string repo)
    {
        var parts = repo.Split('/');
        if (parts.Length != 2 || parts.Any(part => part is "" or "." or ".."
            || part.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.'))))
            return false;
        var remote = url.TrimEnd('/');
        if (remote.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            remote = remote[..^4];
        return remote.Equals($"https://github.com/{repo}", StringComparison.OrdinalIgnoreCase)
            || remote.Equals($"git@github.com:{repo}", StringComparison.OrdinalIgnoreCase)
            || remote.Equals($"ssh://git@github.com/{repo}", StringComparison.OrdinalIgnoreCase);
    }
}
