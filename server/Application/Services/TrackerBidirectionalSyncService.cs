using System.Collections.Concurrent;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Domain.StateMachine;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-0166: pull-then-push bidirectional sync. Never invoked from the orchestrator tick —
/// only from an explicit trigger (S7 endpoints) or tests.
/// </summary>
public sealed class TrackerBidirectionalSyncService
{
    private static readonly ConcurrentDictionary<Guid, byte> RunningBoards = new();

    private readonly ITrackerBidirectionalSyncStore _store;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ExternalTrackerSyncService _readSync;
    private readonly TrackerTokenResolver _tokenResolver;
    private readonly IReadOnlyDictionary<TrackerKind, IIssueTracker> _trackers;
    private readonly IEventBus _eventBus;
    private readonly ILogger<TrackerBidirectionalSyncService> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly TrackerCardStatePushService _cardStatePush;

    /// <summary>
    /// CARD-2893: how long an attempt without an issue holds its card. Far longer than a create request can run and than
    /// GitHub needs to list a new issue; after it a complete list without the marker means that no issue was created.
    /// </summary>
    internal static readonly TimeSpan IssueCreationWait = TimeSpan.FromMinutes(15);

    private const string TrackerActor = TrackerCardStatePushService.TrackerActor;

    internal static bool IsRunning(Guid boardId) => RunningBoards.ContainsKey(boardId);

    internal static bool TryHoldRunning(Guid boardId) => RunningBoards.TryAdd(boardId, 0);

    internal static void ReleaseRunning(Guid boardId) => RunningBoards.TryRemove(boardId, out _);

    public TrackerBidirectionalSyncService(
        ITrackerBidirectionalSyncStore store,
        IUnitOfWork unitOfWork,
        ExternalTrackerSyncService readSync,
        TrackerTokenResolver tokenResolver,
        IEnumerable<IIssueTracker> trackers,
        IEventBus eventBus,
        ILogger<TrackerBidirectionalSyncService> logger,
        TimeProvider timeProvider,
        TrackerCardStatePushService cardStatePush)
    {
        _store = store;
        _unitOfWork = unitOfWork;
        _readSync = readSync;
        _tokenResolver = tokenResolver;
        _trackers = trackers.ToDictionary(t => t.Kind);
        _eventBus = eventBus;
        _logger = logger;
        _timeProvider = timeProvider;
        _cardStatePush = cardStatePush;
    }

    public async Task<TrackerSyncRunResult> RunAsync(Guid? boardId, CancellationToken ct)
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var boards = await _store.LoadTrackedBoardsAsync(boardId, ct);
        var results = new List<TrackerSyncBoardResult>();
        var concurrentSkipped = false;
        var forgotten = false;

        foreach (var listed in boards)
        {
            if (!RunningBoards.TryAdd(listed.Id, 0))
            {
                concurrentSkipped = true;
                results.Add(new TrackerSyncBoardResult(
                    listed.Id, listed.Name, 0, 0, 0, 0, 0, 0,
                    ["concurrent_run"], Error: "Sync already running for this board."));
                continue;
            }

            var stored = new List<TrackerSyncChange>();
            var skips = new List<string>();
            try
            {
                // A failed board took the tracked state of the others with it: read this one again.
                var board = forgotten
                    ? (await _store.LoadTrackedBoardsAsync(listed.Id, ct)).SingleOrDefault()
                    : listed;
                if (board is not null)
                    results.Add(await SyncBoardAsync(board, now, stored, skips, ct));
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Bidirectional tracker sync failed for board {BoardId}", listed.Id);
                // CARD-2866: the next board saves through the same context. What this one left there must not be written
                // after it was reported as failed, and a row that cannot be saved must not fail the next board too.
                _unitOfWork.Discard();
                forgotten = true;
                results.Add(FailedBoard(listed, stored, skips, ex.Message));
            }
            finally
            {
                RunningBoards.TryRemove(listed.Id, out _);
            }
        }

        return new TrackerSyncRunResult(results, ConcurrentRunSkipped: concurrentSkipped);
    }

    /// <summary>
    /// CARD-2870: what was saved or sent before the board failed stays so, and the next run does not find it again. Only
    /// this result can announce it.
    /// </summary>
    private static TrackerSyncBoardResult FailedBoard(
        Board board, List<TrackerSyncChange> stored, List<string> skips, string error)
    {
        int Count(TrackerSyncChangeKind kind) => stored.Count(c => c.Kind == kind);
        return new TrackerSyncBoardResult(
            board.Id, board.Name, 0,
            CommentsIn: Count(TrackerSyncChangeKind.CommentIn),
            CommentsOut: Count(TrackerSyncChangeKind.CommentOut),
            LabelsChanged: Count(TrackerSyncChangeKind.LabelsChanged),
            StateChanges: Count(TrackerSyncChangeKind.ClosedOnGitHub) + Count(TrackerSyncChangeKind.ReopenedOnGitHub),
            Creates: Count(TrackerSyncChangeKind.Created),
            Skips: skips, Error: error)
        {
            ExternalReopens = Count(TrackerSyncChangeKind.ReopenedFromGitHub),
            StatusAdvances = Count(TrackerSyncChangeKind.MovedFromGitHub),
            Changes = stored
        };
    }

    /// <param name="stored">CARD-0171: itemised record of what this run changed on this board (a notification is
    /// addressed per board). An entry is added only once it is saved or public, so it holds when the board fails.</param>
    private async Task<TrackerSyncBoardResult> SyncBoardAsync(
        Board board, DateTime utcNow, List<TrackerSyncChange> stored, List<string> skips, CancellationToken ct)
    {
        if (!IssueTrackerConfigParser.TryParse(board, out var config, out var error) || config is null)
        {
            skips.Add(error ?? "tracker config unavailable");
            return new TrackerSyncBoardResult(board.Id, board.Name, 0, 0, 0, 0, 0, 0, skips);
        }

        if (!_trackers.TryGetValue(config.Kind, out var tracker))
        {
            skips.Add($"no adapter for {config.Kind}");
            return new TrackerSyncBoardResult(board.Id, board.Name, 0, 0, 0, 0, 0, 0, skips);
        }

        var resolved = await _tokenResolver.ResolveAsync(config, board.ProjectId, ct);
        if (resolved is null)
        {
            skips.Add($"token_key '{config.TokenKeyName}' unresolved");
            return new TrackerSyncBoardResult(board.Id, board.Name, 0, 0, 0, 0, 0, 0, skips);
        }

        config = resolved;

        // (1) read-side issue upsert
        var seen = new SeenIssues();
        var issuesPulled = await _readSync.SyncAsync(utcNow, board.Id, seen, ct);
        skips.AddRange(seen.Notices);

        if (tracker is not IBidirectionalIssueTracker bi)
        {
            skips.Add($"{config.Kind} is read-only");
            return new TrackerSyncBoardResult(board.Id, board.Name, issuesPulled, 0, 0, 0, 0, 0, skips);
        }

        // Reload refs after read sync
        await _store.LoadCardsAsync(board, ct);

        var refsByExternalId = board.Cards
            .Where(c => c.ExternalIssueRef is not null && c.ArchivedAt is null)
            .Select(c => c.ExternalIssueRef!)
            .ToDictionary(r => r.ExternalId, StringComparer.Ordinal);

        // Fresh issues list for create orphan pre-check + label/state current
        IReadOnlyList<TrackedIssue> pulledIssues = [];
        var listFailure = seen.IncompleteCandidateList;
        try
        {
            pulledIssues = await bi.FetchCandidatesAsync(config, ct);
            listFailure ??= bi.ListLimitNotice;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Issue re-fetch for board {BoardId} failed during bidirectional push", board.Id);
            listFailure ??= ex is IssueListIncompleteException ? ex.Message : "Issue re-fetch failed.";
        }

        var exportEnabled = IsSyncOutCreateEnabled(config);
        if (exportEnabled && seen.CandidateListFailed)
            listFailure ??= "Issue list failed.";
        if (listFailure is not null)
            skips.Add(exportEnabled ? $"{listFailure} GitHub issue creation skipped for this run." : listFailure);

        // IN reopen arm (cursor-proven external reopen of a terminal card)
        var pulled = new List<TrackerSyncChange>();
        var externalReopens = ApplyExternalReopens(board, config, refsByExternalId, pulledIssues, utcNow, pulled);

        // IN status arm: a status:* label further along than its card moves the card forward (never back).
        var queueRemovals = new List<AgentQueueRemoval>();
        var statusAdvances = await ApplyExternalStatusAdvancesAsync(
            board, config, refsByExternalId, pulledIssues, utcNow, pulled, queueRemovals, ct);

        // (2) comments IN
        var commentsIn = await PullCommentsAsync(board, bi, config, refsByExternalId, utcNow, pulled, ct);

        // CARD-2879: left out of the pushes below, where each would fail, and named once. Only now: the next pull starts where
        // this one ended, so a comment that finds no card here is lost, even when the issue is back in the next run.
        foreach (var issue in seen.Gone)
            if (refsByExternalId.Remove(issue.ExternalId, out var goneRef) && !ExternalTrackerSyncService.IsFinished(goneRef))
                skips.Add($"{goneRef.ExternalKey} skipped: {issue.Reason}");

        // CARD-2866: what the pull brought is saved before anything goes out. If it cannot be saved, the board fails while
        // nothing is public that the next run would send again.
        await _unitOfWork.SaveAsync(ct);
        stored.AddRange(pulled);
        if (pulled.Count > 0)
            await _eventBus.PublishToAllAsync("BoardChanged", new { boardId = board.Id }, ct);
        foreach (var removal in queueRemovals)
            await CardLifecycleTransitions.PublishQueueRemovalAsync(_eventBus, removal, ct);

        // (3) pushes OUT
        var refused = new List<TrackerPushRefused>();
        var (commentsOut, labelsChanged, stateChanges) = await PushOutboundAsync(
            board, bi, config, refsByExternalId, pulledIssues, seen.Closed, utcNow, stored, skips, refused, ct);

        // (4) creates
        var creates = exportEnabled
            ? await CreateMissingIssuesAsync(board, bi, config, pulledIssues, listFailure is not null, utcNow, stored, skips, ct)
            : 0;

        await _unitOfWork.SaveAsync(ct);
        await _eventBus.PublishToAllAsync("BoardChanged", new { boardId = board.Id }, ct);

        return new TrackerSyncBoardResult(
            board.Id, board.Name, issuesPulled, commentsIn, commentsOut,
            labelsChanged, stateChanges, creates, skips)
        {
            ExternalReopens = externalReopens,
            StatusAdvances = statusAdvances,
            Changes = stored,
            Refused = refused
        };
    }

    private int ApplyExternalReopens(
        Board board,
        IssueTrackerConfig config,
        IReadOnlyDictionary<string, ExternalIssueRef> refsByExternalId,
        IReadOnlyList<TrackedIssue> pulledIssues,
        DateTime utcNow,
        List<TrackerSyncChange> changes)
    {
        var issuesById = pulledIssues.ToDictionary(i => i.ExternalId, StringComparer.Ordinal);
        var reopened = 0;
        var landing = TrackerLandingColumn.Resolve(board, config);
        if (landing is null)
            return reopened;

        foreach (var issueRef in refsByExternalId.Values)
        {
            if (!issuesById.TryGetValue(issueRef.ExternalId, out var issue))
                continue;

            var issueOpen = !string.Equals(issue.State, "closed", StringComparison.OrdinalIgnoreCase);
            var cardTerminal = issueRef.Card.BoardColumn.IsTerminal
                || issueRef.Card.Status is CardStatus.Done or CardStatus.Canceled;
            if (!issueOpen || !cardTerminal)
                continue;

            if (!string.Equals(issueRef.LastKnownExternalState, "closed", StringComparison.OrdinalIgnoreCase))
                continue; // not a cursor-proven reopen — OUT will close later this run

            // Both-transitioned conflict: export-origin keeps Antiphon authority — skip IN reopen.
            if (issueRef.Origin == ExternalIssueOrigin.AntiphonExport)
            {
                _logger.LogWarning(
                    "External reopen of {ExternalId} ignored for export-origin ref; Antiphon terminal state wins",
                    issueRef.ExternalId);
                continue;
            }

            var card = issueRef.Card;
            var reason =
                $"External tracker reopened; superseded local completion at {card.CompletedAt:o}";
            CardRevisionLog.AppendReopen(card, landing, reason, CardActor.System(TrackerActor), utcNow);
            card.BoardColumnId = landing.Id;
            card.BoardColumn = landing;
            card.Status = landing.CardStatus;
            card.CompletedAt = null;
            card.TerminalReason = null;
            card.UpdatedAt = utcNow;
            card.ConcurrencyToken = Guid.NewGuid();
            TrackerPushRefusal.SetState(issueRef, "open");
            reopened++;
            changes.Add(Change(TrackerSyncChangeKind.ReopenedFromGitHub, issueRef));
        }

        return reopened;
    }

    /// <summary>
    /// The IN status arm: an open issue whose furthest <c>status:*</c> label short of done (backlog, in-progress, review)
    /// is further along than its card moves the card forward to the board's first non-terminal column for that status.
    /// The label push already keeps such a label instead of moving the issue back (operator 2026-12-01); this makes the
    /// board follow it, so work done straight on the tracker shows on the board.
    /// <list type="bullet">
    /// <item>Never backwards, and never into a terminal column: closing the issue completes the card.</item>
    /// <item>A card moved or reopened by anyone other than the tracker since the last sync wins and stays put
    /// (<see cref="TrackerCardStatePushService.CardMovedSince"/>): the label push then rewrites the label instead.</item>
    /// <item>A card a live agent session owns is left to that session, and a card queued for an agent does not move into
    /// an active column (the queue would start it).</item>
    /// <item>A card moved into an active column is held from auto-dispatch: the work is happening on the tracker, so no
    /// board agent starts for it. A card leaving an agent's queue for Review is dequeued, as a manual move does.</item>
    /// <item>A board with no column for the label's status keeps the card where it is.</item>
    /// <item>Off for <c>tracker.import_column: active</c>: there the read-side sync places every non-terminal card
    /// from the issue's state on each pass, and the two would move a card back and forth.</item>
    /// </list>
    /// </summary>
    private async Task<int> ApplyExternalStatusAdvancesAsync(
        Board board,
        IssueTrackerConfig config,
        IReadOnlyDictionary<string, ExternalIssueRef> refsByExternalId,
        IReadOnlyList<TrackedIssue> pulledIssues,
        DateTime utcNow,
        List<TrackerSyncChange> changes,
        List<AgentQueueRemoval> queueRemovals,
        CancellationToken ct)
    {
        if (TrackerLandingColumn.TrackerOwnsNonTerminalColumn(config))
            return 0;
        var issuesById = pulledIssues.ToDictionary(i => i.ExternalId, StringComparer.Ordinal);
        var doneRank = TrackerSyncMarkers.StatusProgressRank(TrackerSyncMarkers.StatusLabel(CardStatus.Done));
        var advanced = 0;
        foreach (var issueRef in refsByExternalId.Values)
        {
            var card = issueRef.Card;
            if (!issuesById.TryGetValue(issueRef.ExternalId, out var issue)
                || string.Equals(issue.State, "closed", StringComparison.OrdinalIgnoreCase)
                || card.ArchivedAt is not null
                || card.BoardColumn.IsTerminal
                || card.OwnerSessionId is not null
                || TrackerSyncMarkers.StatusProgressRank(TrackerSyncMarkers.StatusLabel(card.Status)) is not int cardRank)
                continue;

            var ahead = issue.Labels
                .Where(label => !string.IsNullOrWhiteSpace(label))
                .Select(label => (Label: label.Trim().ToLowerInvariant(), Rank: TrackerSyncMarkers.StatusProgressRank(label)))
                .Where(x => x.Rank is int rank && rank > cardRank && rank < doneRank)
                .OrderByDescending(x => x.Rank)
                .Select(x => x.Label)
                .FirstOrDefault();
            if (ahead is null || TrackerSyncMarkers.StatusOfLabel(ahead) is not CardStatus status
                || TrackerCardStatePushService.CardMovedSince(card, issueRef.LastOutboundSyncedAt)
                || !CardStateMachine.CanTransition(card.Status, status))
                continue;

            var column = board.Columns
                .Where(c => c.CardStatus == status && !c.IsTerminal)
                .OrderBy(c => c.ColumnOrder)
                .FirstOrDefault();
            if (column is null || (column.IsActive && card.AssignedAgentId is not null))
                continue;

            CardRevisionLog.AppendMove(card, card.BoardColumnId, card.Status, column,
                $"{issueRef.ExternalKey} is labelled {ahead} on the tracker", CardActor.System(TrackerActor), utcNow);
            card.BoardColumnId = column.Id;
            card.BoardColumn = column;
            card.Status = column.CardStatus;
            card.Position = null;
            card.UpdatedAt = utcNow;
            card.ConcurrencyToken = Guid.NewGuid();
            if (column.IsActive)
                card.StartedAt ??= utcNow;
            // Same write as the move, as CardService does: a tick between two saves could still claim (CARD-0087).
            card.AutoDispatchHeldAt = column.IsActive ? utcNow : null;
            if (await CardLifecycleTransitions.DequeueFinishedCardAsync(_store.ReadOtherQueuedCardsAsync, card, utcNow, ct)
                is { } removal)
                queueRemovals.Add(removal);
            advanced++;
            changes.Add(Change(TrackerSyncChangeKind.MovedFromGitHub, issueRef));
        }

        return advanced;
    }

    /// <summary>CARD-0171: an itemised change, addressed by the card and its tracker key.</summary>
    private static TrackerSyncChange Change(
        TrackerSyncChangeKind kind,
        ExternalIssueRef issueRef,
        IReadOnlyList<string>? added = null,
        IReadOnlyList<string>? removed = null) =>
        new(kind, issueRef.Card.Identifier, issueRef.ExternalKey, issueRef.Url)
        {
            Added = added,
            Removed = removed
        };

    private async Task<int> PullCommentsAsync(
        Board board,
        IBidirectionalIssueTracker tracker,
        IssueTrackerConfig config,
        IReadOnlyDictionary<string, ExternalIssueRef> refsByExternalId,
        DateTime utcNow,
        List<TrackerSyncChange> changes,
        CancellationToken ct)
    {
        var since = board.TrackerCommentsPulledAt is DateTime pulled
            ? pulled.AddSeconds(-60)
            : (DateTime?)null;
        var pullStarted = utcNow;

        IReadOnlyList<TrackedIssueComment> comments;
        try
        {
            comments = await tracker.FetchCommentsSinceAsync(config, since, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Comments pull failed for board {BoardId}", board.Id);
            return 0;
        }

        var inserted = 0;
        foreach (var comment in comments)
        {
            if (string.IsNullOrWhiteSpace(comment.IssueExternalId)
                || !refsByExternalId.TryGetValue(comment.IssueExternalId, out var issueRef))
            {
                continue; // untracked issue / PR comment
            }

            if (TrackerSyncMarkers.TryReadTrailingCommentMarker(comment.Body, out var markerId))
            {
                var origin = await _store.FindCommentAsync(markerId, ct);
                if (origin is not null)
                {
                    origin.ExternalCommentId ??= comment.ExternalCommentId;
                    origin.ExternalUrl ??= comment.Url;
                    continue; // echo closes the link — zero new rows
                }
                // Older content-edit posts used revision IDs instead of discussion IDs.
                if (await _store.ContentEditRevisionExistsAsync(markerId, issueRef.CardId, ct))
                {
                    continue; // legacy generated comment — no row or link to create
                }
                // Unknown marker → fail-open to visible External import below.
            }

            if (TrackerSyncMarkers.TryReadTrailingSystemCommentMarker(comment.Body, out var cardId)
                && cardId == issueRef.CardId)
            {
                continue; // generated card comment echo — zero synthetic CardComment rows
            }

            var exists = await _store.ExternalCommentExistsAsync(comment.ExternalCommentId, ct);
            if (exists)
                continue;

            _store.AddComment(new CardComment
            {
                Id = Guid.NewGuid(),
                CardId = issueRef.CardId,
                Body = comment.Body,
                Author = comment.Author,
                Origin = CardCommentOrigin.External,
                ExternalCommentId = comment.ExternalCommentId,
                ExternalUrl = comment.Url,
                CreatedAt = comment.CreatedAt,
                Card = issueRef.Card
            });
            inserted++;
            changes.Add(Change(TrackerSyncChangeKind.CommentIn, issueRef));
        }

        board.TrackerCommentsPulledAt = pullStarted;
        return inserted;
    }

    private async Task<(int CommentsOut, int LabelsChanged, int StateChanges)> PushOutboundAsync(
        Board board,
        IBidirectionalIssueTracker tracker,
        IssueTrackerConfig config,
        IReadOnlyDictionary<string, ExternalIssueRef> refsByExternalId,
        IReadOnlyList<TrackedIssue> pulledIssues,
        IReadOnlySet<string> seenClosed,
        DateTime utcNow,
        List<TrackerSyncChange> changes,
        List<string> skips,
        List<TrackerPushRefused> refused,
        CancellationToken ct)
    {
        var commentsOut = 0;
        var labelsChanged = 0;
        var stateChanges = 0;
        var issuesByExternalId = pulledIssues.ToDictionary(i => i.ExternalId, StringComparer.Ordinal);

        foreach (var issueRef in refsByExternalId.Values)
        {
            var card = issueRef.Card;
            if (card.ArchivedAt is not null)
                continue;

            // Read before this pass stamps LastOutboundSyncedAt: a card move or reopen after it is a
            // card-originated change that may move the issue's status label backwards.
            var cardChangeWatermark = issueRef.LastOutboundSyncedAt;

            commentsOut += await PushDiscussionCommentsAsync(tracker, config, issueRef, utcNow, changes, ct);

            // CARD-0198/CARD-0199: state before labels and content-edit comments. Either stamps
            // LastOutboundSyncedAt = utcNow, which makes SyncStateAsync's reopen.CreatedAt >
            // LastOutboundSyncedAt gate false for a reopen that belongs to this same pass.
            var state = await _cardStatePush.PushStateAsync(tracker, config, issueRef, utcNow, changes, ct);
            stateChanges += state.Changed;
            // CARD-2870: what follows stamps LastOutboundSyncedAt, and a reopen older than that stamp is never tried again.
            if (state.Failure is not null)
            {
                // CARD-2879: refused, but this run has read that the issue is as the card says. Nothing is left to push.
                var wanted = TrackerCardStatePushService.IsTerminal(card) ? "closed" : "open";
                if (state.Refusal is not null && StateSeen(issueRef.ExternalId) == wanted)
                {
                    TrackerPushRefusal.SetState(issueRef, wanted);
                    await _unitOfWork.SaveAsync(ct);
                    continue;
                }

                // The card keeps its own state until the push works (CARD-2875), so each run has to say that it did not.
                skips.Add($"{issueRef.ExternalKey} not {(TrackerCardStatePushService.IsTerminal(card) ? "closed" : "opened")}: {state.Failure}");
                if (state.Refusal is not null)
                {
                    refused.Add(new TrackerPushRefused(card.Id, state.Refusal));
                    // Saved before a later issue can fail the board. An outage leaves an earlier refusal as it is.
                    if (TrackerPushRefusal.Set(issueRef, state.Refusal, utcNow))
                        await _unitOfWork.SaveAsync(ct);
                }

                continue;
            }

            commentsOut += await PushContentEditCommentsAsync(
                tracker, config, issueRef, cardChangeWatermark, utcNow, changes, ct);

            if (issuesByExternalId.TryGetValue(issueRef.ExternalId, out var current))
                labelsChanged += await _cardStatePush.SyncLabelsAsync(
                    tracker, config, issueRef, current, cardChangeWatermark, utcNow, changes, ct);

            if (issueRef.Origin == ExternalIssueOrigin.AntiphonExport
                && (issueRef.LastOutboundSyncedAt is null || card.UpdatedAt > issueRef.LastOutboundSyncedAt)
                && issuesByExternalId.ContainsKey(issueRef.ExternalId))
            {
                await PushExportTitleBodyAsync(tracker, config, issueRef, ct);
                issueRef.LastOutboundSyncedAt = utcNow;
                // Public now: saved before a later issue can fail, or the next run pushes and announces it again (CARD-2870).
                await _unitOfWork.SaveAsync(CancellationToken.None);
                changes.Add(Change(TrackerSyncChangeKind.ContentPushed, issueRef));
            }
        }

        return (commentsOut, labelsChanged, stateChanges);

        // The list of open issues is the newer of the two reads.
        string? StateSeen(string externalId) =>
            issuesByExternalId.TryGetValue(externalId, out var issue)
                ? TrackerPushRefusal.IsClosed(issue.State) ? "closed" : "open"
                : seenClosed.Contains(externalId) ? "closed" : null;
    }

    private async Task<int> PushDiscussionCommentsAsync(
        IBidirectionalIssueTracker tracker,
        IssueTrackerConfig config,
        ExternalIssueRef issueRef,
        DateTime utcNow,
        List<TrackerSyncChange> changes,
        CancellationToken ct)
    {
        var pending = await _store.LoadPendingOutboundCommentsAsync(issueRef.CardId, ct);

        var posted = 0;
        foreach (var comment in pending)
        {
            var authorPrefix = string.IsNullOrWhiteSpace(comment.Author)
                ? ""
                : $"**{comment.Author}** via Antiphon:\n\n";
            var body = TrackerSyncMarkers.AppendCommentMarker(authorPrefix + comment.Body, comment.Id);

            // Claim-before-post (CARD-0067 shape)
            comment.SyncedAt = utcNow;
            await _unitOfWork.SaveAsync(ct);

            try
            {
                var remote = await tracker.PostCommentAsync(config, issueRef.ExternalId, body, ct);
                comment.ExternalCommentId = remote.ExternalCommentId;
                comment.ExternalUrl = remote.Url;
                posted++;
                changes.Add(Change(TrackerSyncChangeKind.CommentOut, issueRef));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                comment.SyncedAt = null;
                await _unitOfWork.SaveAsync(ct);
                _logger.LogWarning(ex, "Outbound comment {CommentId} failed for {ExternalId}", comment.Id, issueRef.ExternalId);
            }
        }

        return posted;
    }

    private async Task<int> PushContentEditCommentsAsync(
        IBidirectionalIssueTracker tracker,
        IssueTrackerConfig config,
        ExternalIssueRef issueRef,
        DateTime? cardChangeWatermark,
        DateTime utcNow,
        List<TrackerSyncChange> changes,
        CancellationToken ct)
    {
        if (issueRef.Origin != ExternalIssueOrigin.ExternalImport)
            return 0;

        var card = issueRef.Card;
        var edits = card.Revisions
            .Where(r => r.Kind == CardRevisionKind.ContentEdit
                        && r.RevisionNumber > issueRef.LastRevisionSynced
                        && !string.Equals(r.EditedBy, TrackerActor, StringComparison.Ordinal))
            .OrderBy(r => r.RevisionNumber)
            .ToList();

        if (edits.Count == 0)
            return 0;

        // CARD-2866: each comment is public once it is posted, so its cursor is saved before the next call can fail, even
        // when the caller gave up meanwhile; what the pull left pending goes before the first one. The stamp waits: a label
        // push that has to be repeated must still find the card's own move newer than the last sync.
        var stamp = issueRef.LastOutboundSyncedAt;
        issueRef.LastOutboundSyncedAt = cardChangeWatermark;
        await _unitOfWork.SaveAsync(ct);

        var posted = 0;
        foreach (var edit in edits)
        {
            var body =
                $"Antiphon content edit by {edit.EditedBy ?? "unknown"}"
                + (string.IsNullOrWhiteSpace(edit.Reason) ? "" : $": {edit.Reason}")
                + "\n\n"
                + $"**Title:** {card.Title}\n\n{card.Description}\n\n"
                + "_The issue body remains authoritative on this import-origin link._";
            var marked = TrackerSyncMarkers.AppendSystemCommentMarker(body, issueRef.CardId);
            try
            {
                await tracker.PostCommentAsync(config, issueRef.ExternalId, marked, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Content-edit comment failed for {ExternalId}", issueRef.ExternalId);
                issueRef.LastOutboundSyncedAt = stamp;
                return posted;
            }

            issueRef.LastRevisionSynced = edit.RevisionNumber;
            await _unitOfWork.SaveAsync(CancellationToken.None);
            posted++;
            changes.Add(Change(TrackerSyncChangeKind.CommentOut, issueRef));
        }

        issueRef.LastOutboundSyncedAt = utcNow;
        return posted;
    }

    private static async Task PushExportTitleBodyAsync(
        IBidirectionalIssueTracker tracker,
        IssueTrackerConfig config,
        ExternalIssueRef issueRef,
        CancellationToken ct)
    {
        // Title/body PATCH for export-origin uses ReplaceLabelsAsync's PATCH path shape —
        // dedicated title/body update via SetState is wrong. Use CreateIssue-style PATCH:
        // GitHubIssuesTracker has no dedicated UpdateIssue; ReplaceLabelsAsync patches the issue.
        // For title/body we post a labels-preserving replace is insufficient. Use PostComment? No —
        // plan says PATCH title/body. Extend with a minimal labels-preserving call via ReplaceLabels
        // is wrong. Call SetState is wrong.
        // Practical approach: PostComment is not right. Add UpdateIssueAsync or reuse ReplaceLabels
        // with a new method. GitHubIssuesTracker.ReplaceLabelsAsync already PATCHes the issue —
        // add UpdateIssueContentAsync.
        await tracker.UpdateIssueContentAsync(config, issueRef.ExternalId, issueRef.Card.Title, issueRef.Card.Description, ct);
    }

    private async Task<int> CreateMissingIssuesAsync(
        Board board,
        IBidirectionalIssueTracker tracker,
        IssueTrackerConfig config,
        IReadOnlyList<TrackedIssue> pulledIssues,
        bool incompleteList,
        DateTime utcNow,
        List<TrackerSyncChange> changes,
        List<string> skips,
        CancellationToken ct)
    {
        var watermark = ResolveExportWatermark(board, config);
        if (watermark is null)
            return 0;

        var cardsById = board.Cards.ToDictionary(c => c.Id);
        var linkedIssueIds = board.Cards.Where(c => c.ExternalIssueRef is not null)
            .Select(c => c.ExternalIssueRef!.ExternalId).ToHashSet(StringComparer.Ordinal);
        var ambiguousCards = new HashSet<Guid>();
        if (StageMarkedLinks(pulledIssues, cardsById, linkedIssueIds, ambiguousCards, config.Kind, utcNow))
            await _unitOfWork.SaveAsync(ct);
        if (incompleteList)
            return 0;

        var candidates = board.Cards.Where(c => c.ArchivedAt is null
                && !c.BoardColumn.IsTerminal
                && c.Status is not (CardStatus.Done or CardStatus.Canceled)
                && c.ExternalIssueRef is null
                && c.CreatedAt >= watermark.Value)
            .ToArray();
        if (candidates.Length == 0)
            return 0;

        var attempted = await _store.ReadIssueCreationAttemptsAsync(candidates.Select(c => c.Id).ToArray(), ct);
        if (attempted.Count > 0)
        {
            var failure = await RecoverIssueCreationsAsync(
                tracker, config, cardsById, linkedIssueIds, attempted, ambiguousCards, utcNow, ct);
            if (failure is not null)
            {
                skips.Add($"{failure} GitHub issue creation skipped for this run.");
                return 0;
            }
        }

        var creates = 0;
        foreach (var card in candidates)
        {
            if (card.ExternalIssueRef is not null)
                continue;
            if (ambiguousCards.Contains(card.Id))
            {
                skips.Add($"{card.Identifier}: Several GitHub issues carry this card's marker. Issue creation skipped.");
                continue;
            }
            // utcNow was read before the lists: what is older than the wait here had its request long before them.
            if (attempted.Contains(card.Id)
                && !await _store.ReleaseIssueCreationAttemptAsync(card.Id, utcNow - IssueCreationWait, ct))
            {
                skips.Add($"{card.Identifier}: An earlier GitHub issue creation is unconfirmed. No matching issue marker was found. "
                    + $"A sync tries again {IssueCreationWait.TotalMinutes:0} minutes after that attempt.");
                continue;
            }

            var labels = BoardService.ParseLabels(card.LabelsJson)
                .Where(l => !CardDiagnosisLabels.IsDiagnosisLabel(l))
                .ToList();
            labels.Add(TrackerSyncMarkers.StatusLabel(card.Status));
            if (TrackerSyncMarkers.PriorityLabel(card.Importance) is { } p)
                labels.Add(p);

            var body = TrackerSyncMarkers.AppendCardMarkerFooter(
                card.Description, card.Id, card.Identifier, boardLink: null);
            _store.AddIssueCreationAttempt(card, _timeProvider.GetUtcNow().UtcDateTime);
            await _unitOfWork.SaveAsync(ct);

            TrackedIssue created;
            try
            {
                created = await tracker.CreateIssueAsync(config, card.Title, body, labels, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                skips.Add($"{card.Identifier}: GitHub issue creation could not be confirmed. {ex.Message}");
                if (ex is OperationCanceledException)
                    throw;

                _logger.LogWarning(ex, "Create issue failed for card {CardId}", card.Id);
                continue;
            }

            var issueRef = StageExportLink(card, created, config.Kind, utcNow);
            // The issue is public: its link is saved before the next call can fail (CARD-2866).
            await _unitOfWork.SaveAsync(CancellationToken.None);
            creates++;
            changes.Add(Change(TrackerSyncChangeKind.Created, issueRef));
        }

        return creates;
    }

    private async Task<string?> RecoverIssueCreationsAsync(
        IBidirectionalIssueTracker tracker,
        IssueTrackerConfig config,
        IReadOnlyDictionary<Guid, Card> cardsById,
        HashSet<string> linkedIssueIds,
        HashSet<Guid> attempted,
        HashSet<Guid> ambiguousCards,
        DateTime utcNow,
        CancellationToken ct)
    {
        IReadOnlyList<TrackedIssue> issues;
        try
        {
            // An issue can be closed between the POST and the next sync, outside the board's active states.
            issues = await tracker.FetchByStatesAsync(config, ["all"], ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "GitHub issue creation recovery list failed");
            return ex is IssueListIncompleteException ? ex.Message : "GitHub issue creation recovery list failed.";
        }

        // GitHub lists the newest issues first, so the page limit leaves out only issues far older than the attempt.
        var pending = attempted.ToDictionary(id => id, id => cardsById[id]);
        if (StageMarkedLinks(issues, pending, linkedIssueIds, ambiguousCards, config.Kind, utcNow))
            await _unitOfWork.SaveAsync(ct);
        return null;
    }

    private bool StageMarkedLinks(
        IReadOnlyList<TrackedIssue> issues,
        IReadOnlyDictionary<Guid, Card> cards,
        HashSet<string> linkedIssueIds,
        HashSet<Guid> ambiguousCards,
        TrackerKind kind,
        DateTime utcNow)
    {
        var matches = new Dictionary<Guid, TrackedIssue?>();
        foreach (var issue in issues)
        {
            if (linkedIssueIds.Contains(issue.ExternalId)
                || !TrackerSyncMarkers.TryReadCardMarker(issue.Description, out var cardId)
                || !cards.TryGetValue(cardId, out var card)
                || card.ExternalIssueRef is not null)
                continue;

            // Conflicting markers cannot establish which issue to link.
            if (!matches.TryAdd(cardId, issue) && matches[cardId]?.ExternalId != issue.ExternalId)
                matches[cardId] = null;
        }

        var linked = false;
        foreach (var (cardId, issue) in matches)
        {
            if (issue is null)
            {
                ambiguousCards.Add(cardId);
                continue;
            }

            linkedIssueIds.Add(issue.ExternalId);
            StageExportLink(cards[cardId], issue, kind, utcNow);
            linked = true;
        }

        return linked;
    }

    private ExternalIssueRef StageExportLink(Card card, TrackedIssue issue, TrackerKind kind, DateTime utcNow)
    {
        var linked = new ExternalIssueRef
        {
            Id = Guid.NewGuid(),
            CardId = card.Id,
            TrackerKind = kind,
            ExternalId = issue.ExternalId,
            ExternalKey = issue.ExternalKey,
            Url = issue.Url,
            RawPayloadJson = string.IsNullOrWhiteSpace(issue.RawPayloadJson) ? "{}" : issue.RawPayloadJson,
            LastSyncedAt = utcNow,
            Origin = ExternalIssueOrigin.AntiphonExport,
            LastKnownExternalState = issue.State,
            LastRevisionSynced = card.RevisionCount,
            LastOutboundSyncedAt = utcNow,
            Card = card
        };
        card.ExternalIssueRef = linked;
        _store.AddExternalIssueRef(linked);
        return linked;
    }

    private static bool IsSyncOutCreateEnabled(IssueTrackerConfig config) =>
        config.Options.TryGetValue("sync_out_create", out var raw)
        && bool.TryParse(raw, out var enabled)
        && enabled;

    private static DateTime? ResolveExportWatermark(Board board, IssueTrackerConfig config)
    {
        if (config.Options.TryGetValue("export_since", out var raw)
            && DateTime.TryParse(raw, null, System.Globalization.DateTimeStyles.RoundtripKind, out var since))
        {
            return DateTime.SpecifyKind(since, DateTimeKind.Utc);
        }

        return board.TrackerActivatedAt;
    }
}
