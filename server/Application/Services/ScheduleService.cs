using System.Text.Json;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Claim, fire, and CRUD for <see cref="Schedule"/> rows (CARD-0057). The sweep claims due rows
/// with one conditional UPDATE, writes a fire row, and hands a <see cref="FireClaim"/> to
/// <see cref="ScheduleFireQueue"/> before this class runs the prompt arm.
/// </summary>
public sealed partial class ScheduleService
{
    public const int MaxNameLength = 200;
    public const int MaxCreatedByLength = 200;

    internal const string SchedulerActor = CardService.SchedulerActor;

    private static readonly CardStatus[] CardActionTargets =
        [CardStatus.Backlog, CardStatus.InProgress, CardStatus.Review];

    private readonly IScheduleStore _store;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ScheduleFireQueue _queue;
    private readonly SessionMessageQueueService _messages;
    private readonly AgentSessionRuntime _runtime;
    private readonly IScheduledCardActions _cards;
    private readonly CardService? _cardService;
    private readonly IEventBus _eventBus;
    private readonly OrchestratorControlState _orchestrator;
    private readonly TimeProvider _time;
    private readonly ScheduleSettings _settings;
    private readonly DigestSettings _digest;
    private readonly ILogger<ScheduleService> _logger;
    private readonly IScheduledDelegates? _delegates;
    private readonly Antiphon.Server.Application.Review.IScheduledReviewRuns? _reviewRuns;
    private readonly ScheduleEventQueue? _events;
    private readonly IRepoCommandCatalog? _commandCatalog;
    private readonly IRepoCommandHosts? _commandHosts;
    private readonly ScheduleCommandQueue? _commandQueue;

    public ScheduleService(
        IScheduleStore store,
        IUnitOfWork unitOfWork,
        ScheduleFireQueue queue,
        SessionMessageQueueService messages,
        AgentSessionRuntime runtime,
        IScheduledCardActions cards,
        IEventBus eventBus,
        OrchestratorControlState orchestrator,
        TimeProvider time,
        IOptions<ScheduleSettings> settings,
        IOptions<DigestSettings> digest,
        ILogger<ScheduleService> logger,
        CardService? cardService = null,
        IScheduledDelegates? delegates = null,
        Antiphon.Server.Application.Review.IScheduledReviewRuns? reviewRuns = null,
        ScheduleEventQueue? events = null,
        IRepoCommandCatalog? commandCatalog = null,
        IRepoCommandHosts? commandHosts = null,
        ScheduleCommandQueue? commandQueue = null)
    {
        _events = events;
        _commandCatalog = commandCatalog;
        _commandHosts = commandHosts;
        _commandQueue = commandQueue;
        _delegates = delegates;
        _reviewRuns = reviewRuns;
        _store = store;
        _unitOfWork = unitOfWork;
        _queue = queue;
        _messages = messages;
        _runtime = runtime;
        _cards = cards;
        _eventBus = eventBus;
        _orchestrator = orchestrator;
        _time = time;
        _settings = settings.Value;
        _digest = digest.Value;
        _logger = logger;
        _cardService = cardService;
    }

    private DateTime UtcNow() => _time.GetUtcNow().UtcDateTime;

    public string ResolveDefaultTimeZone()
    {
        if (!string.IsNullOrWhiteSpace(_settings.DefaultTimeZone)
            && ScheduleRecurrence.TryGetTimeZone(_settings.DefaultTimeZone, out _))
        {
            return _settings.DefaultTimeZone.Trim();
        }

        if (!string.IsNullOrWhiteSpace(_digest.TimeZone)
            && ScheduleRecurrence.TryGetTimeZone(_digest.TimeZone, out _))
        {
            return _digest.TimeZone;
        }

        return TimeZoneInfo.Local.Id;
    }

    public async Task<int> ClaimDueAsync(CancellationToken ct)
    {
        if (!_settings.Enabled)
            return 0;

        var now = UtcNow();
        var due = await _store.ListDueAsync(now, ct);

        var claimed = 0;
        foreach (var row in due)
        {
            ct.ThrowIfCancellationRequested();
            // GitHub #185: "next time the agent is idle after T" stays due until the agent's session is idle.
            if (row.WaitForIdle && await IsAgentBusyAsync(row, ct))
                continue;
            if (await TryClaimOneAsync(row, now, manual: false, ct))
                claimed++;
        }

        return claimed;
    }

    /// <summary>GitHub #185: a live session that is starting or mid-turn is busy; a down or unknown agent is not (WhenTargetDown decides).</summary>
    private async Task<bool> IsAgentBusyAsync(Schedule row, CancellationToken ct)
    {
        if (row.AgentId is not Guid agentId)
            return false;
        var agent = await _store.FindAgentAsync(agentId, ct);
        if (agent is null || !Guid.TryParse(agent.PersistentSessionId, out var sessionId))
            return false;
        var session = await _store.FindSessionAsync(sessionId, ct);
        if (session is null || !_runtime.IsLiveOrUnknown(session))
            return false;
        return session.Status == SessionStatus.Starting || await _store.IsSessionWorkingAsync(sessionId, ct);
    }

    /// <summary>
    /// GitHub #185: drains the raised events and arms every enabled event schedule that waits for one (NextFireAt = now, the
    /// event's fields kept on the row); the claim that follows in the same sweep tick fires them like time schedules. Several
    /// events for one schedule before its claim arm it once, with the latest event.
    /// </summary>
    public async Task<int> DispatchEventsAsync(CancellationToken ct)
    {
        if (!_settings.Enabled || _events is null)
            return 0;
        var events = _events.Drain();
        return await ArmMatchingAsync(events, ct);
    }

    /// <summary>GitHub #185: arms the event schedules that match <paramref name="events"/>; the count of arms.</summary>
    public async Task<int> ArmMatchingAsync(IReadOnlyList<ScheduleEvent> events, CancellationToken ct)
    {
        if (events.Count == 0)
            return 0;
        var schedules = await _store.ListEventSchedulesAsync(events.Select(e => e.Kind).Distinct().ToList(), ct);
        if (schedules.Count == 0)
            return 0;
        var now = UtcNow();
        var armed = 0;
        foreach (var evt in events)
        {
            foreach (var schedule in schedules.Where(s => ScheduleTriggers.Matches(s, evt)))
                armed += await _store.ArmAsync(schedule.Id, now, ScheduleTriggers.Serialize(evt), ct);
        }

        return armed;
    }

    /// <summary>
    /// GitHub #185: schedules whose creating task finished or key was revoked are disabled, or handed over to the creator's
    /// parent task, the session it reports to, or the key's owner when the schedule says so. The row says which.
    /// </summary>
    public async Task<int> ReconcileCreatorsAsync(CancellationToken ct)
    {
        if (!_settings.Enabled)
            return 0;
        var now = UtcNow();
        var ended = await _store.ListEndedCreatorsAsync(now, ct);
        foreach (var end in ended)
        {
            var row = await _store.FindTrackedAsync(end.ScheduleId, ct);
            if (row is null)
                continue;
            var handedTo = end.Policy == ScheduleCreatorEndPolicy.HandOver ? HandOver(row, end) : null;
            if (handedTo is null)
            {
                row.Enabled = false;
                row.NextFireAt = null;
                row.CreatorEndedAt = now;
                row.CreatorEndNote = Trim($"disabled: {end.Reason}", 500);
            }
            else
            {
                row.CreatorEndNote = Trim($"handed over to {handedTo}: {end.Reason}", 500);
            }

            row.UpdatedAt = now;
            row.ConcurrencyToken = Guid.NewGuid();
            await _unitOfWork.SaveAsync(ct);
            await PublishChangedAsync(row, ct);
        }

        return ended.Count;
    }

    private static string? HandOver(Schedule row, ScheduleCreatorEnd end)
    {
        if (end.Kind == ScheduleCreatorKind.ByoaKey && !string.IsNullOrWhiteSpace(end.KeyOwnerLogin))
        {
            row.CreatorKind = ScheduleCreatorKind.Person;
            row.CreatorLogin = end.KeyOwnerLogin;
            row.CreatorByoaKeyId = null;
            return end.KeyOwnerLogin;
        }

        if (end.Kind == ScheduleCreatorKind.Task && end.SuccessorTaskId is Guid parent)
        {
            row.CreatorTaskId = parent;
            return $"parent task {parent:D}";
        }

        if (end.Kind == ScheduleCreatorKind.Task && end.SuccessorSessionId is Guid session)
        {
            row.CreatorTaskId = null;
            row.CreatorSessionId = session;
            return $"session {session:D}";
        }

        return null;
    }

    private static string Trim(string text, int max) => text.Length <= max ? text : text[..max];

    public async Task FireNowAsync(Guid id, CancellationToken ct, SchedulePrincipal? principal = null)
    {
        var row = await _store.FindDetachedAsync(id, ct)
            ?? throw new NotFoundException(nameof(Schedule), id);
        await RequireMayChangeAsync(row, principal, ct);

        var now = UtcNow();
        if (!await TryClaimOneAsync(row, now, manual: true, ct))
            throw new ConflictException("The schedule could not be claimed for a manual fire; retry.");
    }

    private async Task<bool> TryClaimOneAsync(Schedule row, DateTime now, bool manual, CancellationToken ct)
    {
        var seenNext = row.NextFireAt;
        var seenCount = row.FireCount;
        var fireNumber = seenCount + 1;
        DateTime? next;
        DateTime dueAt;
        if (manual)
        {
            next = seenNext;
            dueAt = seenNext ?? now;
        }
        else
        {
            dueAt = seenNext ?? now;
            next = row.Repeat is ScheduleRepeat.Once or ScheduleRepeat.Event
                ? null
                : ScheduleRecurrence.NextAfter(row, now);
        }

        // GitHub #185: an event fire carries the event that armed it (fire-now re-delivers the latest one).
        var eventJson = row.Repeat == ScheduleRepeat.Event ? row.PendingEventJson : null;

        await using var transaction = await _unitOfWork.BeginAsync(ct, joinExisting: false);
        var rows = await _store.ClaimAsync(row.Id, seenCount, seenNext, fireNumber, next, now, manual, ct);
        if (rows == 0)
        {
            await transaction.RollbackAsync(ct);
            return false;
        }

        _store.Add(new ScheduleFire
        {
            Id = Guid.NewGuid(),
            ScheduleId = row.Id,
            FireNumber = fireNumber,
            DueAt = dueAt,
            ClaimedAt = now,
            Outcome = ScheduleFireOutcome.Claimed,
            Manual = manual,
            EventJson = eventJson,
        });
        // GitHub #185: a once-only event schedule is spent by its first event fire.
        if (!manual && row.Repeat == ScheduleRepeat.Event && row.TriggerOnce
            && await _store.FindTrackedAsync(row.Id, ct) is { } tracked)
        {
            tracked.Enabled = false;
        }

        await _unitOfWork.SaveAsync(ct);
        await transaction.CommitAsync(ct);

        _queue.TryEnqueue(new FireClaim(row.Id, dueAt, fireNumber, manual) { EventJson = eventJson });
        return true;
    }

    public async Task FireAsync(FireClaim claim, CancellationToken ct)
    {
        try
        {
            await FireCoreAsync(claim, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Schedule fire {ScheduleId} #{FireNumber} failed", claim.ScheduleId, claim.FireNumber);
            await CompleteFireAsync(
                claim.ScheduleId,
                claim.FireNumber,
                ScheduleFireOutcome.Failed,
                ex.Message,
                queuedMessageId: null,
                spawnedSessionId: null,
                ct);
        }
    }

    private async Task FireCoreAsync(FireClaim claim, CancellationToken ct)
    {
        var schedule = await _store.FindTrackedAsync(claim.ScheduleId, ct);
        if (schedule is null)
            return;

        var now = UtcNow();
        // GitHub #185: a WaitForIdle fire is late on purpose (it waited for the agent), so grace does not apply.
        if (!claim.Manual && !schedule.WaitForIdle && schedule.MissedGraceMinutes is int grace)
        {
            var late = now - claim.DueAt;
            if (late > TimeSpan.FromMinutes(grace))
            {
                await CompleteFireAsync(
                    claim.ScheduleId,
                    claim.FireNumber,
                    ScheduleFireOutcome.SkippedLate,
                    $"due {claim.DueAt:o}, skipped {FormatLate(late)} late (grace {grace} min)",
                    null,
                    null,
                    ct);
                return;
            }
        }

        if (schedule.Kind == ScheduleKind.Card)
        {
            await FireCardAsync(schedule, claim, now, ct);
            return;
        }

        if (schedule.Kind == ScheduleKind.Delegate)
        {
            await FireDelegateAsync(schedule, claim, ct);
            return;
        }

        if (schedule.Kind == ScheduleKind.ReviewRun)
        {
            await FireReviewRunAsync(schedule, claim, ct);
            return;
        }

        if (schedule.Kind == ScheduleKind.Command)
        {
            await FireCommandAsync(schedule, claim, ct);
            return;
        }

        if (schedule.Kind != ScheduleKind.Prompt)
        {
            await CompleteFireAsync(
                claim.ScheduleId, claim.FireNumber, ScheduleFireOutcome.Failed,
                $"unknown schedule kind '{schedule.Kind}'", null, null, ct);
            return;
        }

        if (schedule.AgentId is not Guid agentId)
        {
            await CompleteFireAsync(
                claim.ScheduleId, claim.FireNumber, ScheduleFireOutcome.SkippedNoSession,
                "schedule has no agent", null, null, ct);
            return;
        }

        var agent = await _store.FindAgentAsync(agentId, ct);
        if (agent is null)
        {
            await CompleteFireAsync(
                claim.ScheduleId, claim.FireNumber, ScheduleFireOutcome.SkippedNoSession,
                "agent is gone", null, null, ct);
            return;
        }

        if (!Guid.TryParse(agent.PersistentSessionId, out var sessionId))
        {
            await CompleteFireAsync(
                claim.ScheduleId, claim.FireNumber, ScheduleFireOutcome.SkippedNoSession,
                "agent has never launched", null, null, ct);
            return;
        }

        var session = await _store.FindSessionAsync(sessionId, ct);
        if (session is null)
        {
            await CompleteFireAsync(
                claim.ScheduleId, claim.FireNumber, ScheduleFireOutcome.SkippedNoSession,
                "persistent session row is gone", null, null, ct);
            return;
        }

        // CARD-0679: a session whose runner has not confirmed it gone still takes the fire's message.
        var live = _runtime.IsLiveOrUnknown(session);
        if (!live)
        {
            var queueAnyway = schedule.WhenTargetDown == ScheduleWhenTargetDown.Queue;
            if (!queueAnyway)
            {
                await CompleteFireAsync(
                    claim.ScheduleId, claim.FireNumber, ScheduleFireOutcome.SkippedNoSession,
                    agent.AlwaysOn
                        ? "agent is down (WhenTargetDown=Skip)"
                        : "agent is not always-on and has no live session",
                    null,
                    null,
                    ct);
                return;
            }
        }

        if (string.IsNullOrWhiteSpace(schedule.PromptText))
            throw new InvalidOperationException("Prompt text is empty.");

        // GitHub #185, "remind me if nothing has happened by T": any work in the session since the schedule was made (or
        // since its previous fire) means the reminder is not needed.
        if (schedule.SkipIfActive)
        {
            var since = await _store.FindPreviousClaimedAtAsync(schedule.Id, claim.FireNumber, ct) ?? schedule.CreatedAt;
            if (await _store.HadActivitySinceAsync(sessionId, since, ct))
            {
                await CompleteFireAsync(claim.ScheduleId, claim.FireNumber, ScheduleFireOutcome.SkippedActive,
                    $"the session had activity since {since:yyyy-MM-dd HH:mm} UTC", null, null, ct);
                return;
            }
        }

        // GitHub #185: skip-if-open for a prompt is "the previous fire's prompt is still waiting in the queue"; without it the
        // new fire supersedes the waiting one, as before.
        if (schedule.SkipIfPreviousOpen
            && await _store.FindPreviousMessageAsync(schedule.Id, claim.FireNumber, ct) is { TargetId: Guid waiting } previous
            && await _store.IsMessagePendingAsync(waiting, ct))
        {
            await CompleteFireAsync(claim.ScheduleId, claim.FireNumber, ScheduleFireOutcome.SkippedPreviousOpen,
                $"the prompt from fire #{previous.FireNumber} is still waiting", null, null, ct);
            return;
        }

        var superseded = await _messages.CancelPendingBySourceScheduleAsync(schedule.Id, ct);
        var (header, body) = BuildPromptBody(schedule, claim, now);
        Guid? queuedId = null;
        await _messages.EnqueueAsync(
            sessionId,
            body,
            MessageSendMode.WhenIdle,
            ct,
            origin: QueuedMessageOrigin.Scheduled,
            noteHeader: header,
            sourceScheduleId: schedule.Id,
            onCreated: id => queuedId = id);

        var row = queuedId is Guid qid
            ? await _store.FindMessageAsync(qid, ct)
            : null;

        ScheduleFireOutcome outcome;
        string? detail;
        if (!live)
        {
            outcome = ScheduleFireOutcome.QueuedForRelaunch;
            detail = superseded.Count > 0
                ? $"superseded {string.Join(",", superseded)}"
                : null;
        }
        else if (row is { Status: QueuedMessageStatus.Sent })
        {
            outcome = ScheduleFireOutcome.Delivered;
            detail = superseded.Count > 0
                ? $"superseded {string.Join(",", superseded)}"
                : null;
        }
        else
        {
            outcome = ScheduleFireOutcome.Enqueued;
            var working = await _store.IsSessionWorkingAsync(sessionId, ct);
            detail = working
                ? "session is mid-turn"
                : session.Status == SessionStatus.Starting
                    ? "session is starting"
                    : "queued WhenIdle";
            if (superseded.Count > 0)
                detail += $"; superseded {string.Join(",", superseded)}";
        }

        if (claim.Manual && now - claim.DueAt > TimeSpan.FromMinutes(1))
        {
            var late = FormatLate(now - claim.DueAt);
            detail = string.IsNullOrEmpty(detail) ? $"fired {late} late" : $"{detail}; fired {late} late";
        }
        else if (!claim.Manual && schedule.Repeat == ScheduleRepeat.Once && now - claim.DueAt > TimeSpan.FromMinutes(1))
        {
            var late = FormatLate(now - claim.DueAt);
            detail = string.IsNullOrEmpty(detail) ? $"fired {late} late" : $"{detail}; fired {late} late";
        }

        await CompleteFireAsync(claim.ScheduleId, claim.FireNumber, outcome, detail, queuedId, null, ct);
    }

    private async Task FireCardAsync(Schedule schedule, FireClaim claim, DateTime now, CancellationToken ct)
    {
        if (schedule.CardId is not Guid cardId)
        {
            await SkipTargetGoneAsync(schedule, claim, "schedule has no card", ct);
            return;
        }

        var card = await _store.FindFireCardAsync(cardId, ct);
        if (card is null)
        {
            await SkipTargetGoneAsync(schedule, claim, "card is gone", ct);
            return;
        }

        var skipReason = TargetGoneReason(card);
        if (skipReason is not null)
        {
            await SkipTargetGoneAsync(schedule, claim, skipReason, ct);
            return;
        }

        var target = schedule.TargetStatus
            ?? throw new InvalidOperationException("Card schedule has no target status.");
        var reason =
            $"Scheduled · {schedule.Name} · fire #{claim.FireNumber}";

        try
        {
            switch (schedule.Start)
            {
                case ScheduleStart.None:
                {
                    var moved = await _cards.ApplyAutomatedMoveAsync(
                        cardId, target, reason, SchedulerActor, ct);
                    var detail = moved
                        ? $"moved {card.Status} → {target}"
                        : $"already {target}";
                    await CompleteFireAsync(
                        schedule.Id, claim.FireNumber, ScheduleFireOutcome.Moved, detail, null, null, ct);
                    return;
                }
                case ScheduleStart.Release:
                {
                    var moved = await _cards.ApplyAutomatedMoveAsync(
                        cardId, target, reason, SchedulerActor, ct);
                    var released = await _cards.ReleaseAutoDispatchHoldAsync(
                        cardId, $"{reason} — auto-dispatch hold released", SchedulerActor, ct);
                    var detail = moved
                        ? $"moved {card.Status} → {target}"
                        : $"already {target}";
                    detail += released ? "; auto-dispatch hold released" : "; hold already clear";
                    await CompleteFireAsync(
                        schedule.Id, claim.FireNumber, ScheduleFireOutcome.Released, detail, null, null, ct);
                    return;
                }
                case ScheduleStart.Spawn:
                {
                    var spawned = await _cards.SpawnAsync(cardId, new SpawnCardRequest(), ct);
                    await CompleteFireAsync(
                        schedule.Id,
                        claim.FireNumber,
                        ScheduleFireOutcome.Spawned,
                        $"spawned session {spawned.SessionId:D}",
                        null,
                        spawned.SessionId,
                        ct);
                    return;
                }
                default:
                    await CompleteFireAsync(
                        schedule.Id, claim.FireNumber, ScheduleFireOutcome.Failed,
                        $"unknown start mode '{schedule.Start}'", null, null, ct);
                    return;
            }
        }
        catch (HttpException ex) when (ex.StatusCode == 409)
        {
            // Quota / model-hold 409 is a refusal. Never reroute (AGENTS.md).
            var code = ex.Code ?? "conflict";
            await CompleteFireAsync(
                schedule.Id,
                claim.FireNumber,
                ScheduleFireOutcome.Refused,
                $"{code}: {ex.Message}",
                null,
                null,
                ct);
        }
    }

    /// <summary>
    /// GitHub #98: create the schedule's agent task, as <c>POST /api/agent-tasks</c> would. Pipeline caps, quota and model holds
    /// apply; a 409 is a Refused fire (the next occurrence tries again), never rerouted. With SkipIfPreviousOpen, a fire whose
    /// previous fire's task is still open is skipped.
    /// </summary>
    private async Task FireDelegateAsync(Schedule schedule, FireClaim claim, CancellationToken ct)
    {
        if (_delegates is null || DelegateRequestOf(schedule) is not { } request)
        {
            await CompleteFireAsync(schedule.Id, claim.FireNumber, ScheduleFireOutcome.Failed,
                "the schedule has no delegate task request", null, null, ct);
            return;
        }

        if (schedule.SkipIfPreviousOpen)
        {
            var previous = await _store.FindPreviousTaskAsync(schedule.Id, claim.FireNumber, ct);
            if (previous?.TargetId is Guid open && await _delegates.IsOpenAsync(open, ct))
            {
                await CompleteFireAsync(schedule.Id, claim.FireNumber, ScheduleFireOutcome.SkippedPreviousOpen,
                    $"task {open:D} from fire #{previous.FireNumber} is still open", null, null, ct);
                return;
            }
        }

        // GitHub #185: an event-triggered Delegate schedule's goal and title may use the event's fields.
        if (ScheduleTriggers.Deserialize(claim.EventJson) is { } fields)
            request = request with { Goal = ScheduleTriggers.Render(request.Goal, fields), Title = request.Title is null ? null : ScheduleTriggers.Render(request.Title, fields) };

        try
        {
            var taskId = await _delegates.CreateAsync(request, ct);
            await CompleteFireAsync(schedule.Id, claim.FireNumber, ScheduleFireOutcome.Delegated,
                $"created {request.Role} task {taskId:D}", null, null, ct, createdTaskId: taskId);
        }
        catch (HttpException ex) when (ex.StatusCode is 409 or 422 or 403)
        {
            // Caps, quota, model holds and validation are refusals: recorded, never retried here, never rerouted.
            await CompleteFireAsync(schedule.Id, claim.FireNumber, ScheduleFireOutcome.Refused,
                $"{ex.Code ?? "refused"}: {ex.Message}", null, null, ct);
        }
    }

    /// <summary>
    /// GitHub #69: start the schedule's review run (a PR or a Local commit pair, optionally on a named workflow revision and
    /// as a dry run). A refusal (validation, scope) is recorded as Refused; with SkipIfPreviousOpen, a fire whose previous
    /// run is still queued or running is skipped.
    /// </summary>
    private async Task FireReviewRunAsync(Schedule schedule, FireClaim claim, CancellationToken ct)
    {
        if (_reviewRuns is null || ReviewRunRequestOf(schedule) is not { } request)
        {
            await CompleteFireAsync(schedule.Id, claim.FireNumber, ScheduleFireOutcome.Failed,
                "the schedule has no review run request", null, null, ct);
            return;
        }

        if (schedule.SkipIfPreviousOpen)
        {
            var previous = await _store.FindPreviousReviewRunAsync(schedule.Id, claim.FireNumber, ct);
            if (previous?.TargetId is Guid open && await _reviewRuns.IsOpenAsync(open, ct))
            {
                await CompleteFireAsync(schedule.Id, claim.FireNumber, ScheduleFireOutcome.SkippedPreviousOpen,
                    $"review run {open:D} from fire #{previous.FireNumber} is still running", null, null, ct);
                return;
            }
        }

        try
        {
            var runId = await _reviewRuns.CreateAsync(request, $"schedule:{schedule.Id:N}", ct);
            await CompleteFireAsync(schedule.Id, claim.FireNumber, ScheduleFireOutcome.ReviewStarted,
                $"started {(request.DryRun ? "dry-run " : "")}review run {runId:D} of {DescribeReviewTarget(request)}", null, null, ct,
                createdReviewRunId: runId);
        }
        catch (HttpException ex) when (ex.StatusCode is 409 or 422 or 403 or 404)
        {
            await CompleteFireAsync(schedule.Id, claim.FireNumber, ScheduleFireOutcome.Refused,
                $"{ex.Code ?? "refused"}: {ex.Message}", null, null, ct);
        }
    }

    private static string DescribeReviewTarget(ScheduledReviewRunRequest request) =>
        request.PrNumber is { } pr ? $"{request.Repo}#{pr}" : $"{request.Repo} {request.BaseSha}..{request.HeadSha ?? "HEAD"}";

    /// <summary>A ReviewRun schedule's request: GitHub needs a PR number, Local a base; the rest is checked when it fires.</summary>
    private static void ApplyReviewRunFields(Schedule row, ScheduledReviewRunRequest? request, bool skipIfPreviousOpen)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.Repo))
            throw new ValidationException(nameof(CreateScheduleRequest.ReviewRun), "A ReviewRun schedule needs reviewRun.repo.");
        if (request.Host == ReviewHost.GitHub && request.PrNumber is not > 0)
            throw new ValidationException(nameof(CreateScheduleRequest.ReviewRun), "A GitHub review needs reviewRun.prNumber.");
        if (request.Host == ReviewHost.Local && string.IsNullOrWhiteSpace(request.BaseSha))
            throw new ValidationException(nameof(CreateScheduleRequest.ReviewRun), "A Local review needs reviewRun.baseSha (a commit or ref).");
        row.ReviewRunRequestJson = JsonSerializer.Serialize(request, ScheduledDelegates.Json);
        row.SkipIfPreviousOpen = skipIfPreviousOpen;
    }

    internal static ScheduledReviewRunRequest? ReviewRunRequestOf(Schedule schedule)
    {
        if (string.IsNullOrWhiteSpace(schedule.ReviewRunRequestJson))
            return null;
        try
        {
            return JsonSerializer.Deserialize<ScheduledReviewRunRequest>(schedule.ReviewRunRequestJson, ScheduledDelegates.Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static CreateAgentTaskRequest? DelegateRequestOf(Schedule schedule)
    {
        if (string.IsNullOrWhiteSpace(schedule.DelegateRequestJson))
            return null;
        try
        {
            return JsonSerializer.Deserialize<CreateAgentTaskRequest>(schedule.DelegateRequestJson, ScheduledDelegates.Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? TargetGoneReason(Card card)
    {
        if (card.ArchivedAt is not null)
            return "card is archived";
        if (card.OwnerSessionId is not null)
            return "card is owned by a live session";
        if (card.Status is CardStatus.Done or CardStatus.Canceled)
            return $"card is terminal ({card.Status})";
        if (card.Status is CardStatus.NeedsDecision)
            return "card is parked on NeedsDecision";
        return null;
    }

    private async Task SkipTargetGoneAsync(
        Schedule schedule, FireClaim claim, string reason, CancellationToken ct)
    {
        if (schedule.Repeat == ScheduleRepeat.Once)
        {
            schedule.Enabled = false;
            schedule.NextFireAt = null;
            schedule.UpdatedAt = UtcNow();
            schedule.ConcurrencyToken = Guid.NewGuid();
            await _unitOfWork.SaveAsync(ct);
        }

        await CompleteFireAsync(
            schedule.Id, claim.FireNumber, ScheduleFireOutcome.SkippedTargetGone, reason, null, null, ct);
    }

    internal static (string Header, string Body) BuildPromptBody(
        Schedule schedule, FireClaim claim, DateTime firedAt)
    {
        var describe = ScheduleRecurrence.Describe(schedule);
        var late = firedAt - claim.DueAt;
        var lateStamp = late > TimeSpan.FromMinutes(1)
            ? $", fired {firedAt:HH:mm:ss} ({FormatLate(late)} late)"
            : $", fired {firedAt:HH:mm:ss}";
        var banner =
            $"[scheduled: {schedule.Name} · {describe} · fire #{claim.FireNumber} · due {claim.DueAt:HH:mm}{lateStamp}]";
        var header = $"Scheduled · {schedule.Name}";
        // GitHub #185: an event fire fills {{card.title}}, {{task.result}} ... from the event that armed it.
        var prompt = ScheduleTriggers.Render(schedule.PromptText ?? "", ScheduleTriggers.Deserialize(claim.EventJson));
        return (header, $"{banner}\n{prompt}");
    }

    internal static string FormatLate(TimeSpan late)
    {
        if (late < TimeSpan.Zero)
            late = TimeSpan.Zero;
        var hours = (int)late.TotalHours;
        var minutes = late.Minutes;
        if (hours > 0)
            return $"{hours}h{minutes:D2}m";
        if (minutes > 0)
            return $"{minutes}m";
        return $"{Math.Max(1, (int)late.TotalSeconds)}s";
    }

    private async Task CompleteFireAsync(
        Guid scheduleId,
        int fireNumber,
        ScheduleFireOutcome outcome,
        string? detail,
        Guid? queuedMessageId,
        Guid? spawnedSessionId,
        CancellationToken ct,
        Guid? createdTaskId = null,
        Guid? createdReviewRunId = null)
    {
        var now = UtcNow();
        var fire = await _store.FindFireAsync(scheduleId, fireNumber, ct);
        if (fire is not null)
        {
            fire.Outcome = outcome;
            fire.Detail = detail;
            fire.CompletedAt = now;
            fire.QueuedMessageId = queuedMessageId;
            fire.SpawnedSessionId = spawnedSessionId;
            fire.CreatedTaskId = createdTaskId;
            fire.CreatedReviewRunId = createdReviewRunId;
        }

        var schedule = await _store.FindTrackedAsync(scheduleId, ct);
        if (schedule is not null)
        {
            schedule.LastOutcome = outcome;
            schedule.LastOutcomeDetail = detail is { Length: > 2000 } ? detail[..2000] : detail;
            schedule.UpdatedAt = now;
        }

        await _unitOfWork.SaveAsync(ct);
        if (schedule is not null)
            await PublishChangedAsync(schedule, ct);
    }

    public async Task PruneFiresAsync(CancellationToken ct)
    {
        var keep = Math.Max(1, _settings.FireHistoryKeep);
        var scheduleIds = await _store.ListIdsAsync(ct);
        foreach (var id in scheduleIds)
        {
            var extra = await _store.FindExtraFireIdsAsync(id, keep, ct);
            if (extra.Count == 0)
                continue;
            await _store.DeleteFiresAsync(extra, ct);
        }
    }

    public async Task<IReadOnlyList<ScheduleDto>> ListAsync(
        Guid? agentId, Guid? cardId, Guid? boardId, bool? enabled, CancellationToken ct,
        SchedulePrincipal? principal = null, string? owner = null, ScheduleKind? kind = null)
    {
        var rows = await _store.ListAsync(agentId, cardId, boardId, enabled, ct);
        // GitHub #185: the page's owner and kind filters, and a non-admin caller sees only what it may change.
        if (kind is { } k)
            rows = rows.Where(s => s.Kind == k).ToList();
        if (!string.IsNullOrWhiteSpace(owner))
        {
            var who = owner.Trim();
            rows = rows.Where(s => string.Equals(s.CreatorLogin, who, StringComparison.OrdinalIgnoreCase)
                || string.Equals(s.CreatedBy, who, StringComparison.OrdinalIgnoreCase)
                || string.Equals(s.Agent?.OwnerLogin, who, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        if (principal is { IsAdmin: false })
        {
            var delegates = await DelegatesOfAsync(principal, ct);
            rows = rows.Where(s => MayView(principal, s, delegates)).ToList();
        }

        return rows.Select(s => ToDto(s)).ToList();
    }

    public async Task<ScheduleDto> GetAsync(Guid id, CancellationToken ct, SchedulePrincipal? principal = null)
    {
        var row = await _store.FindWithTargetsAsync(id, ct)
            ?? throw new NotFoundException(nameof(Schedule), id);
        if (principal is { IsAdmin: false } && !MayView(principal, row, await DelegatesOfAsync(principal, ct)))
            throw new NotFoundException(nameof(Schedule), id);
        var fires = await _store.ListRecentFiresAsync(id, ct);
        return ToDto(row, fires);
    }

    // ---- GitHub #185: who may see and change a schedule ----

    private async Task<IReadOnlySet<Guid>?> DelegatesOfAsync(SchedulePrincipal principal, CancellationToken ct) =>
        principal.Kind == ScheduleCreatorKind.Task
            ? await _store.ListDelegateAgentIdsAsync(principal.TaskId, principal.SessionId, ct)
            : null;

    private static bool MayView(SchedulePrincipal principal, Schedule row, IReadOnlySet<Guid>? delegates)
    {
        if (principal.IsAdmin || ScheduleAccess.IsCreator(principal, row))
            return true;
        if (row.Agent is { } agent)
            return ScheduleAccess.RefuseAgent(principal, agent.Id, agent.Name, agent.OwnerLogin, delegates) is null;
        return false;
    }

    /// <summary>
    /// GitHub #185: refuses (403) a schedule the caller may not make or change. A BYOA key needs the spend-bearing scope
    /// (<c>schedules.spend</c>, or <c>experiments.run</c>) for a schedule that spends and <c>cards.write</c> for a card
    /// schedule, whatever its owner; only an orchestrator token may schedule delegate tasks; then the target rule
    /// (<see cref="ScheduleAccess"/>) applies to everyone but admins.
    /// </summary>
    private async Task RequireMayTargetAsync(Schedule row, SchedulePrincipal principal, CancellationToken ct)
    {
        // GitHub #257: a Command schedule runs code; it has no agent or card target.
        if (row.Kind == ScheduleKind.Command)
        {
            RequireMayRunCommands(principal);
            return;
        }

        if (principal.Kind == ScheduleCreatorKind.ByoaKey)
        {
            var held = principal.Scopes ?? [];
            if (ScheduleAccess.Spends(row.Kind, row.Start)
                && !ByoaScopes.Grants(held, ByoaScopes.SchedulesSpend) && !ByoaScopes.Grants(held, ByoaScopes.ExperimentsRun))
            {
                throw new ForbiddenException(
                    $"A {row.Kind} schedule{(row.Kind == ScheduleKind.Card ? $" with start {row.Start}" : "")} spends on every fire: it needs the BYOA scope "
                    + $"{ByoaScopes.SchedulesSpend} (or {ByoaScopes.ExperimentsRun}) and acceptSpend; the key holds {string.Join(", ", held)}.",
                    "byoa_scope_required");
            }

            if (row.Kind == ScheduleKind.Card && !ByoaScopes.Grants(held, ByoaScopes.CardsWrite))
            {
                throw new ForbiddenException(
                    $"A card schedule edits the card: it needs the BYOA scope {ByoaScopes.CardsWrite}; the key holds {string.Join(", ", held)}.",
                    "byoa_scope_required");
            }
        }

        if (principal.IsAdmin)
            return;
        if (row.Kind == ScheduleKind.Delegate && principal.Kind == ScheduleCreatorKind.Task && !principal.MayDelegate)
            throw new ForbiddenException("Only an orchestrator may schedule delegate tasks.", "schedule_target_forbidden");

        if (row.AgentId is Guid agentId && (row.Agent ?? await _store.FindAgentAsync(agentId, ct)) is { } agent
            && ScheduleAccess.RefuseAgent(principal, agent.Id, agent.Name, agent.OwnerLogin, await DelegatesOfAsync(principal, ct)) is { } refusal)
        {
            throw new ForbiddenException(refusal, "schedule_target_forbidden");
        }

        if (row.CardId is Guid cardId && (row.Card ?? await _store.FindPreviewCardAsync(cardId, ct)) is { AssignedAgent: { } assigned } card
            && ScheduleAccess.RefuseCard(principal, card.Identifier, assigned.Id, assigned.Name, assigned.OwnerLogin) is { } cardRefusal)
        {
            throw new ForbiddenException(cardRefusal, "schedule_target_forbidden");
        }
    }

    /// <summary>GitHub #185: changing (edit, enable, fire now, remove) needs the target rule, or being the schedule's creator.</summary>
    private async Task RequireMayChangeAsync(Schedule row, SchedulePrincipal? principal, CancellationToken ct)
    {
        if (principal is null)
            return;
        // GitHub #257: being its creator is not enough to change a schedule that runs code.
        if (row.Kind == ScheduleKind.Command)
        {
            RequireMayRunCommands(principal);
            return;
        }

        if (!principal.IsAdmin && ScheduleAccess.IsCreator(principal, row))
        {
            // Its own schedule: only the key's scopes still apply.
            if (principal.Kind == ScheduleCreatorKind.ByoaKey)
                await RequireMayTargetAsync(row, principal with { IsAdmin = true }, ct);
            return;
        }

        await RequireMayTargetAsync(row, principal, ct);
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct, SchedulePrincipal? principal = null)
    {
        if (principal is not null)
            await RequireMayChangeAsync(await _store.FindDetachedAsync(id, ct) ?? throw new NotFoundException(nameof(Schedule), id), principal, ct);
        var existing = await _store.FindTargetsAsync(id, ct)
            ?? throw new NotFoundException(nameof(Schedule), id);
        var rows = await _store.DeleteAsync(id, ct);
        if (rows == 0)
            throw new NotFoundException(nameof(Schedule), id);
        await _eventBus.PublishToAllAsync(
            "ScheduleChanged",
            new { scheduleId = existing.Id, agentId = existing.AgentId, cardId = existing.CardId },
            ct);
    }

    public async Task<SchedulePreviewDto> PreviewRequestAsync(CreateScheduleRequest request, CancellationToken ct, SchedulePrincipal? principal = null)
    {
        var now = UtcNow();
        var draft = await BuildFromRequestAsync(request, now, persist: false, ct, principal);
        return await BuildPreviewAsync(draft, ct);
    }

    public async Task<SchedulePreviewDto> PreviewExistingAsync(Guid id, CancellationToken ct, SchedulePrincipal? principal = null)
    {
        var row = await _store.FindWithTargetsAsync(id, ct)
            ?? throw new NotFoundException(nameof(Schedule), id);
        if (principal is { IsAdmin: false } && !MayView(principal, row, await DelegatesOfAsync(principal, ct)))
            throw new NotFoundException(nameof(Schedule), id);
        return await BuildPreviewAsync(row, ct);
    }

    public async Task<ScheduleDto> CreateAsync(CreateScheduleRequest request, CancellationToken ct, SchedulePrincipal? principal = null)
    {
        var now = UtcNow();
        var row = await BuildFromRequestAsync(request, now, persist: true, ct, principal);
        _store.Add(row);
        await _unitOfWork.SaveAsync(ct);
        await PublishChangedAsync(row, ct);
        return ToDto(row);
    }

    public async Task<ScheduleDto> PatchAsync(Guid id, PatchScheduleRequest request, CancellationToken ct, SchedulePrincipal? principal = null)
    {
        var row = await _store.FindTrackedAsync(id, ct)
            ?? throw new NotFoundException(nameof(Schedule), id);
        if (row.ConcurrencyToken != request.ConcurrencyToken)
            throw new ConflictException("The schedule was modified; refresh and retry.");
        await RequireMayChangeAsync(row, principal, ct);

        var now = UtcNow();
        var recurrenceChanged = false;

        // GitHub #185: relative one-off, idle-aware delivery, the event trigger and the creator-end policy.
        if (request.InMinutes is { } inMinutes)
        {
            row.Repeat = ScheduleRepeat.Once;
            row.FireAt = now.AddMinutes(RequireInMinutes(inMinutes));
            recurrenceChanged = true;
        }

        if (request.WaitForIdle is { } waitForIdle)
            row.WaitForIdle = RequirePromptOnly(row.Kind, waitForIdle, nameof(PatchScheduleRequest.WaitForIdle));
        if (request.SkipIfActive is { } skipIfActive)
            row.SkipIfActive = RequirePromptOnly(row.Kind, skipIfActive, nameof(PatchScheduleRequest.SkipIfActive));
        if (request.OnCreatorEnd is { } onCreatorEnd)
            row.OnCreatorEnd = onCreatorEnd;
        if (request.TriggerEvent is not null || request.TriggerSubject is not null || request.TriggerFilter is not null || request.TriggerOnce is not null)
        {
            var effectiveRepeat = request.Repeat ?? row.Repeat;
            if (effectiveRepeat != ScheduleRepeat.Event)
                throw new ValidationException(nameof(PatchScheduleRequest.TriggerEvent), "Only a Repeat=Event schedule has a trigger.");
            row.TriggerEvent = request.TriggerEvent ?? row.TriggerEvent;
            if (request.TriggerSubject is not null)
                row.TriggerSubject = await NormalizeSubjectAsync(row.TriggerEvent, request.TriggerSubject, ct);
            if (request.TriggerFilter is not null)
                row.TriggerFilter = TrimTo(request.TriggerFilter, 200);
            if (request.TriggerOnce is { } once)
                row.TriggerOnce = once;
            recurrenceChanged = true;
        }

        if (request.SkipIfPreviousOpen is { } promptSkip && row.Kind == ScheduleKind.Prompt)
            row.SkipIfPreviousOpen = promptSkip;
        if ((request.Repeat ?? row.Repeat) == ScheduleRepeat.Event && (request.TriggerEvent ?? row.TriggerEvent) is null)
            throw new ValidationException(nameof(PatchScheduleRequest.TriggerEvent), "Repeat=Event requires triggerEvent.");
        if (request.Name is not null)
            row.Name = RequireName(request.Name);
        if (request.PromptText is not null)
        {
            row.PromptText = RequirePrompt(request.PromptText);
            if (row.AgentId is Guid agentId)
                await RefuseForbiddenBodyAsync(agentId, row.PromptText, ct);
        }

        if (request.WhenTargetDown is { } down)
            row.WhenTargetDown = down;
        if (request.TimeZoneId is not null)
        {
            row.TimeZoneId = RequireZone(request.TimeZoneId);
            recurrenceChanged = true;
        }

        if (request.Repeat is { } repeat)
        {
            row.Repeat = repeat;
            recurrenceChanged = true;
        }

        if (request.FireAt is { } fireAt)
        {
            row.FireAt = AsUtc(fireAt);
            recurrenceChanged = true;
        }

        if (request.EveryMinutes is { } every)
        {
            row.EveryMinutes = RequireEvery(every);
            recurrenceChanged = true;
        }

        if (request.AnchorAt is { } anchor)
        {
            row.AnchorAt = AsUtc(anchor);
            recurrenceChanged = true;
        }

        if (request.AtLocal is not null)
        {
            row.AtLocal = RequireAtLocal(request.AtLocal);
            recurrenceChanged = true;
        }

        if (request.DaysOfWeek is { } days)
        {
            row.DaysOfWeek = days;
            recurrenceChanged = true;
        }

        if (request.MissedGraceMinutes is { } grace)
            row.MissedGraceMinutes = grace < 0 ? throw new ValidationException(
                nameof(PatchScheduleRequest.MissedGraceMinutes), "MissedGraceMinutes cannot be negative.") : grace;

        var storedDelegate = row.DelegateRequestJson;
        if (row.Kind == ScheduleKind.Command && (request.Command is not null || request.SkipIfPreviousOpen is not null))
        {
            await ApplyCommandFieldsAsync(row, request.Command ?? CommandRequestOf(row), persist: true, warnings: null, ct);
            if (request.SkipIfPreviousOpen is { } commandSkip)
                row.SkipIfPreviousOpen = commandSkip;
        }
        else if (request.Command is not null)
        {
            throw new ValidationException(nameof(PatchScheduleRequest.Command), "Only a Command schedule has a command.");
        }
        else if (row.Kind == ScheduleKind.ReviewRun && (request.ReviewRun is not null || request.SkipIfPreviousOpen is not null))
        {
            ApplyReviewRunFields(row, request.ReviewRun ?? ReviewRunRequestOf(row), request.SkipIfPreviousOpen ?? row.SkipIfPreviousOpen);
        }
        else if (request.ReviewRun is not null)
        {
            throw new ValidationException(nameof(PatchScheduleRequest.ReviewRun), "Only a ReviewRun schedule has a review run request.");
        }
        else if (request.Delegate is not null || (request.SkipIfPreviousOpen is not null && row.Kind != ScheduleKind.Prompt))
        {
            if (row.Kind != ScheduleKind.Delegate)
                throw new ValidationException(nameof(PatchScheduleRequest.Delegate), "Only a Delegate schedule has a delegate task request.");
            ApplyDelegateFields(row, request.Delegate ?? DelegateRequestOf(row), request.SkipIfPreviousOpen ?? row.SkipIfPreviousOpen);
        }

        var enabling = request.Enabled == true && !row.Enabled;
        if (request.Enabled is { } enabled)
            row.Enabled = enabled;

        // GitHub #98 (CARD-2193): a Delegate schedule starts a paid task each fire. A changed task request (role, kind, model,
        // runner, goal ...) or a re-enable is spend the operator has not accepted yet, so it needs acceptSpend like a create.
        if (row.Kind == ScheduleKind.Delegate)
        {
            var delegateChanged = !string.Equals(storedDelegate, row.DelegateRequestJson, StringComparison.Ordinal);
            if ((delegateChanged || enabling) && !request.AcceptSpend)
            {
                var preview = await BuildPreviewAsync(row, ct);
                await _store.ReloadAsync(row, ct); // the refused patch leaves the tracked row as stored
                throw new SpendUnacknowledgedException(preview);
            }

            if (request.AcceptSpend)
            {
                row.SpendAcceptedAt = now;
                row.SpendAcceptedBy = principal is null ? "operator" : principal.CreatedByText();
            }
        }

        if (enabling || recurrenceChanged)
            row.NextFireAt = ScheduleRecurrence.InitialNextFireAt(row, now);

        row.UpdatedAt = now;
        row.ConcurrencyToken = Guid.NewGuid();
        await _unitOfWork.SaveAsync(ct);
        await PublishChangedAsync(row, ct);
        return ToDto(row);
    }

    private async Task<Schedule> BuildFromRequestAsync(
        CreateScheduleRequest request, DateTime now, bool persist, CancellationToken ct, SchedulePrincipal? principal = null)
    {
        principal ??= SchedulePrincipal.Operator;
        // GitHub #185: a name is optional; "in 30m: check the build" stands in.
        var name = RequireName(string.IsNullOrWhiteSpace(request.Name) ? DefaultName(request) : request.Name);
        var zoneId = string.IsNullOrWhiteSpace(request.TimeZoneId)
            ? ResolveDefaultTimeZone()
            : RequireZone(request.TimeZoneId);
        var repeat = request.Repeat;
        if (request.InMinutes is not null && repeat != ScheduleRepeat.Once)
            throw new ValidationException(nameof(CreateScheduleRequest.InMinutes), "inMinutes is a one-off: use it with Repeat=Once.");

        var row = new Schedule
        {
            Id = Guid.NewGuid(),
            Name = name,
            Kind = request.Kind,
            Repeat = repeat,
            TimeZoneId = zoneId,
            Enabled = true,
            CreatedBy = TrimTo(request.CreatedBy, MaxCreatedByLength) ?? TrimTo(principal.CreatedByText(), MaxCreatedByLength),
            CreatedAt = now,
            UpdatedAt = now,
            ConcurrencyToken = Guid.NewGuid(),
            DaysOfWeek = request.DaysOfWeek ?? 0,
            Start = ScheduleStart.None,
            // GitHub #185: who made it.
            CreatorKind = principal.Kind,
            CreatorLogin = TrimTo(principal.Login, MaxCreatedByLength),
            CreatorTaskId = principal.TaskId,
            CreatorSessionId = principal.SessionId,
            CreatorAgentId = principal.AgentId,
            CreatorByoaKeyId = principal.ByoaKeyId,
            OnCreatorEnd = request.OnCreatorEnd,
        };

        switch (request.Kind)
        {
            case ScheduleKind.Prompt:
                await ApplyPromptFieldsAsync(row, ResolveSelf(request, principal), persist, ct);
                break;
            case ScheduleKind.Card:
                await ApplyCardFieldsAsync(row, request, persist, ct);
                break;
            case ScheduleKind.Delegate:
                ApplyDelegateFields(row, request.Delegate, request.SkipIfPreviousOpen);
                if (request.AcceptSpend)
                {
                    row.SpendAcceptedAt = now;
                    row.SpendAcceptedBy = TrimTo(request.CreatedBy, MaxCreatedByLength) ?? "operator";
                }

                break;
            case ScheduleKind.ReviewRun:
                ApplyReviewRunFields(row, request.ReviewRun, request.SkipIfPreviousOpen);
                if (request.AcceptSpend)
                {
                    row.SpendAcceptedAt = now;
                    row.SpendAcceptedBy = TrimTo(request.CreatedBy, MaxCreatedByLength) ?? "operator";
                }

                break;
            case ScheduleKind.Command:
                // GitHub #257: who may run code is checked before the repo is read.
                RequireMayRunCommands(principal);
                await ApplyCommandFieldsAsync(row, request.Command, persist, warnings: null, ct);
                break;
            default:
                throw new ValidationException(
                    nameof(CreateScheduleRequest.Kind),
                    $"Unknown schedule kind '{request.Kind}'.");
        }

        if (request.Kind != ScheduleKind.Prompt)
        {
            RequirePromptOnly(request.Kind, request.WaitForIdle, nameof(CreateScheduleRequest.WaitForIdle));
            RequirePromptOnly(request.Kind, request.SkipIfActive, nameof(CreateScheduleRequest.SkipIfActive));
        }

        switch (repeat)
        {
            case ScheduleRepeat.Once when request.InMinutes is int inMinutes:
                row.FireAt = now.AddMinutes(RequireInMinutes(inMinutes));
                break;
            case ScheduleRepeat.Once:
                row.FireAt = request.FireAt is DateTime fireAt
                    ? AsUtc(fireAt)
                    : throw new ValidationException(nameof(CreateScheduleRequest.FireAt), "Once requires fireAt (UTC) or inMinutes.");
                break;
            case ScheduleRepeat.Event:
                row.TriggerEvent = request.TriggerEvent
                    ?? throw new ValidationException(nameof(CreateScheduleRequest.TriggerEvent),
                        $"Repeat=Event requires triggerEvent: {string.Join(", ", Enum.GetNames<ScheduleTriggerEvent>())}.");
                row.TriggerSubject = await NormalizeSubjectAsync(row.TriggerEvent, request.TriggerSubject, ct);
                if (row.TriggerSubject is null && !principal.IsAdmin)
                {
                    throw new ValidationException(nameof(CreateScheduleRequest.TriggerSubject),
                        "Only an admin may wait for an event on any subject; name the card, task, run, ask or pull request.");
                }

                row.TriggerFilter = TrimTo(request.TriggerFilter, 200);
                row.TriggerOnce = request.TriggerOnce;
                break;
            case ScheduleRepeat.Interval:
                row.EveryMinutes = RequireEvery(request.EveryMinutes);
                row.AnchorAt = request.AnchorAt is DateTime anchor ? AsUtc(anchor) : now;
                break;
            case ScheduleRepeat.Daily:
                row.AtLocal = RequireAtLocal(request.AtLocal);
                break;
            default:
                throw new ValidationException(nameof(CreateScheduleRequest.Repeat), $"Unknown repeat '{repeat}'.");
        }

        row.MissedGraceMinutes = request.MissedGraceMinutes
            ?? ScheduleRecurrence.DefaultMissedGraceMinutes(repeat, row.EveryMinutes);
        if (row.MissedGraceMinutes is < 0)
        {
            throw new ValidationException(
                nameof(CreateScheduleRequest.MissedGraceMinutes),
                "MissedGraceMinutes cannot be negative.");
        }

        row.NextFireAt = ScheduleRecurrence.InitialNextFireAt(row, now);

        // GitHub #185: who may schedule into which agent and card, and the BYOA scopes a spending or card schedule needs.
        await RequireMayTargetAsync(row, principal, ct);

        if (persist
            && row.Kind == ScheduleKind.Card
            && row.Start is ScheduleStart.Release or ScheduleStart.Spawn
            && !request.AcceptSpend)
        {
            throw new SpendUnacknowledgedException(await BuildPreviewAsync(row, ct));
        }

        // GitHub #98: every Delegate fire starts a paid task.
        if (persist && row.Kind == ScheduleKind.Delegate && !request.AcceptSpend)
            throw new SpendUnacknowledgedException(await BuildPreviewAsync(row, ct));

        // GitHub #69: every ReviewRun fire spends model calls.
        if (persist && row.Kind == ScheduleKind.ReviewRun && !request.AcceptSpend)
            throw new SpendUnacknowledgedException(await BuildPreviewAsync(row, ct));

        return row;
    }

    /// <summary>
    /// A Delegate schedule's task request: a goal and a working directory are required; the rest is checked by task creation
    /// at fire time. CARD-2192: a fire creates the task as a caller with no directory of its own to inherit, so a request
    /// without workingDirectory would be refused (422) at every fire; it is refused here instead.
    /// </summary>
    private static void ApplyDelegateFields(Schedule row, CreateAgentTaskRequest? request, bool skipIfPreviousOpen)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.Goal))
            throw new ValidationException(nameof(CreateScheduleRequest.Delegate), "A Delegate schedule needs delegate.goal (the task prompt).");
        if (string.IsNullOrWhiteSpace(request.WorkingDirectory))
        {
            throw new ValidationException(nameof(CreateScheduleRequest.Delegate),
                "A Delegate schedule needs delegate.workingDirectory: a fire creates its task with no caller directory to inherit.");
        }

        row.DelegateRequestJson = JsonSerializer.Serialize(request, ScheduledDelegates.Json);
        row.SkipIfPreviousOpen = skipIfPreviousOpen;
    }

    private async Task ApplyPromptFieldsAsync(
        Schedule row, CreateScheduleRequest request, bool persist, CancellationToken ct)
    {
        var prompt = RequirePrompt(request.PromptText);
        if (string.IsNullOrWhiteSpace(request.Agent))
            throw new ValidationException(nameof(CreateScheduleRequest.Agent), "Agent is required for a prompt schedule.");

        var agent = await _store.ResolveStandingAgentAsync(
            request.Agent, nameof(CreateScheduleRequest.Agent), ct);
        await RefuseForbiddenBodyAsync(agent.Id, prompt, ct);

        row.AgentId = agent.Id;
        row.Agent = persist ? null : agent;
        row.PromptText = prompt;
        row.WhenTargetDown = request.WhenTargetDown
            ?? (agent.AlwaysOn ? ScheduleWhenTargetDown.Queue : ScheduleWhenTargetDown.Skip);
        row.Start = ScheduleStart.None;
        // GitHub #185: idle-aware delivery, and skip-if-open for a prompt (the previous fire's prompt still waiting).
        row.WaitForIdle = request.WaitForIdle;
        row.SkipIfActive = request.SkipIfActive;
        row.SkipIfPreviousOpen = request.SkipIfPreviousOpen;
    }

    // ---- GitHub #185 helpers ----

    /// <summary>The most a relative one-off may be from now: 30 days.</summary>
    public const int MaxInMinutes = 43_200;

    /// <summary><c>agent: "self"</c> is the token caller's own agent.</summary>
    private static CreateScheduleRequest ResolveSelf(CreateScheduleRequest request, SchedulePrincipal principal)
    {
        if (!string.Equals(request.Agent?.Trim(), "self", StringComparison.OrdinalIgnoreCase))
            return request;
        if (principal.AgentId is not Guid self)
        {
            throw new ValidationException(nameof(CreateScheduleRequest.Agent),
                "agent \"self\" needs the caller's task or session token (ANTIPHON_TASK_TOKEN), or ANTIPHON_AGENT_ID in the CLI.");
        }

        return request with { Agent = self.ToString("D") };
    }

    private static string DefaultName(CreateScheduleRequest request)
    {
        var what = request.Kind switch
        {
            ScheduleKind.Delegate => request.Delegate?.Title ?? request.Delegate?.Goal,
            ScheduleKind.ReviewRun => request.ReviewRun?.Repo,
            ScheduleKind.Card => request.CardId,
            ScheduleKind.Command => request.Command is null ? null : $"{request.Command.Command} ({request.Command.Repo})",
            _ => request.PromptText,
        };
        var when = request.InMinutes is int minutes ? $"in {minutes}m"
            : request.Repeat == ScheduleRepeat.Event ? $"on {request.TriggerEvent}"
            : request.Repeat.ToString().ToLowerInvariant();
        var excerpt = string.IsNullOrWhiteSpace(what) ? request.Kind.ToString() : what.Trim().ReplaceLineEndings(" ");
        var text = $"{when}: {excerpt}";
        return text.Length > 80 ? text[..77] + "..." : text;
    }

    private static int RequireInMinutes(int minutes) =>
        minutes is >= 1 and <= MaxInMinutes
            ? minutes
            : throw new ValidationException(nameof(CreateScheduleRequest.InMinutes), $"inMinutes must be 1..{MaxInMinutes} (30 days).");

    private static bool RequirePromptOnly(ScheduleKind kind, bool value, string field) =>
        !value || kind == ScheduleKind.Prompt
            ? value
            : throw new ValidationException(field, $"{field} applies to a Prompt schedule (it watches the agent's session).");

    /// <summary>
    /// A trigger's subject in the form events carry: a card reference resolves to its id; a task, run or ask id is
    /// normalised; a pull request is <c>owner/repo#N</c> or <c>owner/repo</c>. Empty is any subject (null).
    /// </summary>
    private async Task<string?> NormalizeSubjectAsync(ScheduleTriggerEvent? kind, string? subject, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(subject))
            return null;
        var text = subject.Trim();
        switch (kind)
        {
            case ScheduleTriggerEvent.CardStatusChanged:
                return (await ResolveCardIdForScheduleAsync(text, ct)).ToString("D");
            case ScheduleTriggerEvent.TaskFinished or ScheduleTriggerEvent.TaskFailed
                or ScheduleTriggerEvent.ReviewRunFinished or ScheduleTriggerEvent.ReviewGateOpened
                or ScheduleTriggerEvent.AskAnswered or ScheduleTriggerEvent.AskExpired:
                return Guid.TryParse(text, out var id)
                    ? id.ToString("D")
                    : throw new ValidationException(nameof(CreateScheduleRequest.TriggerSubject), $"A {kind} trigger's subject is the id (a guid), not '{text}'.");
            case ScheduleTriggerEvent.PrPushed:
                return text.Contains('/')
                    ? text
                    : throw new ValidationException(nameof(CreateScheduleRequest.TriggerSubject), "A PrPushed trigger's subject is owner/repo#N or owner/repo.");
            default:
                return TrimTo(text, 300);
        }
    }

    private async Task ApplyCardFieldsAsync(
        Schedule row, CreateScheduleRequest request, bool persist, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.CardId))
        {
            throw new ValidationException(
                nameof(CreateScheduleRequest.CardId),
                "CardId is required for a card schedule.");
        }

        var cardId = await ResolveCardIdForScheduleAsync(request.CardId, ct);

        var target = request.TargetStatus
            ?? throw new ValidationException(
                nameof(CreateScheduleRequest.TargetStatus),
                "TargetStatus is required for a card schedule (Backlog, InProgress, or Review).");
        if (!CardActionTargets.Contains(target))
        {
            throw new ValidationException(
                nameof(CreateScheduleRequest.TargetStatus),
                "A card action cannot close a card or park it on NeedsDecision. TargetStatus must be Backlog, InProgress, or Review.");
        }

        var card = await _store.FindCardActionTargetAsync(cardId, ct)
            ?? throw new ValidationException(
                nameof(CreateScheduleRequest.CardId),
                $"No card matches '{cardId}'.");

        row.CardId = card.Id;
        row.Card = persist ? null : card;
        row.TargetStatus = target;
        row.Start = request.Start;
        row.WhenTargetDown = ScheduleWhenTargetDown.Skip;
        if (request.Start is ScheduleStart.Release or ScheduleStart.Spawn && request.AcceptSpend)
        {
            row.SpendAcceptedAt = UtcNow();
            row.SpendAcceptedBy = TrimTo(request.CreatedBy, MaxCreatedByLength) ?? "operator";
        }
    }

    /// <summary>
    /// Resolves a schedule <c>cardId</c> body/query field. Garbage stays 422 keyed on
    /// <c>CardId</c>; an unknown guid/identifier is also 422 (the resource is the schedule);
    /// an ambiguous identifier stays 409 <c>card_identifier_ambiguous</c>.
    /// </summary>
    internal async Task<Guid> ResolveCardIdForScheduleAsync(string raw, CancellationToken ct)
    {
        try
        {
            if (_cardService is null)
                throw new InvalidOperationException("CardService is required to resolve a schedule cardId.");
            return await _cardService.ResolveCardIdAsync(raw, ct);
        }
        catch (ValidationException ex)
        {
            var message = ex.Errors.SelectMany(e => e.Value).FirstOrDefault() ?? ex.Message;
            throw new ValidationException(nameof(CreateScheduleRequest.CardId), message);
        }
        catch (NotFoundException ex)
        {
            throw new ValidationException(nameof(CreateScheduleRequest.CardId), ex.Message);
        }
    }

    private async Task RefuseForbiddenBodyAsync(Guid agentId, string prompt, CancellationToken ct)
    {
        var kind = await _store.FindAgentKindAsync(agentId, ct);
        if (kind is AgentKind k
            && SessionMessageQueueService.TryGetForbiddenReason(k, prompt, out var reason))
        {
            throw new ValidationException(nameof(CreateScheduleRequest.PromptText), reason);
        }
    }

    private async Task<SchedulePreviewDto> BuildPreviewAsync(Schedule schedule, CancellationToken ct)
    {
        var now = UtcNow();
        var next = ScheduleRecurrence.NextOccurrences(schedule, now, 3)
            .Select(utc => new ScheduleOccurrenceDto(utc, ScheduleRecurrence.ToLocal(utc, schedule.TimeZoneId)))
            .ToList();

        Agent? agent = schedule.Agent;
        if (agent is null && schedule.AgentId is Guid agentId)
            agent = await _store.FindAgentAsync(agentId, ct);

        Card? card = schedule.Card;
        if (card is null && schedule.CardId is Guid cardId)
        {
            card = await _store.FindPreviewCardAsync(cardId, ct);
        }

        Guid? sessionId = null;
        AgentSession? session = null;
        var live = false;
        if (agent is not null && Guid.TryParse(agent.PersistentSessionId, out var parsed))
        {
            sessionId = parsed;
            session = await _store.FindSessionAsync(parsed, ct);
            live = session is not null && _runtime.IsLiveOrUnknown(session);
        }

        var warnings = new List<string>();
        string effect;
        string spend;
        var willStart = false;
        string? willMove = null;
        SchedulePreviewEnvironmentDto? environment = null;

        if (schedule.Kind == ScheduleKind.Card)
        {
            (effect, spend, willStart, willMove, environment) =
                await DescribeCardPreviewAsync(schedule, card, warnings, ct);
        }
        else if (schedule.Kind == ScheduleKind.Delegate)
        {
            // GitHub #98: each fire creates a paid task now.
            spend = "immediate task";
            var request = DelegateRequestOf(schedule);
            var what = request?.Title is { Length: > 0 } title ? title : Excerpt(request?.Goal);
            effect = request is null
                ? "no delegate task request"
                : $"will create a {request.Role} task ({request.AgentKind?.ToString() ?? "role default"} kind) each fire: {what}; spend: immediate task";
            warnings.Add("Pipeline, stage and host caps, quotas and model holds apply at fire time; a refusal is recorded as Refused and the next occurrence tries again.");
            if (schedule.SkipIfPreviousOpen)
                warnings.Add("A fire is skipped while the previous fire's task is still open.");
        }
        else if (schedule.Kind == ScheduleKind.Command)
        {
            (effect, spend) = await DescribeCommandPreviewAsync(schedule, warnings, ct);
        }
        else if (schedule.Kind == ScheduleKind.ReviewRun)
        {
            // GitHub #69: each fire starts a review run, which calls models.
            spend = "immediate review run";
            var request = ReviewRunRequestOf(schedule);
            effect = request is null
                ? "no review run request"
                : $"will start a {(request.DryRun ? "dry-run " : "")}review of {DescribeReviewTarget(request)} each fire"
                  + (request.WorkflowRevisionId is { } revision ? $" on workflow revision {revision:D}" : " on the repository's current workflow")
                  + "; spend: immediate review run";
            warnings.Add("A PR that already has an open live run gets that run back, not a new one; a dry run always starts a new run.");
            if (schedule.SkipIfPreviousOpen)
                warnings.Add("A fire is skipped while the previous fire's run is still queued or running.");
        }
        else
        {
            spend = "none";
            // GitHub #98: a prompt to a standing orchestrator can start paid delegates of its own.
            if (agent is not null && await _store.IsKeepSixAsync(agent.Id, ct))
            {
                spend = "possible";
                warnings.Add($"{agent.Name} is an orchestrator: the prompt may make it delegate paid tasks. A Delegate schedule previews that spend.");
            }
            if (agent is null)
            {
                warnings.Add("No agent is attached.");
                effect = "no target";
            }
            else if (sessionId is null)
            {
                warnings.Add("The agent has never launched; a fire will skip.");
                effect = $"will enqueue WhenIdle onto {agent.Name}";
            }
            else if (!live && schedule.WhenTargetDown == ScheduleWhenTargetDown.Skip)
            {
                warnings.Add("The agent is down; WhenTargetDown=Skip will record SkippedNoSession.");
                effect = $"will enqueue WhenIdle onto {agent.Name}";
            }
            else if (!live)
            {
                warnings.Add("The agent is down; the prompt will wait on the persistent session for relaunch.");
                effect = $"will enqueue WhenIdle onto {agent.Name}";
            }
            else
            {
                effect = $"will enqueue WhenIdle onto {agent.Name}";
            }
        }

        // GitHub #185.
        if (schedule.Repeat == ScheduleRepeat.Event)
            warnings.Add($"Fires {ScheduleTriggers.Describe(schedule)}, with the same delivery options as a time schedule; it has no clock occurrences.");
        if (schedule.WaitForIdle)
            warnings.Add("Waits until the agent is idle after each due time; the fire happens then.");
        if (schedule.SkipIfActive)
            warnings.Add("Skipped when the agent's session has had activity since the schedule was made (or since its previous fire).");

        return new SchedulePreviewDto(
            next,
            new ScheduleTargetDto(
                agent?.Id,
                agent?.Name,
                agent is null ? null : live,
                agent?.AlwaysOn,
                session?.Status.ToString(),
                card?.Id ?? schedule.CardId,
                card?.Identifier,
                card?.Status,
                card?.ArchivedAt is not null,
                card?.BoardColumn?.Name,
                card?.OwnerSessionId),
            effect,
            spend,
            warnings,
            willStart,
            willMove,
            environment);
    }

    private async Task<(
        string Effect,
        string Spend,
        bool WillStartSession,
        string? WillMove,
        SchedulePreviewEnvironmentDto Environment)> DescribeCardPreviewAsync(
        Schedule schedule,
        Card? card,
        List<string> warnings,
        CancellationToken ct)
    {
        var spend = schedule.Start switch
        {
            ScheduleStart.Release => "orchestrator-under-cap",
            ScheduleStart.Spawn => "immediate-session",
            _ => "none",
        };
        var willStart = schedule.Start is ScheduleStart.Release or ScheduleStart.Spawn;
        string? willMove = null;
        if (card is not null && schedule.TargetStatus is { } target)
        {
            willMove = card.Status == target
                ? $"already {DescribeStatus(target)}"
                : $"{DescribeStatus(card.Status)} → {DescribeStatus(target)}";
        }

        if (card is null)
            warnings.Add("No card is attached.");
        else if (TargetGoneReason(card) is { } gone)
            warnings.Add($"A fire will skip: {gone}.");
        else if (schedule.Start == ScheduleStart.Spawn)
            warnings.Add("Spawn bypasses board and column caps, the same as scripts/antiphon card move --spawn.");
        else if (schedule.Start == ScheduleStart.Release)
            warnings.Add("Release lets the orchestrator start a session under the board and column caps.");

        int? activeCount = null;
        int? cap = null;
        string? hold = null;
        string? assigned = card?.AssignedAgent?.Name;
        string? definition = card?.Board.WorkflowDefinitions
            .Where(d => d.IsActive)
            .OrderByDescending(d => d.Version)
            .Select(d => d.Name)
            .FirstOrDefault();

        if (card is not null)
        {
            cap = card.Board.MaxConcurrentSessions;
            var activeStatuses = new[] { SessionStatus.Starting, SessionStatus.Running };
            activeCount = await _store.CountActiveBoardSessionsAsync(card.BoardId, activeStatuses, ct);

            var kind = card.AssignedAgent?.Kind;
            if (kind is AgentKind k)
            {
                var now = UtcNow();
                var activeHold = await _store.FindActiveHoldAsync(k, now, ct);
                if (activeHold is not null)
                    hold = $"{k}/{activeHold.ModelAlias} ({activeHold.Source})";
            }
        }

        var environment = new SchedulePreviewEnvironmentDto(
            _orchestrator.IsPaused,
            activeCount,
            cap,
            hold,
            assigned,
            definition);

        var startBit = willStart
            ? schedule.Start == ScheduleStart.Spawn
                ? "willStartSession: true (immediate, bypassing caps)"
                : "willStartSession: true (orchestrator, under cap)"
            : "willStartSession: false";
        var moveBit = willMove is null ? "willMove: none" : $"willMove: {willMove}";
        var effect = $"{moveBit}; {startBit}; spend: {spend}";
        return (effect, spend, willStart, willMove, environment);
    }

    private static string DescribeStatus(CardStatus status) => status switch
    {
        CardStatus.InProgress => "In Progress",
        CardStatus.NeedsDecision => "Needs decision",
        _ => status.ToString(),
    };

    private Task PublishChangedAsync(Schedule schedule, CancellationToken ct) =>
        _eventBus.PublishToAllAsync(
            "ScheduleChanged",
            new { scheduleId = schedule.Id, agentId = schedule.AgentId, cardId = schedule.CardId },
            ct);

    private ScheduleDto ToDto(Schedule s, IReadOnlyList<ScheduleFire>? fires = null) =>
        new(
            s.Id,
            s.Name,
            s.Kind,
            s.Repeat,
            ScheduleRecurrence.Describe(s),
            s.TimeZoneId,
            s.NextFireAt,
            s.NextFireAt is DateTime next
                ? ScheduleRecurrence.ToLocal(next, s.TimeZoneId)
                : null,
            s.Enabled,
            s.MissedGraceMinutes,
            s.FireCount,
            s.LastFiredAt,
            s.LastOutcome,
            s.LastOutcomeDetail,
            s.CreatedBy,
            s.CreatedAt,
            s.UpdatedAt,
            s.ConcurrencyToken,
            s.AgentId,
            s.Agent?.Name,
            s.Agent?.Slug,
            s.PromptText,
            s.WhenTargetDown,
            s.CardId,
            s.Card?.Identifier,
            s.TargetStatus,
            s.Start,
            s.SpendAcceptedAt,
            s.SpendAcceptedBy,
            s.FireAt,
            s.EveryMinutes,
            s.AnchorAt,
            s.AtLocal,
            s.DaysOfWeek,
            fires?.Select(f => new ScheduleFireDto(
                f.Id, f.FireNumber, f.DueAt, f.ClaimedAt, f.CompletedAt,
                f.Outcome, f.Detail, f.QueuedMessageId, f.SpawnedSessionId, f.Manual)
            {
                CreatedTaskId = f.CreatedTaskId, CreatedReviewRunId = f.CreatedReviewRunId, Event = ScheduleTriggers.Deserialize(f.EventJson),
                CommandSha = f.CommandSha, CommandRun = CommandRunDtoOf(f.CommandRunJson), SeenAt = f.SeenAt, SeenBy = f.SeenBy,
            }).ToList())
        {
            Delegate = DelegateRequestOf(s),
            ReviewRun = ReviewRunRequestOf(s),
            Command = CommandRequestOf(s),
            SkipIfPreviousOpen = s.SkipIfPreviousOpen,
            WaitForIdle = s.WaitForIdle,
            SkipIfActive = s.SkipIfActive,
            TriggerEvent = s.TriggerEvent,
            TriggerSubject = s.TriggerSubject,
            TriggerFilter = s.TriggerFilter,
            TriggerOnce = s.TriggerOnce,
            CreatorKind = s.CreatorKind,
            CreatorLogin = s.CreatorLogin,
            CreatorTaskId = s.CreatorTaskId,
            CreatorSessionId = s.CreatorSessionId,
            CreatorAgentId = s.CreatorAgentId,
            CreatorByoaKeyId = s.CreatorByoaKeyId,
            OnCreatorEnd = s.OnCreatorEnd,
            CreatorEndedAt = s.CreatorEndedAt,
            CreatorEndNote = s.CreatorEndNote,
            AgentOwnerLogin = s.Agent?.OwnerLogin,
            BoardId = s.Card?.BoardId,
        };

    private string RequireName(string? name)
    {
        var trimmed = (name ?? "").Trim();
        if (trimmed.Length == 0)
            throw new ValidationException(nameof(CreateScheduleRequest.Name), "Name is required.");
        if (trimmed.Length > MaxNameLength)
        {
            throw new ValidationException(
                nameof(CreateScheduleRequest.Name),
                $"Name is {trimmed.Length} characters; the limit is {MaxNameLength}.");
        }

        return trimmed;
    }

    private string RequirePrompt(string? prompt)
    {
        var trimmed = (prompt ?? "").Trim();
        if (trimmed.Length == 0)
            throw new ValidationException(nameof(CreateScheduleRequest.PromptText), "Prompt text is required.");
        var max = Math.Max(1, _settings.MaxPromptLength);
        if (trimmed.Length > max)
        {
            throw new ValidationException(
                nameof(CreateScheduleRequest.PromptText),
                $"Prompt is {trimmed.Length} characters; the limit is {max}.");
        }

        return trimmed;
    }

    private static string RequireZone(string? timeZoneId)
    {
        try
        {
            return ScheduleRecurrence.RequireTimeZone(timeZoneId).Id;
        }
        catch (ArgumentException ex)
        {
            throw new ValidationException(nameof(CreateScheduleRequest.TimeZoneId), ex.Message);
        }
    }

    private static int RequireEvery(int? every)
    {
        if (every is not int value
            || value < ScheduleRecurrence.MinEveryMinutes
            || value > ScheduleRecurrence.MaxEveryMinutes)
        {
            throw new ValidationException(
                nameof(CreateScheduleRequest.EveryMinutes),
                $"EveryMinutes must be {ScheduleRecurrence.MinEveryMinutes}..{ScheduleRecurrence.MaxEveryMinutes}.");
        }

        return value;
    }

    private static string RequireAtLocal(string? atLocal)
    {
        if (string.IsNullOrWhiteSpace(atLocal) || !TimeOnly.TryParse(atLocal, out var time))
        {
            throw new ValidationException(
                nameof(CreateScheduleRequest.AtLocal),
                "Daily requires atLocal as HH:mm.");
        }

        return time.ToString("HH:mm");
    }

    private static DateTime AsUtc(DateTime value) =>
        value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
        };

    private static string Excerpt(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "(no goal)";
        var one = text.Trim().ReplaceLineEndings(" ");
        return one.Length > 80 ? one[..80] + "..." : one;
    }

    private static string? TrimTo(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var trimmed = value.Trim();
        return trimmed.Length <= max ? trimmed : trimmed[..max];
    }
}
