using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// The read half of the external tracker sync. CARD-1729 Phase 9: the tracked reads and adds go through
/// <see cref="IExternalTrackerSyncStore"/> and the save through <see cref="IUnitOfWork"/>.
/// </summary>
public sealed partial class ExternalTrackerSyncService
{
    private readonly IExternalTrackerSyncStore _store;
    private readonly IUnitOfWork _work;
    private readonly IGitHubReviewPickupStore? _pickups;
    private readonly TrackerTokenResolver? _tokens;
    private readonly IServiceProvider? _services;
    private readonly IReadOnlyDictionary<TrackerKind, IIssueTracker> _trackers;
    private readonly IEventBus _eventBus;
    private readonly ILogger<ExternalTrackerSyncService> _logger;
    // CARD-0738. Null in harnesses; production DI always supplies it.
    private readonly CardTaskSettlement? _taskSettlement;

    // The self-reported author on revisions this service writes: a tracker-driven move is nobody's
    // decision on this side of the sync, and a history that attributed it to a person would lie.
    private const string TrackerActor = "external-tracker";

    /// <summary>CARD-2882: linked issues read by number in one run, after the list. The rest stay as they are.</summary>
    internal const int MaxLinkedReadsPerRun = 50;

    // Queue removals accumulated while reconciling boards; published after SyncAsync's save.
    private readonly List<AgentQueueRemoval> _pendingQueueRemovals = [];
    // CARD-0738. Terminal landings accumulated beside the queue removals and settled after the save.
    private readonly List<CardClosure> _pendingClosures = [];

    public ExternalTrackerSyncService(
        IExternalTrackerSyncStore store,
        IUnitOfWork work,
        IEnumerable<IIssueTracker> trackers,
        IEventBus eventBus,
        ILogger<ExternalTrackerSyncService> logger,
        CardTaskSettlement? taskSettlement = null,
        IGitHubReviewPickupStore? pickups = null,
        TrackerTokenResolver? tokens = null,
        IServiceProvider? services = null)
    {
        _store = store;
        _pickups = pickups;
        _tokens = tokens;
        _services = services;
        _work = work;
        _trackers = trackers.ToDictionary(t => t.Kind);
        _eventBus = eventBus;
        _logger = logger;
        _taskSettlement = taskSettlement;
    }

    public Task<int> SyncAsync(DateTime utcNow, CancellationToken ct) =>
        SyncAsync(utcNow, boardId: null, ct);

    /// <summary>
    /// Read-only issue upsert. When <paramref name="boardId"/> is set, only that board is synced
    /// (CARD-0166 bidirectional pass scopes the read half to the boards it is about to write).
    /// </summary>
    public Task<int> SyncAsync(DateTime utcNow, Guid? boardId, CancellationToken ct) =>
        SyncAsync(utcNow, boardId, seen: null, ct);

    /// <param name="seen">Receives what this read found out about the linked issues (CARD-2879).</param>
    public async Task<int> SyncAsync(DateTime utcNow, Guid? boardId, SeenIssues? seen, CancellationToken ct)
    {
        var boards = await _store.ListTrackerBoardsAsync(boardId, ct);

        if (boards.Count == 0)
            return 0;

        var cache = new TrackerCache();
        var changedBoardIds = new HashSet<Guid>();
        var syncedIssues = 0;
        _pendingQueueRemovals.Clear();
        _pendingClosures.Clear();

        foreach (var board in boards)
        {
            if (!IssueTrackerConfigParser.TryParse(board, out var config, out var error) || config is null)
            {
                _logger.LogDebug(
                    "Skipping tracker sync for board {BoardId}: {Reason}",
                    board.Id,
                    error ?? "tracker config unavailable");
                continue;
            }

            if (!_trackers.TryGetValue(config.Kind, out var tracker))
            {
                _logger.LogWarning(
                    "Skipping tracker sync for board {BoardId}: no tracker adapter registered for {TrackerKind}",
                    board.Id,
                    config.Kind);
                continue;
            }

            IReadOnlyList<TrackedIssue> issues;
            try
            {
                issues = await cache.FetchCandidatesAsync(tracker, config, ct);
                if (tracker.ListLimitNotice is { Length: > 0 } limit)
                {
                    if (seen is not null)
                        seen.IncompleteCandidateList = limit;
                    _logger.LogWarning("Tracker sync for board {BoardId}: {Notice}", board.Id, limit);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Tracker sync failed for board {BoardId}", board.Id);
                if (seen is not null)
                {
                    seen.CandidateListFailed = true;
                    if (ex is IssueListIncompleteException)
                        seen.IncompleteCandidateList = ex.Message;
                }
                continue;
            }

            var blockedIssueIds = await ResolveBlockedIssueIdsAsync(board.Id, tracker, config, cache, issues, ct);
            if (await UpsertIssuesAsync(board, config, issues, blockedIssueIds, utcNow, false, ct))
                changedBoardIds.Add(board.Id);
            if (await ReconcileStaleIssuesAsync(board, tracker, config, cache, issues, utcNow, seen, ct))
                changedBoardIds.Add(board.Id);

            syncedIssues += issues.Count;
        }

        if (changedBoardIds.Count == 0)
            return syncedIssues;

        try
        {
            await _work.SaveAsync(ct);
        }
        catch (Exception ex) when (_store.IsSaveFailure(ex))
        {
            // Lost race against a concurrent manual create on the same board: the unique index
            // is the arbiter. Log the constraint name (never paraphrase a DB failure) and
            // return — the next tick re-reads and re-allocates. No retry loop inside the tick.
            _logger.LogWarning(
                ex,
                "Tracker sync save failed ({Detail}); next tick will retry",
                _store.DescribeSaveFailure(ex));
            _work.Discard();
            _pendingQueueRemovals.Clear();
            _pendingClosures.Clear();
            return syncedIssues;
        }

        foreach (var changedBoardId in changedBoardIds)
            await _eventBus.PublishToAllAsync("BoardChanged", new { boardId = changedBoardId }, ct);
        foreach (var queueRemoval in _pendingQueueRemovals)
            await CardLifecycleTransitions.PublishQueueRemovalAsync(_eventBus, queueRemoval, ct);
        if (_taskSettlement is not null)
        {
            foreach (var closure in _pendingClosures)
                await _taskSettlement.SettleClosedCardAsync(closure, ct);
        }

        _pendingClosures.Clear();
        return syncedIssues;
    }

    private async Task<bool> UpsertIssuesAsync(
        Board board,
        IssueTrackerConfig config,
        IReadOnlyList<TrackedIssue> issues,
        IReadOnlySet<string> blockedIssueIds,
        DateTime utcNow,
        bool pickup,
        CancellationToken ct)
    {
        if (issues.Count == 0)
            return false;

        var trackerKind = config.Kind;
        var ownsNonTerminal = TrackerLandingColumn.TrackerOwnsNonTerminalColumn(config);
        var landingColumn = TrackerLandingColumn.Resolve(board, config);
        if (landingColumn is null)
            return false;
        var blockedColumn = ownsNonTerminal
            ? board.Columns
                .OrderBy(c => c.ColumnOrder)
                .FirstOrDefault(c => !c.IsActive && !c.IsTerminal)
            : null;

        var externalIds = issues.Select(i => i.ExternalId).ToList();
        var existingRefs = await _store.MapRefsAsync(trackerKind, externalIds, ct);

        var changed = false;
        CardIdentifierAllocator? allocator = null;
        foreach (var issue in issues)
        {
            if (string.IsNullOrWhiteSpace(issue.ExternalId) || string.IsNullOrWhiteSpace(issue.ExternalKey))
                continue;
            var isBlocked = blockedIssueIds.Contains(issue.ExternalId);
            if (ownsNonTerminal && isBlocked && blockedColumn is null)
            {
                _logger.LogWarning(
                    "Skipping blocked external issue {ExternalId} for board {BoardId}: no non-active waiting column exists",
                    issue.ExternalId,
                    board.Id);
                continue;
            }

            var targetColumn = ownsNonTerminal && isBlocked ? blockedColumn! : landingColumn;

            if (existingRefs.TryGetValue(issue.ExternalId, out var existingRef))
            {
                if (pickup) continue; // Concurrent import. Retry from a fresh link on the next pass.
                if (existingRef.Card.BoardId != board.Id)
                {
                    _logger.LogWarning(
                        "External issue {ExternalId} from {TrackerKind} is already linked to a different board",
                        issue.ExternalId,
                        trackerKind);
                    continue;
                }

                var wasTerminal = existingRef.Card.BoardColumn.IsTerminal;
                if (UpdateExisting(existingRef, targetColumn, issue, isBlocked, ownsNonTerminal, utcNow, config.OperatorLogins))
                {
                    changed = true;
                    if (!wasTerminal && existingRef.Card.BoardColumn.IsTerminal)
                        RememberClosure(existingRef.Card, utcNow);
                    // Self-guarding: only acts if the tracker state landed the card in
                    // Review/Done/Canceled (possible when a board maps its active column oddly).
                    var upsertQueueRemoval = await CardLifecycleTransitions.DequeueFinishedCardAsync(
                        _store.ReadOtherQueuedCardsAsync, existingRef.Card, utcNow, ct);
                    if (upsertQueueRemoval is not null)
                        _pendingQueueRemovals.Add(upsertQueueRemoval);
                }

                continue;
            }

            // CARD-0166: an issue whose body already carries an Antiphon card marker for an
            // unlinked card on this board is a create-phase orphan, not a fresh import. Link it
            // instead of spawning a duplicate card.
            if (!pickup && TrackerSyncMarkers.TryReadCardMarker(issue.Description, out var markedCardId))
            {
                var existingCard = board.Cards.FirstOrDefault(c => c.Id == markedCardId && c.ExternalIssueRef is null);
                if (existingCard is null)
                {
                    var alreadyLinked = await _store.IsCardLinkedAsync(markedCardId, ct);
                    if (!alreadyLinked)
                    {
                        existingCard = await _store.FindBoardCardAsync(markedCardId, board.Id, ct);
                    }
                }
                if (existingCard is not null && existingCard.ExternalIssueRef is null)
                {
                    var linkedAuthor = NormalizeAuthor(issue.Author);
                    var linked = new ExternalIssueRef
                    {
                        Id = Guid.NewGuid(),
                        CardId = existingCard.Id,
                        TrackerKind = trackerKind,
                        ExternalId = issue.ExternalId,
                        ExternalKey = issue.ExternalKey,
                        Url = issue.Url,
                        RawPayloadJson = string.IsNullOrWhiteSpace(issue.RawPayloadJson) ? "{}" : issue.RawPayloadJson,
                        LastSyncedAt = utcNow,
                        Origin = ExternalIssueOrigin.AntiphonExport,
                        LastKnownExternalState = string.Equals(issue.State, "closed", StringComparison.OrdinalIgnoreCase)
                            ? "closed"
                            : "open",
                        LastRevisionSynced = existingCard.RevisionCount,
                        LastOutboundSyncedAt = utcNow,
                        Author = linkedAuthor,
                        AuthorIsOperator = JudgeAuthorIsOperator(linkedAuthor, config.OperatorLogins),
                        Card = existingCard
                    };
                    existingCard.ExternalIssueRef = linked;
                    _store.AddExternalIssueRef(linked);
                    existingRefs[issue.ExternalId] = linked;
                    changed = true;
                    continue;
                }
            }

            allocator ??= await CardIdentifierAllocator.ForBoardAsync(_store.Identifiers, board.Id, ct);
            var author = NormalizeAuthor(issue.Author);
            var authorIsOperator = JudgeAuthorIsOperator(author, config.OperatorLogins);
            var card = new Card
            {
                Id = Guid.NewGuid(),
                BoardId = board.Id,
                BoardColumnId = targetColumn.Id,
                Identifier = allocator.Next(),
                Title = issue.Title.Trim(),
                Description = issue.Description.Trim(),
                Importance = CardRanking.FromTrackedIssue(issue.Priority, authorIsOperator),
                ImportanceProvenance = CardImportanceProvenance.Auto,
                LabelsJson = BoardService.SerializeLabels(
                    TrackerSyncMarkers.StripManagedLabels(issue.Labels)),
                Status = targetColumn.CardStatus,
                ConcurrencyToken = Guid.NewGuid(),
                CreatedAt = utcNow,
                UpdatedAt = utcNow,
                Board = board,
                BoardColumn = targetColumn
            };
            var externalRef = new ExternalIssueRef
            {
                Id = Guid.NewGuid(),
                CardId = card.Id,
                TrackerKind = trackerKind,
                ExternalId = issue.ExternalId,
                ExternalKey = issue.ExternalKey,
                Url = issue.Url,
                RawPayloadJson = string.IsNullOrWhiteSpace(issue.RawPayloadJson) ? "{}" : issue.RawPayloadJson,
                LastSyncedAt = utcNow,
                Origin = ExternalIssueOrigin.ExternalImport,
                LastKnownExternalState = string.Equals(issue.State, "closed", StringComparison.OrdinalIgnoreCase)
                    ? "closed"
                    : "open",
                LastRevisionSynced = 0,
                Author = author,
                AuthorIsOperator = authorIsOperator,
                Card = card
            };
            card.ExternalIssueRef = externalRef;
            board.Cards.Add(card);
            _store.AddCard(card);
            _store.AddExternalIssueRef(externalRef);
            changed = true;
        }

        if (changed)
            board.UpdatedAt = utcNow;

        return changed;
    }

    private static bool UpdateExisting(
        ExternalIssueRef externalRef,
        BoardColumn targetColumn,
        TrackedIssue issue,
        bool isBlocked,
        bool trackerOwnsNonTerminalColumn,
        DateTime utcNow,
        IReadOnlyList<string>? operatorLogins)
    {
        var card = externalRef.Card;
        var changed = false;
        // CARD-0166 decision 11: export-origin cards are Antiphon-authoritative for
        // title/body/free-form labels/priority — IN skips those fields.
        var importAuthoritative = externalRef.Origin != ExternalIssueOrigin.AntiphonExport;

        ApplyAuthor(externalRef, issue, operatorLogins, ref changed);

        if (importAuthoritative)
        {
            var title = issue.Title.Trim();
            var titleChanged = card.Title != title;

            var description = issue.Description.Trim();
            var descriptionChanged = card.Description != description;

            // Strip managed status:*/priority:* so card labels never accumulate sync-owned prefixes.
            // Diagnosis labels (complexity:/ui:) are Antiphon-local: union them back on so an
            // import cannot erase a diagnose-seat write (CARD-0352 S4).
            var labelsJson = BoardService.SerializeLabels(
                UnionDiagnosisLabels(
                    TrackerSyncMarkers.StripManagedLabels(issue.Labels),
                    BoardService.ParseLabels(card.LabelsJson)));
            var labelsChanged = card.LabelsJson != labelsJson;

            var importedImportance = CardRanking.FromTrackedIssue(issue.Priority, externalRef.AuthorIsOperator);
            var importanceChanged = card.ImportanceProvenance != CardImportanceProvenance.Human
                && card.Importance != importedImportance;

            if (titleChanged || descriptionChanged || labelsChanged || importanceChanged)
            {
                var fields = new List<string>(4);
                if (titleChanged) fields.Add("title");
                if (descriptionChanged) fields.Add("description");
                if (labelsChanged) fields.Add("labels");
                if (importanceChanged) fields.Add("importance");
                CardRevisionLog.AppendContentEdit(
                    card,
                    $"External tracker {issue.ExternalKey} changed: {string.Join(", ", fields)}.",
                    CardActor.System(TrackerActor),
                    utcNow);

                if (titleChanged)
                    card.Title = title;
                if (descriptionChanged)
                    card.Description = description;
                if (labelsChanged)
                    card.LabelsJson = labelsJson;
                if (importanceChanged)
                {
                    card.Importance = importedImportance;
                    card.Position = null;
                }
                changed = true;
            }
        }

        if (externalRef.ExternalKey != issue.ExternalKey)
        {
            externalRef.ExternalKey = issue.ExternalKey;
            changed = true;
        }

        if (externalRef.Url != issue.Url)
        {
            externalRef.Url = issue.Url;
            changed = true;
        }

        var rawPayload = string.IsNullOrWhiteSpace(issue.RawPayloadJson) ? "{}" : issue.RawPayloadJson;
        if (externalRef.RawPayloadJson != rawPayload)
        {
            externalRef.RawPayloadJson = rawPayload;
            changed = true;
        }

        var shouldMoveForTrackerState = trackerOwnsNonTerminalColumn
            && card.OwnerSessionId is null
            && !card.BoardColumn.IsTerminal
            && card.BoardColumnId != targetColumn.Id;
        if (shouldMoveForTrackerState)
        {
            CardRevisionLog.AppendMove(
                card,
                card.BoardColumnId,
                card.Status,
                targetColumn,
                reason: $"External tracker state '{issue.State.Trim()}' maps to this column.",
                movedBy: CardActor.System(TrackerActor),
                utcNow);
            card.BoardColumnId = targetColumn.Id;
            card.BoardColumn = targetColumn;
            card.Status = targetColumn.CardStatus;
            card.Position = null;
            card.CompletedAt = null;
            card.TerminalReason = isBlocked ? "External tracker blockers are not terminal." : null;
            changed = true;
        }
        else if (trackerOwnsNonTerminalColumn
            && !isBlocked
            && card.TerminalReason == "External tracker blockers are not terminal.")
        {
            card.TerminalReason = null;
            changed = true;
        }

        // Keep the external state cursor honest for the bidirectional pass — but do NOT advance
        // closed→open here when the card is still terminal: that cursor-proven reopen is handled
        // by TrackerBidirectionalSyncService.ApplyExternalReopens (CARD-0166 §8).
        var normalizedState = string.Equals(issue.State, "closed", StringComparison.OrdinalIgnoreCase)
            ? "closed"
            : "open";
        var deferOpenCursor = normalizedState == "open"
            && string.Equals(externalRef.LastKnownExternalState, "closed", StringComparison.OrdinalIgnoreCase)
            && (card.BoardColumn.IsTerminal || card.Status is CardStatus.Done or CardStatus.Canceled);
        if (!deferOpenCursor)
            changed |= TrackerPushRefusal.SetState(externalRef, normalizedState);

        externalRef.LastSyncedAt = utcNow;
        if (changed)
        {
            card.UpdatedAt = utcNow;
            card.ConcurrencyToken = Guid.NewGuid();
        }

        return changed;
    }

    /// <summary>
    /// Imported free-form labels plus the card's current diagnosis pair. Diagnosis labels on the
    /// issue are dropped (they are Antiphon-local) so a GitHub tag cannot overwrite the seat.
    /// </summary>
    internal static IReadOnlyList<string> UnionDiagnosisLabels(
        IEnumerable<string> imported,
        IEnumerable<string> existingCardLabels)
    {
        var topics = imported
            .Where(l => !CardDiagnosisLabels.IsDiagnosisLabel(l))
            .Select(l => l.Trim())
            .Where(l => l.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var diagnosis = existingCardLabels
            .Where(CardDiagnosisLabels.IsDiagnosisLabel)
            .Select(l => l.Trim())
            .ToList();
        topics.AddRange(diagnosis);
        return topics;
    }

    private static void ApplyAuthor(
        ExternalIssueRef externalRef,
        TrackedIssue issue,
        IReadOnlyList<string>? operatorLogins,
        ref bool changed)
    {
        var author = NormalizeAuthor(issue.Author);
        if (!string.Equals(externalRef.Author, author, StringComparison.Ordinal))
        {
            externalRef.Author = author;
            changed = true;
        }

        var judged = JudgeAuthorIsOperator(author, operatorLogins);
        if (externalRef.AuthorIsOperator != judged)
        {
            externalRef.AuthorIsOperator = judged;
            changed = true;
        }
    }

    internal static bool? JudgeAuthorIsOperator(string? author, IReadOnlyList<string>? operatorLogins)
    {
        if (operatorLogins is null || operatorLogins.Count == 0)
            return null;

        if (string.IsNullOrWhiteSpace(author))
            return false;

        var normalized = NormalizeLogin(author);
        foreach (var login in operatorLogins)
        {
            if (string.IsNullOrWhiteSpace(login))
                continue;
            if (string.Equals(NormalizeLogin(login), normalized, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static string? NormalizeAuthor(string? author) =>
        string.IsNullOrWhiteSpace(author) ? null : author.Trim();

    private static string NormalizeLogin(string login) => login.Trim().TrimStart('@');

    private async Task<IReadOnlySet<string>> ResolveBlockedIssueIdsAsync(
        Guid boardId,
        IIssueTracker tracker,
        IssueTrackerConfig config,
        TrackerCache cache,
        IReadOnlyList<TrackedIssue> issues,
        CancellationToken ct)
    {
        var blockerIds = issues
            .SelectMany(issue => issue.BlockedByExternalIds)
            .Select(id => id.Trim())
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (blockerIds.Count == 0)
            return new HashSet<string>(StringComparer.Ordinal);

        IReadOnlyList<TrackedIssue> blockers;
        try
        {
            blockers = await cache.FetchByIdsAsync(tracker, config, blockerIds, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Tracker blocker lookup failed for board {BoardId}", boardId);
            return issues
                .Where(issue => issue.BlockedByExternalIds.Count > 0)
                .Select(issue => issue.ExternalId)
                .ToHashSet(StringComparer.Ordinal);
        }

        var blockerStates = blockers
            .Where(blocker => !string.IsNullOrWhiteSpace(blocker.ExternalId))
            .GroupBy(blocker => blocker.ExternalId, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group.First().State,
                StringComparer.Ordinal);
        var activeStates = ActiveStateSet(config);
        var blockedIssueIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var issue in issues)
        {
            foreach (var blockerId in issue.BlockedByExternalIds)
            {
                var normalizedBlockerId = blockerId.Trim();
                if (string.IsNullOrWhiteSpace(normalizedBlockerId)
                    || !blockerStates.TryGetValue(normalizedBlockerId, out var blockerState)
                    || activeStates.Contains(blockerState.Trim()))
                {
                    blockedIssueIds.Add(issue.ExternalId);
                    break;
                }
            }
        }

        return blockedIssueIds;
    }

    private async Task<bool> ReconcileStaleIssuesAsync(
        Board board,
        IIssueTracker tracker,
        IssueTrackerConfig config,
        TrackerCache cache,
        IReadOnlyList<TrackedIssue> activeIssues,
        DateTime utcNow,
        SeenIssues? seen,
        CancellationToken ct)
    {
        var activeExternalIds = activeIssues
            .Select(issue => issue.ExternalId)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .ToHashSet(StringComparer.Ordinal);
        var staleRefs = await _store.ListStaleRefsAsync(config.Kind, board.Id, activeExternalIds, ct);
        if (staleRefs.Count == 0)
            return false;

        IReadOnlyList<ExternalIssueRef> reading = staleRefs;
        var deferred = false;
        if (config.Kind == TrackerKind.GitHubIssues && staleRefs.Count > MaxLinkedReadsPerRun)
        {
            // What is closed on both sides comes last: a read finds nothing to do there, and a board collects hundreds of them.
            reading = staleRefs
                .OrderBy(IsFinished)
                .ThenBy(issueRef => issueRef.LastSyncedAt)
                .ThenBy(issueRef => issueRef.ExternalId, StringComparer.Ordinal)
                .Take(MaxLinkedReadsPerRun)
                .ToList();
            deferred = true;
            var left = staleRefs.Except(reading).Count(issueRef => !IsFinished(issueRef));
            if (left > 0)
            {
                var notice = left == 1
                    ? $"GitHub linked-issue reads stopped at {MaxLinkedReadsPerRun} this run. 1 linked issue was not read and was left as it is."
                    : $"GitHub linked-issue reads stopped at {MaxLinkedReadsPerRun} this run. {left} linked issues were not read and were left as they are.";
                seen?.Notices.Add(notice);
                _logger.LogWarning("Tracker sync for board {BoardId}: {Notice}", board.Id, notice);
            }
        }

        TrackedIssueLookup lookup;
        try
        {
            lookup = await cache.LookUpByIdsAsync(
                tracker,
                config,
                reading.Select(r => r.ExternalId).ToList(),
                ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Tracker stale issue reconciliation failed for board {BoardId}", board.Id);
            return false;
        }

        // CARD-2879: that an issue is gone says nothing about the work, so its card stays as it is.
        var goneIds = lookup.Gone.Select(issue => issue.ExternalId).ToHashSet(StringComparer.Ordinal);
        seen?.Gone.AddRange(lookup.Gone);
        var finished = reading.Where(IsFinished).Select(r => r.ExternalId).ToHashSet(StringComparer.Ordinal);
        var missed = lookup.Gone.Where(issue => !finished.Contains(issue.ExternalId)).ToList();
        if (missed.Count > 0)
            _logger.LogWarning(
                "Tracker sync skipped {Count} linked issues of board {BoardId} that are gone: {Issues}",
                missed.Count, board.Id, string.Join("; ", missed.Select(issue => $"{issue.ExternalId} {issue.Reason}")));

        var currentByExternalId = lookup.Issues
            .Where(issue => !string.IsNullOrWhiteSpace(issue.ExternalId))
            .GroupBy(issue => issue.ExternalId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        seen?.Closed.UnionWith(currentByExternalId.Values.Where(i => TrackerPushRefusal.IsClosed(i.State)).Select(i => i.ExternalId));
        var activeStates = ActiveStateSet(config);
        var terminalColumn = board.Columns
            .OrderBy(c => c.ColumnOrder)
            .FirstOrDefault(c => c.IsTerminal);
        if (terminalColumn is null)
            return false;

        var changed = false;
        foreach (var staleRef in reading)
        {
            if (deferred)
            {
                // The next run starts with the issues this one left, which are now the oldest.
                staleRef.LastSyncedAt = utcNow;
                changed = true;
            }

            if (goneIds.Contains(staleRef.ExternalId))
            {
                changed |= TrackerPushRefusal.Clear(staleRef);
                continue;
            }

            if (currentByExternalId.TryGetValue(staleRef.ExternalId, out var current)
                && activeStates.Contains(current.State.Trim()))
            {
                // CARD-2879: open, though the list of active issues, which has an end, does not show it. No push is left to open it.
                if (!TrackerCardStatePushService.IsTerminal(staleRef.Card)
                    && !TrackerPushRefusal.IsClosed(current.State))
                    changed |= TrackerPushRefusal.SetState(staleRef, "open");
                continue;
            }

            // CARD-2879: GitHub would not close the issue, and somebody closed it there. Nothing is left to push.
            if (staleRef.PushRefusedAt is not null
                && TrackerCardStatePushService.IsTerminal(staleRef.Card)
                && TrackerPushRefusal.IsClosed(current?.State))
                changed |= TrackerPushRefusal.SetState(staleRef, "closed");

            if (await LocalReopenWinsAsync(board, tracker, config, staleRef, current, ct))
            {
                // The issue is seen closed: that is what makes the next push open it.
                changed |= TrackerPushRefusal.SetState(staleRef, "closed");
                continue;
            }

            if (!MarkInactive(staleRef, terminalColumn, current?.State, utcNow))
                continue;

            changed = true;
            RememberClosure(staleRef.Card, utcNow);
            // A terminal status ends the card's stay in its agent's queue (work remaining only) —
            // otherwise the next agent start re-spawns a session onto the closed card.
            var queueRemoval = await CardLifecycleTransitions.DequeueFinishedCardAsync(
                _store.ReadOtherQueuedCardsAsync, staleRef.Card, utcNow, ct);
            if (queueRemoval is not null)
                _pendingQueueRemovals.Add(queueRemoval);
        }

        if (changed)
            board.UpdatedAt = utcNow;

        return changed;
    }

    /// <summary>CARD-2879: closed on both sides. That the issue is gone since then is nothing to report on every run.</summary>
    internal static bool IsFinished(ExternalIssueRef issueRef) =>
        TrackerCardStatePushService.IsTerminal(issueRef.Card)
        && string.Equals(issueRef.LastKnownExternalState, "closed", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// CARD-2875: whether the card was reopened in Antiphon after its issue was closed and the push that opens the issue
    /// has not succeeded yet. The closed issue is then the older state and must not close the card again. Only on a board
    /// that can push: elsewhere the issue would never open, and the tracker decides.
    /// </summary>
    private async Task<bool> LocalReopenWinsAsync(
        Board board, IIssueTracker tracker, IssueTrackerConfig config, ExternalIssueRef issueRef, TrackedIssue? current,
        CancellationToken ct)
    {
        if (tracker is not IBidirectionalIssueTracker || _tokens is null
            || TrackerCardStatePushService.IsTerminal(issueRef.Card)
            || !string.Equals(current?.State, "closed", StringComparison.OrdinalIgnoreCase)
            || await _store.FindLastReopenAtAsync(issueRef.CardId, TrackerActor, ct) is not DateTime reopenedAt
            || !TrackerCardStatePushService.ReopenAwaitsPush(issueRef, reopenedAt)
            || current!.ClosedAt > reopenedAt)
            return false;

        return !string.IsNullOrWhiteSpace((await _tokens.ResolveAsync(config, board.ProjectId, ct))?.ResolvedToken);
    }

    private void RememberClosure(Card card, DateTime at) =>
        _pendingClosures.Add(new CardClosure(
            card.Id,
            card.Identifier,
            card.BoardId,
            CardClosureKind.Closed,
            card.Status,
            card.TerminalReason ?? string.Empty,
            card.CompletedAt ?? at));

    private static bool MarkInactive(
        ExternalIssueRef externalRef,
        BoardColumn terminalColumn,
        string? trackerState,
        DateTime utcNow)
    {
        var card = externalRef.Card;
        if (card.OwnerSessionId is not null || card.BoardColumn.IsTerminal)
            return false;

        var terminalReason = string.IsNullOrWhiteSpace(trackerState)
            ? "External tracker issue is no longer returned as active."
            : $"External tracker state '{trackerState}' is no longer active.";
        CardRevisionLog.AppendMove(
            card,
            card.BoardColumnId,
            card.Status,
            terminalColumn,
            terminalReason,
            CardActor.System(TrackerActor),
            utcNow);
        card.BoardColumnId = terminalColumn.Id;
        card.BoardColumn = terminalColumn;
        card.Status = terminalColumn.CardStatus;
        card.CompletedAt = utcNow;
        card.TerminalReason = terminalReason;
        card.UpdatedAt = utcNow;
        card.ConcurrencyToken = Guid.NewGuid();
        externalRef.LastSyncedAt = utcNow;
        TrackerPushRefusal.SetState(externalRef, "closed");
        return true;
    }

    private static HashSet<string> ActiveStateSet(IssueTrackerConfig config) =>
        config.ActiveStates
            .Where(state => !string.IsNullOrWhiteSpace(state))
            .Select(state => state.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
}
