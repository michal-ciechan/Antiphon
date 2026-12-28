using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Services;

/// <summary>Why a card left play. Archive keeps <see cref="CardStatus"/> and still takes the card out.</summary>
public enum CardClosureKind
{
    Closed,
    Archived,
}

/// <summary>The close or archive that just committed, as the settlement reads it.</summary>
public sealed record CardClosure(
    Guid CardId,
    string Identifier,
    Guid BoardId,
    CardClosureKind Kind,
    CardStatus Status,
    string Reason,
    DateTime At)
{
    internal static CardClosure? From(Card card)
    {
        var terminal = card.Status is CardStatus.Done or CardStatus.Canceled;
        if ((!terminal && card.ArchivedAt is null) || (card.CompletedAt ?? card.ArchivedAt) is not DateTime at)
            return null;
        return new(card.Id, card.Identifier, card.BoardId,
            terminal ? CardClosureKind.Closed : CardClosureKind.Archived, card.Status,
            (terminal ? card.TerminalReason : card.ArchivedReason) ?? string.Empty, at);
    }

    // Post-close work (including post-land Mutation) is intentional.
    internal bool Includes(AgentTask task) => task.CreatedAt < At;
}

public sealed record SettledTask(
    Guid TaskId,
    string ShortId,
    AgentTaskStatus StatusBefore,
    string Note,
    bool CancelFailed = false);

public sealed record CardTaskSettlementResult(
    IReadOnlyList<SettledTask> Canceled,
    IReadOnlyList<SettledTask> LeftOpen);

/// <summary>
/// CARD-0738. Which bound tasks a card close touches, and whether each one has started.
/// The only card-path caller of <see cref="AgentTaskService.CancelAsync"/>. CARD-1729 Phase 9: the reads and the warning
/// event go through <see cref="ICardTaskSettlementStore"/>, saved through the scoped <see cref="IUnitOfWork"/>.
/// </summary>
public sealed class CardTaskSettlement
{
    private const int ReasonLimit = 4000;

    private readonly ICardTaskSettlementStore _store;
    private readonly IUnitOfWork _work;
    private readonly AgentTaskService _tasks;
    private readonly IEventBus _eventBus;
    private readonly TimeProvider _time;
    private readonly ILogger<CardTaskSettlement> _logger;

    public CardTaskSettlement(
        ICardTaskSettlementStore store,
        IUnitOfWork work,
        AgentTaskService tasks,
        IEventBus eventBus,
        TimeProvider time,
        ILogger<CardTaskSettlement> logger)
    {
        _store = store;
        _work = work;
        _tasks = tasks;
        _eventBus = eventBus;
        _time = time;
        _logger = logger;
    }

    public async Task<CardTaskSettlementResult> SettleClosedCardAsync(CardClosure closure, CancellationToken ct)
    {
        var tasks = await _store.ListOpenBoundTasksAsync(closure.CardId, ct);

        var reason = ComposeReason(closure);
        var canceled = new List<SettledTask>();
        var leftOpen = new List<SettledTask>();
        foreach (var task in tasks)
        {
            if (!closure.Includes(task)) continue;
            try
            {
                if (await HasStartedAsync(task, ct))
                {
                    var note = WarningDetail(closure);
                    await LeaveRunningAsync(task, note, ct);
                    leftOpen.Add(new SettledTask(task.Id, Short(task.Id), task.Status, note));
                }
                else
                {
                    await _tasks.CancelAsync(task.Id, ct, reason, interactive: false);
                    canceled.Add(new SettledTask(task.Id, Short(task.Id), task.Status, reason));
                }
            }
            catch (AgentTaskService.AlreadyFinishedException)
            {
                // A concurrent writer settled it between the read and the cancel.
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(
                    ex,
                    "Card {Identifier} could not settle task {ShortId}",
                    closure.Identifier,
                    Short(task.Id));
                leftOpen.Add(new SettledTask(task.Id, Short(task.Id), task.Status, ex.Message, CancelFailed: true));
            }
        }

        var verb = closure.Kind == CardClosureKind.Archived ? "archived" : "closed";
        _logger.LogInformation(
            "Card {Identifier} {Verb}: cancelled {CanceledCount} bound task(s) [{CanceledIds}]; left {LeftCount} open [{LeftIds}]",
            closure.Identifier,
            verb,
            canceled.Count,
            string.Join(", ", canceled.Select(t => t.ShortId)),
            leftOpen.Count,
            string.Join(", ", leftOpen.Select(t => t.ShortId)));

        return new CardTaskSettlementResult(canceled, leftOpen);
    }

    public async Task<ClosedCardSweepDto> SweepAsync(bool apply, CancellationToken ct)
    {
        var asOf = _time.GetUtcNow().UtcDateTime;
        var tasks = await _store.ListOpenCardBoundTasksAsync(ct);
        var cardIds = tasks.Select(t => t.CardId!.Value).Distinct().ToList();
        var cards = cardIds.Count == 0
            ? new Dictionary<Guid, Card>()
            : await _store.MapClosedCardsAsync(cardIds, ct);

        var rows = new List<ClosedCardSweepRowDto>();
        var canceled = 0;
        var leftOpen = 0;
        foreach (var task in tasks)
        {
            if (task.CardId is not Guid cardId || !cards.TryGetValue(cardId, out var card)
                || CardClosure.From(card) is not { } closure)
                continue;

            var createdAfter = !closure.Includes(task);
            var started = await HasStartedAsync(task, ct);
            var action = ClosedCardSweepAction.Listed;
            string? note = null;
            if (apply)
            {
                if (createdAfter)
                {
                    action = ClosedCardSweepAction.LeftOpenCreatedAfterClose;
                    leftOpen++;
                }
                else if (started)
                {
                    action = ClosedCardSweepAction.LeftOpenStarted;
                    leftOpen++;
                }
                else
                {
                    try
                    {
                        await _tasks.CancelAsync(task.Id, ct, Clamp("Closed-card sweep: " + ComposeReason(closure), ReasonLimit),
                            interactive: false);
                        action = ClosedCardSweepAction.Canceled;
                        canceled++;
                    }
                    catch (AgentTaskService.AlreadyFinishedException)
                    {
                        // Settled between the read and the cancel. Nothing left to do.
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogWarning(
                            ex,
                            "Closed-card sweep could not cancel task {ShortId} on card {Identifier}",
                            Short(task.Id),
                            card.Identifier);
                        action = ClosedCardSweepAction.CancelFailed;
                        note = ex.Message;
                        leftOpen++;
                    }
                }
            }

            rows.Add(new ClosedCardSweepRowDto(
                task.Id,
                Short(task.Id),
                task.Title,
                task.Status,
                task.Role,
                card.Id,
                card.Identifier,
                card.BoardId,
                card.Status,
                card.ArchivedAt != null,
                closure.At,
                string.IsNullOrEmpty(closure.Reason) ? null : closure.Reason,
                createdAfter,
                started,
                action,
                note));
        }

        return new ClosedCardSweepDto(asOf, apply, rows, canceled, leftOpen);
    }

    /// <summary>
    /// The dispatcher's own started verdict (CARD-0117 D7): a Sent brief outranks the transcript,
    /// a Pending brief means not started, and a missing brief falls through to turn prompts.
    /// Working is always started. Queued and Blocked are never consulted.
    /// </summary>
    private async Task<bool> HasStartedAsync(AgentTask task, CancellationToken ct)
    {
        if (task.Status == AgentTaskStatus.Working)
            return true;
        if (task.Status is AgentTaskStatus.Queued or AgentTaskStatus.Blocked)
            return false;
        if (task.AgentSessionId is not Guid sessionId)
            return false;

        var marker = DelegationReportFormatter.TaskMarker(task.Id);
        var brief = await _store.FindBriefStatusAsync(sessionId, marker, task.DispatchedAt, ct);
        if (brief is { } status)
            return status == QueuedMessageStatus.Sent;

        var span = await TranscriptPromptSpan.LoadAsync(_store.PromptSpans, _work, sessionId, task.DispatchedAt, ct);
        return span.TurnPrompts.Count > 0;
    }

    private async Task LeaveRunningAsync(AgentTask task, string detail, CancellationToken ct)
    {
        _store.AddEvent(new AgentTaskEvent
        {
            Id = Guid.NewGuid(),
            AgentTaskId = task.Id,
            Type = AgentTaskEventType.Warning,
            Detail = Clamp(detail, ReasonLimit),
            At = _time.GetUtcNow().UtcDateTime,
        });
        await _work.SaveAsync(ct);
        await _eventBus.PublishToAllAsync(
            "AgentTaskChanged", new { taskId = task.Id, rootId = task.RootTaskId }, ct);
    }

    internal static string ComposeReason(CardClosure closure)
    {
        var text = closure.Kind == CardClosureKind.Archived
            ? $"Card {closure.Identifier} archived: {closure.Reason}"
            : $"Card {closure.Identifier} closed ({closure.Status}): {closure.Reason}";
        return Clamp(text, ReasonLimit);
    }

    private static string WarningDetail(CardClosure closure)
    {
        var text = closure.Kind == CardClosureKind.Archived
            ? $"Card {closure.Identifier} archived: {closure.Reason} while this task was still working; it was not stopped. Cancel it, or reopen the card."
            : $"Card {closure.Identifier} closed ({closure.Status}: {closure.Reason}) while this task was still working; it was not stopped. Cancel it, or reopen the card.";
        return Clamp(text, ReasonLimit);
    }

    private static string Short(Guid id) => DelegationReportFormatter.Short(id);

    private static string Clamp(string value, int max) =>
        value.Length <= max ? value : value[..(max - 1)] + "…";
}
