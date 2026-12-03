using System.Data;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Services;

public sealed class ExternalTrackerSyncService
{
    private readonly AppDbContext _db;
    private readonly IReadOnlyDictionary<TrackerKind, IIssueTracker> _trackers;
    private readonly IEventBus _eventBus;
    private readonly ILogger<ExternalTrackerSyncService> _logger;
    private readonly TrackerTokenResolver? _tokenResolver;
    // CARD-0738. Null in harnesses; production DI always supplies it.
    private readonly CardTaskSettlement? _taskSettlement;

    // The self-reported author on revisions this service writes: a tracker-driven move is nobody's
    // decision on this side of the sync, and a history that attributed it to a person would lie.
    private const string TrackerActor = "external-tracker";

    // Queue removals accumulated while reconciling boards; published after SyncAsync's save.
    private readonly List<AgentQueueRemoval> _pendingQueueRemovals = [];
    // CARD-0738. Terminal landings accumulated beside the queue removals and settled after the save.
    private readonly List<CardClosure> _pendingClosures = [];

    public ExternalTrackerSyncService(
        AppDbContext db,
        IEnumerable<IIssueTracker> trackers,
        IEventBus eventBus,
        ILogger<ExternalTrackerSyncService> logger,
        CardTaskSettlement? taskSettlement = null,
        TrackerTokenResolver? tokenResolver = null)
    {
        _db = db;
        _trackers = trackers.ToDictionary(t => t.Kind);
        _eventBus = eventBus;
        _logger = logger;
        _taskSettlement = taskSettlement;
        _tokenResolver = tokenResolver;
    }

    public Task<int> SyncAsync(DateTime utcNow, CancellationToken ct) =>
        SyncAsync(utcNow, boardId: null, ct);

    /// <summary>
    /// Read-only issue upsert. When <paramref name="boardId"/> is set, only that board is synced
    /// (CARD-0166 bidirectional pass scopes the read half to the boards it is about to write).
    /// </summary>
    public async Task<int> SyncAsync(DateTime utcNow, Guid? boardId, CancellationToken ct) =>
        (await ImportAsync(utcNow, boardId, ct)).Sum(result => result.IssuesPulled);

    internal async Task<TrackerBoardImportResult?> ImportSelectedBoardAsync(
        DateTime utcNow, Guid boardId, CancellationToken ct) =>
        (await ImportAsync(utcNow, boardId, ct)).SingleOrDefault();

    private async Task<IReadOnlyList<TrackerBoardImportResult>> ImportAsync(
        DateTime utcNow, Guid? boardId, CancellationToken ct)
    {
        var query = _db.Boards
            .Include(b => b.Project)
            .Include(b => b.Columns)
            .Include(b => b.WorkflowDefinitions)
            .Where(b => b.TrackerKind != TrackerKind.Internal);
        if (boardId is Guid id)
            query = query.Where(b => b.Id == id);

        var boards = await query.OrderBy(b => b.Id).ToListAsync(ct);
        if (boards.Count == 0)
            return [];

        var results = await StageAndSaveAsync(boards, boardId.HasValue, utcNow, ct);
        foreach (var result in results.Where(result => result.BoardChanged && result.Failure != TrackerImportFailure.SaveFailure))
            await _eventBus.PublishToAllAsync("BoardChanged", new { boardId = result.Board.Id }, ct);
        foreach (var queueRemoval in _pendingQueueRemovals)
            await CardLifecycleTransitions.PublishQueueRemovalAsync(_eventBus, queueRemoval, ct);
        if (_taskSettlement is not null)
        {
            foreach (var closure in _pendingClosures)
                await _taskSettlement.SettleClosedCardAsync(closure, ct);
        }

        _pendingClosures.Clear();
        return results;
    }

    private async Task<IReadOnlyList<TrackerBoardImportResult>> StageAndSaveAsync(
        IReadOnlyList<Board> boards, bool selectedBoard, DateTime utcNow, CancellationToken ct)
    {
        var sharedCache = new TrackerCache();
        // Pending inserts are invisible to each board's reference query until the batch saves.
        var stagedIssueKeys = new HashSet<(TrackerKind Kind, string ExternalId)>();
        var results = new List<TrackerBoardImportResult>(boards.Count);
        _pendingQueueRemovals.Clear();
        _pendingClosures.Clear();

        // The scheduled batch and explicit board pass must observe the same committed issue owners.
        // Read Committed gives the reference queries a fresh snapshot after a competing pass commits.
        await using var transaction = _db.Database.IsNpgsql()
            ? await _db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct)
            : null;
        try
        {
            if (transaction is not null)
            {
                await _db.Database.ExecuteSqlRawAsync(
                    "SELECT pg_advisory_xact_lock(hashtext('antiphon.tracker.issue-import'))", ct);
            }
        }
        catch (Exception ex)
        {
            ct.ThrowIfCancellationRequested();
            return boards.Select(board => Fail(new TrackerBoardImportResult(board), TrackerImportFailure.SaveFailure, ex))
                .ToList();
        }

        foreach (var board in boards)
        {
            ct.ThrowIfCancellationRequested();
            results.Add(await ImportBoardAsync(board, sharedCache, stagedIssueKeys, utcNow, ct));
        }

        var refreshedRefs = _db.ChangeTracker.Entries<ExternalIssueRef>()
            .Where(entry => entry.State == EntityState.Modified).ToList();
        // Finish an explicit board's import before its caller can move on to another board.
        if (!results.Any(result => result.BoardChanged) && !(selectedBoard && refreshedRefs.Count > 0))
            return results;

        try
        {
            await _db.SaveChangesAsync(acceptAllChangesOnSuccess: false, ct);
            if (transaction is not null)
                await transaction.CommitAsync(ct);
            _db.ChangeTracker.AcceptAllChanges();
        }
        catch (Exception ex)
        {
            ct.ThrowIfCancellationRequested();

            // A substantive change starts the batch save. It can also include timestamp
            // refreshes on otherwise unchanged refs from other boards in this pass.
            var refreshedBoardIds = refreshedRefs
                .Select(entry => entry.Entity.Card?.BoardId)
                .ToHashSet();
            foreach (var result in results)
            {
                if (!result.BoardChanged && !refreshedBoardIds.Contains(result.Board.Id))
                    continue;

                result.IssuesPulled = 0;
                Fail(result, TrackerImportFailure.SaveFailure, ex);
            }

            _db.ChangeTracker.Clear();
            _pendingQueueRemovals.Clear();
            _pendingClosures.Clear();
        }

        return results;
    }

    private async Task<TrackerBoardImportResult> ImportBoardAsync(
        Board board,
        TrackerCache sharedCache,
        HashSet<(TrackerKind Kind, string ExternalId)> stagedIssueKeys,
        DateTime utcNow,
        CancellationToken ct)
    {
        var result = new TrackerBoardImportResult(board);
        if (!IssueTrackerConfigParser.TryParse(board, out var config, out var error) || config is null)
        {
            result.SkipReason = error ?? "tracker config unavailable";
            _logger.LogDebug("Skipping tracker sync for board {BoardId}: {Reason}", board.Id, result.SkipReason);
            return result;
        }

        if (!_trackers.TryGetValue(config.Kind, out var tracker))
        {
            result.SkipReason = $"no adapter for {config.Kind}";
            _logger.LogWarning(
                "Skipping tracker sync for board {BoardId}: no tracker adapter registered for {TrackerKind}",
                board.Id,
                config.Kind);
            return result;
        }

        var usesStoredKey = !string.IsNullOrWhiteSpace(config.TokenKeyName);
        try
        {
            if (_tokenResolver is not null)
                config = await _tokenResolver.ResolveAsync(config, board.ProjectId, ct);
        }
        catch (Exception ex)
        {
            ct.ThrowIfCancellationRequested();
            return Fail(result, TrackerImportFailure.KeyStoreFailure, ex);
        }

        if (config is null || (usesStoredKey && string.IsNullOrWhiteSpace(config.ResolvedToken)))
        {
            return Fail(result, TrackerImportFailure.TokenUnresolved);
        }

        // A key name can resolve differently on each board. Only credential-free and
        // environment-backed configurations can reuse this pass's shared cache.
        var cache = usesStoredKey ? new TrackerCache() : sharedCache;
        IReadOnlyList<TrackedIssue> issues;
        try
        {
            issues = await cache.FetchCandidatesAsync(tracker, config, ct);
        }
        catch (InsecureGitHubTrackerTransportException ex)
        {
            ct.ThrowIfCancellationRequested();
            result.DestinationError = ex.PublicMessage;
            return Fail(result, TrackerImportFailure.InsecureTransport, ex);
        }
        catch (Exception ex)
        {
            ct.ThrowIfCancellationRequested();
            return Fail(result, TrackerImportFailure.CandidateFetchFailure, ex);
        }

        var blockers = await ResolveBlockedIssueIdsAsync(board.Id, tracker, config, cache, issues, ct);
        var upserted = await UpsertIssuesAsync(board, config, issues, blockers.Ids, stagedIssueKeys, utcNow, ct);
        var stale = await ReconcileStaleIssuesAsync(board, tracker, config, cache, issues, utcNow, ct);

        result.IssuesPulled = issues.Count;
        result.BoardChanged = upserted || stale.Changed;
        if (blockers.Failed || stale.Failed)
            result.Failure = TrackerImportFailure.SecondaryReadFailure;
        else
        {
            result.Config = config;
            result.Tracker = tracker;
        }

        return result;
    }

    private TrackerBoardImportResult Fail(
        TrackerBoardImportResult result, TrackerImportFailure failure, Exception? exception = null)
    {
        result.Failure = failure;
        LogFailure(result.Board.Id, failure, exception);
        return result;
    }

    private void LogFailure(Guid boardId, TrackerImportFailure failure, Exception? exception = null)
    {
        var status = (exception as HttpRequestException)?.StatusCode;
        var host = (exception as InsecureGitHubTrackerTransportException)?.Host;
        _logger.LogWarning(
            "Tracker issue import failed for board {BoardId} ({Failure}, HTTP {StatusCode}, endpoint host {EndpointHost})",
            boardId, failure, (int?)status, host);
    }

    private async Task<bool> UpsertIssuesAsync(
        Board board,
        IssueTrackerConfig config,
        IReadOnlyList<TrackedIssue> issues,
        IReadOnlySet<string> blockedIssueIds,
        HashSet<(TrackerKind Kind, string ExternalId)> stagedIssueKeys,
        DateTime utcNow,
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
        var existingRefs = await _db.ExternalIssueRefs
            .Include(r => r.Card)
            .ThenInclude(c => c.BoardColumn)
            .Where(r => r.TrackerKind == trackerKind && externalIds.Contains(r.ExternalId))
            .ToDictionaryAsync(r => r.ExternalId, StringComparer.Ordinal, ct);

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
                        _db, existingRef.Card, utcNow, ct);
                    if (upsertQueueRemoval is not null)
                        _pendingQueueRemovals.Add(upsertQueueRemoval);
                }

                continue;
            }

            var issueKey = (trackerKind, issue.ExternalId);
            if (stagedIssueKeys.Contains(issueKey))
                continue;

            // CARD-0166: an issue whose body already carries an Antiphon card marker for an
            // unlinked card on this board is a create-phase orphan, not a fresh import. Link it
            // instead of spawning a duplicate card.
            if (TrackerSyncMarkers.TryReadCardMarker(issue.Description, out var markedCardId))
            {
                var existingCard = board.Cards.FirstOrDefault(c => c.Id == markedCardId && c.ExternalIssueRef is null);
                if (existingCard is null)
                {
                    var alreadyLinked = await _db.ExternalIssueRefs.AnyAsync(r => r.CardId == markedCardId, ct);
                    if (!alreadyLinked)
                    {
                        existingCard = await _db.Cards.FirstOrDefaultAsync(
                            c => c.Id == markedCardId && c.BoardId == board.Id, ct);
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
                    _db.ExternalIssueRefs.Add(linked);
                    stagedIssueKeys.Add(issueKey);
                    existingRefs[issue.ExternalId] = linked;
                    changed = true;
                    continue;
                }
            }

            allocator ??= await CardIdentifierAllocator.ForBoardAsync(new CardIdentifierReader(_db), board.Id, ct);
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
            _db.Cards.Add(card);
            _db.ExternalIssueRefs.Add(externalRef);
            stagedIssueKeys.Add(issueKey);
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
                    TrackerActor,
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
                movedBy: TrackerActor,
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
        if (!deferOpenCursor
            && !string.Equals(externalRef.LastKnownExternalState, normalizedState, StringComparison.Ordinal))
        {
            externalRef.LastKnownExternalState = normalizedState;
            changed = true;
        }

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

    private async Task<(IReadOnlySet<string> Ids, bool Failed)> ResolveBlockedIssueIdsAsync(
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
            return (new HashSet<string>(StringComparer.Ordinal), false);

        IReadOnlyList<TrackedIssue> blockers;
        try
        {
            blockers = await cache.FetchByIdsAsync(tracker, config, blockerIds, ct);
        }
        catch (Exception ex)
        {
            ct.ThrowIfCancellationRequested();
            LogFailure(boardId, TrackerImportFailure.SecondaryReadFailure, ex);
            var blockedByUnknownIssues = issues
                .Where(issue => issue.BlockedByExternalIds.Count > 0)
                .Select(issue => issue.ExternalId)
                .ToHashSet(StringComparer.Ordinal);
            return (blockedByUnknownIssues, true);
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

        return (blockedIssueIds, false);
    }

    private async Task<(bool Changed, bool Failed)> ReconcileStaleIssuesAsync(
        Board board,
        IIssueTracker tracker,
        IssueTrackerConfig config,
        TrackerCache cache,
        IReadOnlyList<TrackedIssue> activeIssues,
        DateTime utcNow,
        CancellationToken ct)
    {
        var activeExternalIds = activeIssues
            .Select(issue => issue.ExternalId)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .ToHashSet(StringComparer.Ordinal);
        var staleRefs = await _db.ExternalIssueRefs
            .Include(r => r.Card)
            .ThenInclude(c => c.BoardColumn)
            .Where(r => r.TrackerKind == config.Kind
                && r.Card.BoardId == board.Id
                && !activeExternalIds.Contains(r.ExternalId))
            .ToListAsync(ct);
        if (staleRefs.Count == 0)
            return (false, false);

        IReadOnlyList<TrackedIssue> currentIssues;
        try
        {
            currentIssues = await cache.FetchByIdsAsync(
                tracker,
                config,
                staleRefs.Select(r => r.ExternalId).ToList(),
                ct);
        }
        catch (Exception ex)
        {
            ct.ThrowIfCancellationRequested();
            LogFailure(board.Id, TrackerImportFailure.SecondaryReadFailure, ex);
            return (false, true);
        }

        var currentByExternalId = currentIssues
            .Where(issue => !string.IsNullOrWhiteSpace(issue.ExternalId))
            .GroupBy(issue => issue.ExternalId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var activeStates = ActiveStateSet(config);
        var terminalColumn = board.Columns
            .OrderBy(c => c.ColumnOrder)
            .FirstOrDefault(c => c.IsTerminal);
        if (terminalColumn is null)
            return (false, false);

        var changed = false;
        foreach (var staleRef in staleRefs)
        {
            if (currentByExternalId.TryGetValue(staleRef.ExternalId, out var current)
                && activeStates.Contains(current.State.Trim()))
            {
                continue;
            }

            if (!MarkInactive(staleRef, terminalColumn, current?.State, utcNow))
                continue;

            changed = true;
            RememberClosure(staleRef.Card, utcNow);
            // A terminal status ends the card's stay in its agent's queue (work remaining only) —
            // otherwise the next agent start re-spawns a session onto the closed card.
            var queueRemoval = await CardLifecycleTransitions.DequeueFinishedCardAsync(
                _db, staleRef.Card, utcNow, ct);
            if (queueRemoval is not null)
                _pendingQueueRemovals.Add(queueRemoval);
        }

        if (changed)
            board.UpdatedAt = utcNow;

        return (changed, false);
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
            TrackerActor,
            utcNow);
        card.BoardColumnId = terminalColumn.Id;
        card.BoardColumn = terminalColumn;
        card.Status = terminalColumn.CardStatus;
        card.CompletedAt = utcNow;
        card.TerminalReason = terminalReason;
        card.UpdatedAt = utcNow;
        card.ConcurrencyToken = Guid.NewGuid();
        externalRef.LastSyncedAt = utcNow;
        externalRef.LastKnownExternalState = "closed";
        return true;
    }

    private static HashSet<string> ActiveStateSet(IssueTrackerConfig config) =>
        config.ActiveStates
            .Where(state => !string.IsNullOrWhiteSpace(state))
            .Select(state => state.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
}

internal enum TrackerImportFailure
{
    TokenUnresolved,
    KeyStoreFailure,
    InsecureTransport,
    CandidateFetchFailure,
    SecondaryReadFailure,
    SaveFailure
}

internal sealed class TrackerBoardImportResult(Board board)
{
    public Board Board { get; } = board;
    public string? SkipReason { get; set; }
    public TrackerImportFailure? Failure { get; set; }
    public string? DestinationError { get; set; }
    public int IssuesPulled { get; set; }
    public bool BoardChanged { get; set; }

    // Used in-process by the explicit continuation only.
    public IssueTrackerConfig? Config { get; set; }
    public IIssueTracker? Tracker { get; set; }
}
