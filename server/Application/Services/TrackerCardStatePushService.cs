using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-0347: the per-card outbound state write (comment → state → managed <c>status:*</c> label),
/// shared with the scheduled bidirectional run so both paths produce byte-identical GitHub comments.
/// </summary>
public sealed class TrackerCardStatePushService : ICardStatePush
{
    internal const string TrackerActor = "external-tracker";

    private readonly ITrackerCardStatePushStore _store;
    private readonly IUnitOfWork _unitOfWork;
    private readonly TrackerTokenResolver _tokenResolver;
    private readonly IReadOnlyDictionary<TrackerKind, IIssueTracker> _trackers;
    private readonly TrackerSettings _settings;
    private readonly ILogger<TrackerCardStatePushService> _logger;
    private readonly TimeProvider _timeProvider;

    public TrackerCardStatePushService(
        ITrackerCardStatePushStore store,
        IUnitOfWork unitOfWork,
        TrackerTokenResolver tokenResolver,
        IEnumerable<IIssueTracker> trackers,
        IOptions<TrackerSettings>? settings,
        ILogger<TrackerCardStatePushService> logger,
        TimeProvider timeProvider)
    {
        _store = store;
        _unitOfWork = unitOfWork;
        _tokenResolver = tokenResolver;
        _trackers = trackers.ToDictionary(t => t.Kind);
        _settings = settings?.Value ?? new TrackerSettings();
        _logger = logger;
        _timeProvider = timeProvider;
    }

    /// <param name="Refusal">Why the tracker will refuse the next try too, in our own words; null when it may work (CARD-2879).</param>
    public sealed record StatePushOutcome(int Changed, string? Failure, string? Refusal = null);

    public async Task<TrackerCardStatePushResult?> PushForCardAsync(Guid cardId, CancellationToken ct)
    {
        Card? card = null;
        try
        {
            card = await _store.FindCardForPushAsync(cardId, ct);

            if (card?.ExternalIssueRef is null)
                return null;

            var issueRef = card.ExternalIssueRef;

            if (!_settings.PushStateOnCardTransition)
                return Skip(issueRef, "disabled");

            if (card.Board.TrackerKind == TrackerKind.Internal
                || !IssueTrackerConfigParser.TryParse(card.Board, out var config, out _)
                || config is null)
            {
                return Skip(issueRef, "tracker_inactive");
            }

            if (!_trackers.TryGetValue(config.Kind, out var adapter)
                || adapter is not IBidirectionalIssueTracker tracker)
            {
                return Skip(issueRef, "tracker_read_only");
            }

            var resolved = await _tokenResolver.ResolveAsync(config, card.Board.ProjectId, ct);
            if (resolved is null)
                return Skip(issueRef, "token_unresolved");
            config = resolved;

            if (TrackerBidirectionalSyncService.IsRunning(card.BoardId))
                return Skip(issueRef, "sync_running");

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(_settings.CardStatePushTimeoutSeconds));

            var utcNow = _timeProvider.GetUtcNow().UtcDateTime;
            var cardChangeWatermark = issueRef.LastOutboundSyncedAt;
            var changes = new List<TrackerSyncChange>();
            var state = await PushStateAsync(tracker, config, issueRef, utcNow, changes, timeout.Token);
            if (state.Failure is not null)
                return Fail(issueRef, state.Failure);

            if (state.Changed > 0)
            {
                try
                {
                    var currentIssues = await tracker.FetchByIdsAsync(
                        config, [issueRef.ExternalId], timeout.Token);
                    if (currentIssues.Count > 0)
                    {
                        await SyncLabelsAsync(
                            tracker, config, issueRef, currentIssues[0], cardChangeWatermark,
                            utcNow, changes, timeout.Token);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(
                        ex,
                        "Label refresh after card state push failed for {ExternalId}",
                        issueRef.ExternalId);
                }
            }

            await _unitOfWork.SaveAsync(timeout.Token);

            if (changes.Any(c => c.Kind == TrackerSyncChangeKind.ClosedOnGitHub))
                return Ok(issueRef, TrackerCardStatePushOutcome.Closed);
            if (changes.Any(c => c.Kind == TrackerSyncChangeKind.ReopenedOnGitHub))
                return Ok(issueRef, TrackerCardStatePushOutcome.Reopened);
            return Ok(issueRef, TrackerCardStatePushOutcome.InSync);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Card state push failed for card {CardId}", cardId);
            var reason = ex is OperationCanceledException ? "timeout" : ex.Message;
            return card?.ExternalIssueRef is { } failedRef
                ? Fail(failedRef, reason)
                : null;
        }
    }

    /// <summary>Whether a card reopened at <paramref name="reopenedAt"/> in Antiphon still has to open its issue.</summary>
    internal static bool ReopenAwaitsPush(ExternalIssueRef issueRef, DateTime reopenedAt) =>
        issueRef.LastOutboundSyncedAt is null || reopenedAt > issueRef.LastOutboundSyncedAt;

    internal static bool IsTerminal(Card card) =>
        card.BoardColumn.IsTerminal || card.Status is CardStatus.Done or CardStatus.Canceled;

    public async Task<StatePushOutcome> PushStateAsync(
        IBidirectionalIssueTracker tracker,
        IssueTrackerConfig config,
        ExternalIssueRef issueRef,
        DateTime utcNow,
        List<TrackerSyncChange> changes,
        CancellationToken ct)
    {
        var card = issueRef.Card;
        var cursor = issueRef.LastKnownExternalState;
        var terminal = IsTerminal(card);

        if (terminal && !string.Equals(cursor, "closed", StringComparison.OrdinalIgnoreCase))
        {
            var reason = card.Status == CardStatus.Canceled ? "not_planned" : "completed";
            var closeBody = BuildCloseComment(card);
            try
            {
                await PostStateCommentOnceAsync(
                    tracker, config, issueRef, closeBody, card.CompletedAt ?? card.UpdatedAt, ct);
                await tracker.SetStateAsync(config, issueRef.ExternalId, "closed", reason, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Close push failed for {ExternalId}", issueRef.ExternalId);
                return new StatePushOutcome(0, ex.Message, TrackerPushRefusal.ReasonOf(ex));
            }

            await SavePushedStateAsync(issueRef, "closed", utcNow);
            changes.Add(Change(TrackerSyncChangeKind.ClosedOnGitHub, issueRef));
            return new StatePushOutcome(1, null);
        }

        if (!terminal
            && string.Equals(cursor, "closed", StringComparison.OrdinalIgnoreCase))
        {
            var reopen = card.Revisions
                .Where(r => r.Kind == CardRevisionKind.Reopen
                            && !string.Equals(r.EditedBy, TrackerActor, StringComparison.Ordinal))
                .OrderByDescending(r => r.RevisionNumber)
                .FirstOrDefault();
            if (reopen is not null && ReopenAwaitsPush(issueRef, reopen.CreatedAt))
            {
                var body = BuildReopenComment(card, reopen);
                try
                {
                    await PostStateCommentOnceAsync(tracker, config, issueRef, body, reopen.CreatedAt, ct);
                    await tracker.SetStateAsync(config, issueRef.ExternalId, "open", "reopened", ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Reopen push failed for {ExternalId}", issueRef.ExternalId);
                    return new StatePushOutcome(0, ex.Message, TrackerPushRefusal.ReasonOf(ex));
                }

                await SavePushedStateAsync(issueRef, "open", utcNow);
                changes.Add(Change(TrackerSyncChangeKind.ReopenedOnGitHub, issueRef));
                return new StatePushOutcome(1, null);
            }
        }

        TrackerPushRefusal.Clear(issueRef);
        return new StatePushOutcome(0, null);
    }

    /// <summary>
    /// CARD-2870: the comment goes out before the state, so when the state call failed after it, the comment is already on
    /// the issue and no row says so. The issue itself is asked: when the newest state comment of this card, not older than
    /// the change it announces, has the same first line, it is that comment. The slack is the comment pull's own, for two
    /// clocks.
    /// </summary>
    private static async Task PostStateCommentOnceAsync(
        IBidirectionalIssueTracker tracker,
        IssueTrackerConfig config,
        ExternalIssueRef issueRef,
        string body,
        DateTime changedAt,
        CancellationToken ct)
    {
        var since = changedAt.AddSeconds(-60);
        var posted = await tracker.FetchIssueCommentsSinceAsync(config, issueRef.ExternalId, since, ct);
        string[] headlines = [$"Card {issueRef.Card.Identifier} closed as ", $"Card {issueRef.Card.Identifier} reopened "];
        // Only the newest one decides: closed, reopened and closed again within the slack is a new closing.
        var last = posted
            .Where(c => string.Equals(c.IssueExternalId, issueRef.ExternalId, StringComparison.Ordinal)
                        && c.CreatedAt >= since
                        && headlines.Any(h => c.Body.StartsWith(h, StringComparison.Ordinal))
                        && TrackerSyncMarkers.TryReadTrailingSystemCommentMarker(c.Body, out var cardId)
                        && cardId == issueRef.CardId)
            .OrderBy(c => c.CreatedAt)
            .LastOrDefault();
        if (last is not null && string.Equals(FirstLine(last.Body), FirstLine(body), StringComparison.Ordinal))
            return;

        await tracker.PostCommentAsync(config, issueRef.ExternalId, body, ct);
    }

    private static string FirstLine(string text) => text.Split('\n', 2)[0].TrimEnd();

    /// <summary>
    /// CARD-2866: the comment and the state are public now. Their cursor is saved before any further call can fail, even
    /// when the caller gave up meanwhile, or the next push posts the comment again. <c>LastOutboundSyncedAt</c> is stamped
    /// after this save only: the label push still has to come, and must find the card's own move newer than the last sync
    /// if it has to be repeated.
    /// </summary>
    private async Task SavePushedStateAsync(ExternalIssueRef issueRef, string state, DateTime utcNow)
    {
        TrackerPushRefusal.SetState(issueRef, state);
        TrackerPushRefusal.Clear(issueRef);
        await _unitOfWork.SaveAsync(CancellationToken.None);
        issueRef.LastOutboundSyncedAt = utcNow;
    }

    public async Task<int> SyncLabelsAsync(
        IBidirectionalIssueTracker tracker,
        IssueTrackerConfig config,
        ExternalIssueRef issueRef,
        TrackedIssue current,
        DateTime? cardChangeWatermark,
        DateTime utcNow,
        List<TrackerSyncChange> changes,
        CancellationToken ct)
    {
        var card = issueRef.Card;
        var desiredStatus = ResolveDesiredStatusLabel(issueRef, current, cardChangeWatermark);
        // Export-origin always mirrors importance. Import-origin only once a human has rated
        // the card (CARD-0327 decision 9); while Auto the issue keeps its own labels.
        var desiredPriority = issueRef.Origin == ExternalIssueOrigin.AntiphonExport
            || card.ImportanceProvenance == CardImportanceProvenance.Human
            ? TrackerSyncMarkers.PriorityLabel(card.Importance)
            : null;

        var currentLabels = current.Labels.ToList();
        var changed = 0;
        IReadOnlyList<string>? added = null;
        IReadOnlyList<string>? removed = null;

        if (issueRef.Origin == ExternalIssueOrigin.AntiphonExport)
        {
            var freeForm = BoardService.ParseLabels(card.LabelsJson)
                .Where(l => !CardDiagnosisLabels.IsDiagnosisLabel(l));
            var desired = freeForm
                .Concat([desiredStatus])
                .Concat(desiredPriority is null ? [] : new[] { desiredPriority })
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var currentSet = currentLabels.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var desiredSet = desired.ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!currentSet.SetEquals(desiredSet))
            {
                added = SortedUnique(desiredSet.Where(l => !currentSet.Contains(l)));
                removed = SortedUnique(currentSet.Where(l => !desiredSet.Contains(l)));
                await tracker.ReplaceLabelsAsync(config, issueRef.ExternalId, desired, ct);
                changed++;
            }
        }
        else
        {
            var addedList = new List<string>();
            var removedList = new List<string>();
            var staleManaged = currentLabels
                .Where(TrackerSyncMarkers.IsManagedLabel)
                .Where(l => !string.Equals(l, desiredStatus, StringComparison.OrdinalIgnoreCase)
                            && (desiredPriority is null
                                || !string.Equals(l, desiredPriority, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            foreach (var stale in staleManaged)
            {
                await tracker.RemoveLabelAsync(config, issueRef.ExternalId, stale, ct);
                changed++;
                removedList.Add(stale);
            }

            if (!currentLabels.Any(l => string.Equals(l, desiredStatus, StringComparison.OrdinalIgnoreCase)))
            {
                await tracker.AddLabelsAsync(config, issueRef.ExternalId, [desiredStatus], ct);
                changed++;
                addedList.Add(desiredStatus);
            }

            if (desiredPriority is not null
                && !currentLabels.Any(l => string.Equals(l, desiredPriority, StringComparison.OrdinalIgnoreCase)))
            {
                await tracker.AddLabelsAsync(config, issueRef.ExternalId, [desiredPriority], ct);
                changed++;
                addedList.Add(desiredPriority);
            }

            if (changed > 0)
            {
                added = SortedUnique(addedList);
                removed = SortedUnique(removedList);
            }
        }

        if (changed > 0)
        {
            issueRef.LastOutboundSyncedAt = utcNow;
            changes.Add(Change(TrackerSyncChangeKind.LabelsChanged, issueRef, added, removed));
        }

        return changed;
    }

    /// <summary>
    /// The <c>status:*</c> label this pass should leave on the issue. Normally the card's own label,
    /// but the sync never moves an issue BACKWARDS in <c>backlog -> in-progress -> review -> done</c>
    /// on its own (operator 2026-12-01: issues worked directly on GitHub were reset to
    /// <c>status:backlog</c> by the 3-hourly sync). When the issue's furthest status label is ahead of
    /// the card's and the card has not changed column since <paramref name="cardChangeWatermark"/>
    /// (the ref's <c>LastOutboundSyncedAt</c> read before this pass wrote anything), the issue's label
    /// is kept and the hold is logged once per process. A card move or reopen made after the
    /// watermark by anyone other than the tracker sync is card-originated and still wins.
    /// </summary>
    /// <summary>
    /// Whether anyone other than the tracker sync moved or reopened the card after <paramref name="watermark"/> (the ref's
    /// <c>LastOutboundSyncedAt</c>; null: ever). Such a card-originated change wins over the issue's status label, in both
    /// directions: the label push rewrites the label, and the IN status arm leaves the card where it is.
    /// </summary>
    internal static bool CardMovedSince(Card card, DateTime? watermark) =>
        card.Revisions.Any(r =>
            r.Kind is CardRevisionKind.Move or CardRevisionKind.Reopen
            && !string.Equals(r.EditedBy, TrackerActor, StringComparison.Ordinal)
            && (watermark is null || r.CreatedAt > watermark));

    internal string ResolveDesiredStatusLabel(
        ExternalIssueRef issueRef,
        TrackedIssue current,
        DateTime? cardChangeWatermark)
    {
        var card = issueRef.Card;
        var cardLabel = TrackerSyncMarkers.StatusLabel(card.Status);
        if (TrackerSyncMarkers.StatusProgressRank(cardLabel) is not int cardRank)
            return cardLabel;

        var ahead = current.Labels
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .Select(l => (Label: l.Trim(), Rank: TrackerSyncMarkers.StatusProgressRank(l)))
            .Where(x => x.Rank is int rank && rank > cardRank)
            .OrderByDescending(x => x.Rank)
            .Select(x => x.Label.ToLowerInvariant())
            .FirstOrDefault();
        if (ahead is null)
            return cardLabel;

        if (CardMovedSince(card, cardChangeWatermark))
            return cardLabel;

        if (HeldIssueLabels.TryAdd($"{card.Id:N}|{ahead}|{cardLabel}", 0))
        {
            _logger.LogInformation(
                "Tracker label sync left {ExternalKey} at {IssueLabel}: the issue is ahead of card {CardIdentifier} ({CardLabel}) and the card has not moved since the last sync",
                issueRef.ExternalKey, ahead, card.Identifier, cardLabel);
        }

        return ahead;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> HeldIssueLabels = new();

    public static string BuildCloseComment(Card card)
    {
        var headline = $"Card {card.Identifier} closed as **{card.Status}** on Antiphon.";
        var body = string.IsNullOrWhiteSpace(card.TerminalReason)
            ? headline
            : headline + "\n\n" + card.TerminalReason.Trim();
        return TrackerSyncMarkers.AppendSystemCommentMarker(body, card.Id);
    }

    public static string BuildReopenComment(Card card, CardRevision reopen)
    {
        var headline = $"Card {card.Identifier} reopened on Antiphon.";
        var body = string.IsNullOrWhiteSpace(reopen.Reason)
            ? headline
            : headline + "\n\n" + reopen.Reason.Trim();
        return TrackerSyncMarkers.AppendSystemCommentMarker(body, card.Id);
    }

    private static List<string> SortedUnique(IEnumerable<string> labels) =>
        labels
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(l => l, StringComparer.OrdinalIgnoreCase)
            .ToList();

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

    private static TrackerCardStatePushResult Skip(ExternalIssueRef issueRef, string reason) =>
        new(TrackerCardStatePushOutcome.Skipped, issueRef.TrackerKind, issueRef.ExternalKey, issueRef.Url, reason);

    private static TrackerCardStatePushResult Fail(ExternalIssueRef issueRef, string reason) =>
        new(TrackerCardStatePushOutcome.Failed, issueRef.TrackerKind, issueRef.ExternalKey, issueRef.Url, reason);

    private static TrackerCardStatePushResult Ok(
        ExternalIssueRef issueRef, TrackerCardStatePushOutcome outcome) =>
        new(outcome, issueRef.TrackerKind, issueRef.ExternalKey, issueRef.Url, null);
}
