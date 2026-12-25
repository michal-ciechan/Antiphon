using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Dtos;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Services;

public sealed partial class ExternalTrackerSyncService
{
    internal async Task PickUpReviewsAsync(GitHubReviewPickupSettings settings, CancellationToken ct)
    {
        if (_pickups is null || _tokens is null
            || _trackers.GetValueOrDefault(TrackerKind.GitHubIssues) is not IGitHubReviewPickupReader reader)
            return;

        if (_services == null)
            return;
        foreach (var id in await _pickups.AdmittedAsync(ct))
        {
            try
            {
                await using var scope = _services.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<ExternalTrackerSyncService>().DrainAsync(id, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning("GitHub review result deferred for {TaskId} ({Type})", id, ex.GetType().Name);
            }
        }
        var candidates = new List<Candidate>();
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
                    if (label.Denial == null) candidates.Add(new(board, resolved, row));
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

        foreach (var candidate in candidates.OrderBy(c => c.Key.EventAtUtc).ThenBy(c => c.Key.EventId))
        {
            var key = candidate.Key;
            try
            {
                await using var scope = _services.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<ExternalTrackerSyncService>().AdmitAsync(candidate, settings, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // The create scope (including any tracked rollback) is gone. Only the committed link is authoritative.
                await using var observer = _services.CreateAsyncScope();
                var saved = await observer.ServiceProvider.GetRequiredService<IGitHubReviewPickupStore>().FindAsync(key, ct);
                if (saved?.TaskId == null)
                {
                    _logger.LogInformation("GitHub pickup {Repo}#{Issue} event {Id} deferred ({Type})",
                        key.Repository, key.IssueNumber, key.EventId, ex.GetType().Name);
                    // Report call sites without exception messages, which may contain remote input.
                    _logger.LogDebug("Pickup admission stack {Stack}", ex.StackTrace);
                }
            }
        }
    }

    private async Task DrainAsync(Guid id, CancellationToken ct)
    {
        var store = _pickups!;
        var key = await store.ForDrainAsync(id, ct);
        if (key == null)
            return;
        var task = await store.TaskAsync(id, ct);
        if (task.Status is AgentTaskStatus.Dispatched or AgentTaskStatus.Working
            && task.AgentSessionId is Guid session && task.AgentId is Guid agent)
        {
            // Recovery uses the same generation. The queue owns a live call and suppresses a second wakeup.
            _services!.GetRequiredService<AgentSessionLaunchQueue>().ResumeInterrupted(session, agent);
            return;
        }
        if (!AgentTaskService.IsSettled(task.Status))
            return;
        if (task.Status == AgentTaskStatus.Succeeded && key.CardId is Guid cardId
            && task.CardId == cardId && await store.LinkedAsync(key, ct) is { } linked
            && linked.Id == cardId && linked.BoardId == key.BoardId
            && GitHubReviewFinding.Render(task.Result) is { } body)
        {
            var comments = _services!.GetRequiredService<CardCommentService>();
            await comments.CreatePickupAsync(cardId, body, key, ct);
            return;
        }
        key.Disposition = ReviewPickupDisposition.Failed;
        await _work.SaveAsync(ct);
        _logger.LogWarning("No valid finding for GitHub review task {TaskId} ({Status})", id, task.Status);
    }

    private sealed record Candidate(Board Board, IssueTrackerConfig Config, GitHubReviewPickup Key);

    private async Task AdmitAsync(Candidate candidate, GitHubReviewPickupSettings limits, CancellationToken ct)
    {
        var (board, config, key) = candidate;
        var services = _services!;
        var store = _pickups!;
        if (await store.FindAsync(key, ct) is not { Disposition: ReviewPickupDisposition.Pending, TaskId: null } pending
            || pending.BoardId != board.Id || pending.EnabledAtUtc != key.EnabledAtUtc
            || services.GetService<GitHubReviewWorker>()?.Supports(limits.AgentKind, limits.ModelLevel) != true
            || board.Project.LocalRepositoryPath is not { Length: > 0 } root)
            return;
        var external = $"{key.Repository}#{key.IssueNumber}";
        var fresh = await _trackers[TrackerKind.GitHubIssues].FetchByIdsAsync(config, [external], ct);
        if (fresh is not [{ State: "open" } issue] || issue.ExternalId != external
            || !issue.Labels.Contains("status:review")
            || issue.Labels.Any(l => l is "status:done" or "status:canceled" or "status:closed" or "status:cancelled"))
            return;
        var clock = services.GetRequiredService<TimeProvider>();
        var card = await store.LinkedAsync(key, ct);
        if (card == null)
        {
            var target = (await _store.ListTrackerBoardsAsync(board.Id, ct)).Single();
            if (!await UpsertIssuesAsync(target, config, [issue], new HashSet<string>(), clock.GetUtcNow().UtcDateTime,
                    true, ct))
                return;
            await _work.SaveAsync(ct);
            card = await store.LinkedAsync(key, ct);
        }
        if (card is null || card.BoardId != board.Id || card.ArchivedAt != null || card.BoardColumn.IsTerminal
            || card.Status is CardStatus.Done or CardStatus.Canceled)
            return;
        var workflow = board.WorkflowDefinitions.Single(w => w.IsActive).Id;
        var tasks = services.GetRequiredService<AgentTaskService>();
        var request = new CreateAgentTaskRequest(GitHubReviewWorker.Goal(key, card.Id),
            Title: $"Verify {external}", Role: AgentTaskRole.Debug, AgentKind: limits.AgentKind,
            ModelLevel: limits.ModelLevel, Workspace: WorkspaceMode.ReadOnly, WorkingDirectory: root,
            Card: card.Id.ToString(), CommitOnSettle: "Never");
        var caller = new AgentTaskService.Caller(null, null, root, ProjectId: board.ProjectId, BoardId: board.Id);
        await tasks.CreateReviewPickupAsync(request, caller, async (task, token) =>
        {
            if (task.AgentId != null || task.ProjectId != board.ProjectId || task.CardId != card.Id
                || task.AgentKind != limits.AgentKind || task.ModelLevel != limits.ModelLevel
                || task.Workspace != WorkspaceMode.ReadOnly || task.CommitOnSettle != CommitOnSettlePolicy.Never
                || task.Kind != AgentTaskKind.Worker || task.Role != AgentTaskRole.Debug
                || task.Status != AgentTaskStatus.Queued || task.RunnerId != null || task.RepoPath == null)
                throw new ConflictException("Pickup requires a fresh restricted worker.");
            await services.GetRequiredService<IAdvisoryLocks>().AcquireAsync("github-review-pickup", token);
            if (!await store.StageAsync(key, workflow, task, clock.GetUtcNow().UtcDateTime, limits, token))
                throw new ConflictException("Review pickup is no longer eligible or at capacity.");
        }, ct);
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
