using Antiphon.Agents.Pty;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Turns a delegate's finished turn into a task result and a note delivered to its parent.
///
/// Correlation matches the <c>[antiphon-task:id]</c> MARKER carried in the brief, not the prompt
/// text. Prompt-text matching is right for chat (where a human's stray turn should be ignored) but
/// wrong here: a delegate that reformulates, or a human typing in the delegate's terminal, would
/// otherwise end the task with the wrong text.
///
/// Singleton — invoked from the singleton <see cref="AgentSessionRuntime"/> transcript observer,
/// with a DI scope per operation, mirroring the channel dispatcher's pattern.
/// </summary>
public sealed partial class AgentTaskReplyService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IOptions<DelegationSettings> _settingsOptions;
    private DelegationSettings _settings => _settingsOptions.Value;
    private readonly IEventBus _eventBus;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<AgentTaskReplyService> _logger;
    private readonly PtyDeliveryProfile? _ptyProfile;
    private const string ReviewRepairRefusalPrefix = "Review evidence repair refused: ";
    // CARD-0320: one in-flight OnTurnEndAsync per session. Arm 0 used to re-enter while the live
    // observer was still inside SettleAsync; ConcurrencyToken is not an EF token, so both saves
    // succeeded and both delivered.
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _settleLocks = new();
    // CARD-2712: which entry point holds a session's settle lock, and since when. Set after the lock is taken and
    // removed before it is released, so "settlement already in flight" names a live holder and never outlives it.
    private readonly ConcurrentDictionary<Guid, (string Entry, DateTime Since)> _settleHolders = new();

    /// <summary>
    /// Test hook: runs after the open task is loaded, while the per-session settle lock is held
    /// and before any persist. Null in production.
    /// </summary>
    internal Func<Guid, CancellationToken, Task>? DelayAfterOpenTaskLoadedAsync { get; set; }

    public AgentTaskReplyService(
        IServiceScopeFactory scopeFactory,
        IOptions<DelegationSettings> settings,
        IEventBus eventBus,
        TimeProvider timeProvider,
        ILogger<AgentTaskReplyService> logger,
        PtyDeliveryProfile? ptyProfile = null)
    {
        _ptyProfile = ptyProfile;
        _scopeFactory = scopeFactory;
        _settingsOptions = settings;
        _eventBus = eventBus;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    /// <summary>
    /// How much report is forwarded whole, from the pseudoconsole that will carry it (CARD-0037):
    /// the note is TYPED into the caller's terminal, so its ceiling belongs to the pty, not to
    /// taste. No profile — every test that predates one — means the conservative inbox number.
    /// </summary>
    private int ReplyInlineMaxChars =>
        _ptyProfile?.Ceilings.ReplyInlineMaxChars ?? _settings.ReplyInlineMaxChars;

    /// <summary>
    /// True while <see cref="OnTurnEndAsync"/> holds this session's settle lock — including the
    /// test hook that pauses after the open task is loaded. Arm 0 uses this to skip rather than
    /// stall the 5 s dispatcher tick behind a live settle.
    /// </summary>
    internal bool IsSettleInFlight(Guid sessionId) =>
        _settleLocks.TryGetValue(sessionId, out var gate) && gate.CurrentCount == 0;

    /// <summary>CARD-2712: the live holder of this session's settle lock, for the skip log; null when none.</summary>
    internal string? DescribeSettleHolder(Guid sessionId) =>
        _settleHolders.TryGetValue(sessionId, out var holder)
            ? $"{holder.Entry} since {holder.Since:HH:mm:ss}Z ({(int)(UtcNow() - holder.Since).TotalSeconds}s)"
            : null;

    private async Task<SemaphoreSlim> EnterSettleAsync(Guid sessionId, string entry, CancellationToken ct)
    {
        var gate = _settleLocks.GetOrAdd(sessionId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        _settleHolders[sessionId] = (entry, UtcNow());
        return gate;
    }

    private void ExitSettle(Guid sessionId, SemaphoreSlim gate)
    {
        _settleHolders.TryRemove(sessionId, out _);
        gate.Release();
    }

    /// <summary>
    /// A session finished a turn. If that session is running a delegated task and the turn was the
    /// one we asked for, settle the task and deliver its report.
    /// </summary>
    public Task OnTurnEndAsync(Guid sessionId, CancellationToken ct) =>
        SettleTurnEndAndCheckAdmissionAsync(sessionId, ct);

    /// <summary>Returns true when workspace admission deferred settlement.</summary>
    internal async Task<bool> SettleTurnEndAndCheckAdmissionAsync(Guid sessionId, CancellationToken ct)
    {
        var gate = await EnterSettleAsync(sessionId, "turn-end", ct);
        try
        {
            return await OnTurnEndLockedAsync(sessionId, ct);
        }
        finally
        {
            ExitSettle(sessionId, gate);
        }
    }

    internal async Task OnTranscriptActionAsync(SessionRuntimeAction action, CancellationToken ct)
    {
        if (action.AcceptedTaskId is not { } taskId || action.AcceptedTaskAttempt is not { } attempt
            || action.AcceptedGeneration is not { } generation) return;
        var sessionId = action.AgentSessionId;
        var gate = await EnterSettleAsync(sessionId, "transcript-action", ct);
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<IAgentTaskReplyStore>();
            var boundary = action.TriggerKind == "catchup"
                ? await db.MaxTurnEndSequenceAtMostAsync(sessionId, action.Sequence, ct)
                : await db.FindActionBoundaryAsync(sessionId, action.Sequence, ct);
            if (boundary is null) return;
            var task = await db.FindOpenTaskByAttemptTrackedAsync(taskId, attempt, sessionId, ct);
            if (task is null || !await db.SessionMatchesGenerationAsync(sessionId, generation, ct)) return;
            db.SetRuntimeActionFence(taskId, attempt, sessionId, generation);
            if (DelayAfterOpenTaskLoadedAsync is not null) await DelayAfterOpenTaskLoadedAsync(sessionId, ct);
            // Unlike the sweep entry point, failure must reach the durable phase owner.
            await JudgeOpenTaskAsync(scope.ServiceProvider, db, task, sessionId, null, ct, boundary);
        }
        finally { ExitSettle(sessionId, gate); }
    }

    private async Task<bool> OnTurnEndLockedAsync(Guid sessionId, CancellationToken ct)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<IAgentTaskReplyStore>();

            var task = await db.FindOpenTaskForSessionTrackedAsync(sessionId, ct);
            if (task is null)
                return false;

            if (DelayAfterOpenTaskLoadedAsync is not null)
                await DelayAfterOpenTaskLoadedAsync(sessionId, ct);

            var turn = await JudgeOpenTaskAsync(scope.ServiceProvider, db, task, sessionId, onStillUncorrelated: null, ct);
            return turn.DeferredForWorkspaceAdmission;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            using var recoveryScope = _scopeFactory.CreateScope();
            recoveryScope.ServiceProvider.GetService<CompletionNoteFlushQueue>()?.Recovery.RequestSweep();
            _logger.LogWarning(ex, "Failed to settle a delegated task for session {SessionId}", sessionId);
            return false;
        }
    }

    /// <summary>
    /// Fresh attribution for the delivery watchdog (CARD-0714). Holds this session's settle lock,
    /// settles a recovered report through the normal path, and invokes
    /// <paramref name="onStillUncorrelated"/> while the lock is still held. Does not call
    /// <see cref="OnTurnEndAsync"/>.
    /// </summary>
    internal async Task<DeliveryWatchdogAttribution> RecheckForDeliveryWatchdogAsync(
        Guid sessionId,
        Guid taskId,
        Func<CancellationToken, Task>? onStillUncorrelated,
        CancellationToken ct)
    {
        var gate = await EnterSettleAsync(sessionId, "watchdog-recheck", ct);
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<IAgentTaskReplyStore>();
            var task = await db.FindTaskForSessionTrackedAsync(taskId, sessionId, ct);
            if (task is null || task.Status != AgentTaskStatus.Dispatched)
                return DeliveryWatchdogAttribution.NoLongerOpen;

            TurnOutcome turn;
            try
            {
                turn = await JudgeOpenTaskAsync(
                    scope.ServiceProvider, db, task, sessionId, onStillUncorrelated, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Task {TaskId}: watchdog attribution recheck failed", taskId);
                return DeliveryWatchdogAttribution.Indeterminate;
            }

            if (turn.UncorrelatedReport)
                return DeliveryWatchdogAttribution.StillUncorrelated;
            await db.ReloadAsync(task, ct);
            return task.Status == AgentTaskStatus.Dispatched
                ? DeliveryWatchdogAttribution.DeferredOrNoReport
                : DeliveryWatchdogAttribution.Settled;
        }
        finally
        {
            ExitSettle(sessionId, gate);
        }
    }

    /// <summary>
    /// The settle decision for an already-loaded open task. When
    /// <paramref name="onStillUncorrelated"/> is set, an uncorrelated verdict is handed to that
    /// callback instead of <see cref="RecordUncorrelatedReportAsync"/>.
    /// </summary>
    private async Task<TurnOutcome> JudgeOpenTaskAsync(
        IServiceProvider services,
        IAgentTaskReplyStore db,
        AgentTask task,
        Guid sessionId,
        Func<CancellationToken, Task>? onStillUncorrelated,
        CancellationToken ct, long? boundaryCeiling = null)
    {
        if (task.CeilingHeldAt is not null && task.AgentSessionId is { } heldSession
            && task.CeilingHoldSessionStartedAt is { } heldGeneration)
        {
            if (!await db.SessionMatchesGenerationAsync(heldSession, heldGeneration, ct))
                return TurnOutcome.Nothing;
            db.EnsureRuntimeActionFence(task.Id, task.Attempt, heldSession, heldGeneration);
        }
        using var expiry = new AnswerExpiry();
        var turn = await ExtractMarkedTurnAsync(services, db, sessionId, task, expiry, ct, boundaryCeiling);

        if (turn.Interrupted is { } interrupted)
        {
            await RecordInterruptedTurnAsync(db, task, interrupted, ct);
            return turn;
        }

        if (turn.ApiErrorStub is { } stub)
        {
            expiry.Dispose(); // Recovery may enqueue a resume or requeue the task.
            // CARD-0071 S3 / CARD-0072 S5a-3: the marked turn was killed by the API itself.
            // The error text is NOT a report. A retryable class defers (task stays Working,
            // resume scheduled); NeedsHuman / exhausted / wall-parked still Fail.
            await HandleApiErrorTurnAsync(services, db, task, sessionId, stub, ct);
            return turn;
        }

        if (turn.Report is not string report)
        {
            if (turn.PreReplyBoundary)
            {
                _logger.LogDebug(
                    "Session {SessionId}: waiting for task {ShortId}'s answer turn after watermark #{Watermark}",
                    sessionId, DelegationReportFormatter.Short(task.Id), task.RepliedAtSequence);
                return turn;
            }

            if (turn.UncorrelatedReport)
            {
                // A finished-looking turn we cannot attribute. Left at Debug this printed
                // nothing under an Information file sink, and three delegates that had done
                // their work sat Dispatched overnight with no record of why (CARD-0003).
                _logger.LogWarning(
                    "Session {SessionId} ended a turn WITH a report but the prompt carried no "
                    + "marker for task {ShortId} — not settling it. Either a human typed here, or "
                    + "the brief's marker did not survive delivery and this task will strand.",
                    sessionId, DelegationReportFormatter.Short(task.Id));
                if (onStillUncorrelated is not null)
                    await onStillUncorrelated(ct);
                else
                    await RecordUncorrelatedReportAsync(services, db, task, sessionId, ct);
                return turn;
            }

            if (turn.DeferredForFinalMessage)
            {
                // CARD-0046: this TurnEnd is the thinking record of a response whose text is
                // still in flight. Waiting is the whole fix — the text's own arrival re-triggers
                // us, and the dispatcher sweeps the grace if it never comes.
                _logger.LogDebug(
                    "Session {SessionId} ended a turn for task {ShortId} but its own response has "
                    + "not written text yet; deferring settlement",
                    sessionId, DelegationReportFormatter.Short(task.Id));
                return turn;
            }

            if (turn.FinalMessageMissing)
            {
                // Nothing to settle on AT ALL: the response that ended the turn wrote no text
                // and neither did the rest of the turn. Measured 1 in 180 — a lone end_turn
                // thinking record followed by "API Error: Connection lost mid-response". A
                // Succeeded with an empty report would be a lie, and leaving it Dispatched hides
                // it until the 10-minute watchdog; failing says what happened (CARD-0046 slice 3).
                await FailUnreportedTurnAsync(services, db, task, sessionId, turn.Boundary, ct);
                return turn;
            }

            // The delegate hasn't produced text yet — Claude can write the stop marker before
            // its reply, and the AssistantText arrival re-triggers us. Leave the task running.
            _logger.LogDebug(
                "Session {SessionId} ended a turn with no report for task {ShortId}; still working",
                sessionId, DelegationReportFormatter.Short(task.Id));
            return turn;
        }

        if (turn.FinalMessageMissing)
        {
            // Same as above, but there WAS other text: the report about to be stored is
            // whatever the turn produced — most likely preamble, not a verdict. SettleAsync
            // carries this all the way to the caller's note (CARD-0046 slice 3).
            _logger.LogWarning(
                "Session {SessionId}: the turn-ending response for task {ShortId} never wrote its "
                + "own text within the {Grace}s grace; settling on {Chars:N0} characters of "
                + "mid-turn text instead",
                sessionId, DelegationReportFormatter.Short(task.Id),
                _settings.FinalMessageGraceSeconds, report.Length);
        }

        var admissionDeferred = await SettleAsync(services, db, task, report, turn, ct);
        return turn with { DeferredForWorkspaceAdmission = admissionDeferred };
    }

    /// <summary>
    /// Put an uncorrelated report on the agent's incident timeline, once per task. A log line is
    /// the diagnostic; an incident is what the board and the alert pipeline can actually see, and
    /// this failure's whole character is that every surface said the task was fine. Once per task
    /// because a stranded delegate keeps ending turns, and the same finding repeated on every one
    /// of them is noise that buries the first. Scoped through
    /// <see cref="UncorrelatedReportEvidence"/> so a later task on the same session still gets its
    /// own row (CARD-0117 — the once-per-session dedup poisoned every later task on 2026-08-21).
    /// </summary>
    private async Task RecordUncorrelatedReportAsync(
        IServiceProvider services, IAgentTaskReplyStore db, AgentTask task, Guid sessionId, CancellationToken ct)
    {
        if (task.AgentId is not Guid agentId)
            return;

        try
        {
            var existing = await db.ListUncorrelatedStampsAsync(sessionId, ct);
            if (existing.Any(i => UncorrelatedReportEvidence.IsEvidenceFor(task, i.SessionId, i.CreatedAt)))
                return;

            var message =
                $"Task {DelegationReportFormatter.Short(task.Id)} could not be settled from this "
                + "session's finished turn: the prompt it answered does not carry the task marker. "
                + "If the delegate has in fact reported, its brief was mangled in delivery and the "
                + "task will sit Dispatched until the delivery watchdog fails it.";

            db.AddIncident(new AgentIncident
            {
                Id = Guid.NewGuid(),
                AgentId = agentId,
                SessionId = sessionId,
                Kind = AgentIncidentKind.DelegateReportUncorrelated,
                Severity = AlertSeverity.Warning,
                Message = message,
                CreatedAt = UtcNow(),
            });
            await db.SaveAsync(ct);

            // The timeline row is the record; the alert is what actually reaches someone. Optional
            // so the reply path keeps working in hosts that wire no alerting.
            if (services.GetService<IAlertService>() is { } alerts)
            {
                await alerts.RaiseAsync(
                    new AlertRaise(
                        AlertSeverity.Warning,
                        Source: "delegation",
                        Title: $"Delegate report could not be correlated to task {DelegationReportFormatter.Short(task.Id)}",
                        Detail: message,
                        DedupKey: $"delegation:uncorrelated:{task.Id}",
                        AgentId: agentId,
                        SessionId: sessionId),
                    ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Observability must never be able to break settlement.
            _logger.LogError(
                ex, "Could not record an uncorrelated-report incident for task {ShortId}",
                DelegationReportFormatter.Short(task.Id));
        }
    }

    /// <summary>
    /// Answer a delegate. Blocked stays WhenIdle + task marker (the next turn). Dispatched/Working
    /// with an open question-tool on the session is the CARD-0241 overlay path: Now semantics, no
    /// marker (same turn as the brief), a persisted queue row so a 409 can late-confirm. Anything
    /// else is a 409 naming Refine vs Reply-on-Blocked vs Reply-on-open-question.
    /// </summary>
    public Task<AgentTaskSummaryDto> AnswerAsync(Guid taskId, string message, CancellationToken ct) =>
        AnswerAsync(taskId, message, AnswerOrigin.Web, round: null, ct);

    public async Task<AgentTaskSummaryDto> AnswerAsync(
        Guid taskId, string message, AnswerOrigin origin, int? round, CancellationToken ct,
        Guid? authorityRevision = null, WorkspaceAdmissionWaitPolicy admissionWait = WorkspaceAdmissionWaitPolicy.Background)
    {
        if (string.IsNullOrWhiteSpace(message))
            throw new ValidationException(nameof(message), "A reply message is required.");

        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IAgentTaskReplyStore>();
        var queue = scope.ServiceProvider.GetRequiredService<SessionMessageQueueService>();

        var task = await db.FindTaskTrackedAsync(taskId, ct)
            ?? throw new NotFoundException(nameof(AgentTask), taskId);
        SemaphoreSlim? answerGate = null;
        WorkspaceReservationSnapshot? admitted = null;
        var saved = false;
        try
        {
            // Same recipient gate as conditional release, before any row lock or input write.
            // A live reply commits Working under it, then drops it before queue.EnqueueAsync.
            if (task.AgentSessionId is Guid answerSession)
            {
                var gate = queue.GetLock(answerSession);
                await gate.WaitAsync(ct);
                answerGate = gate;
                await db.ReloadAsync(task, ct);
                if (task.AgentSessionId != answerSession)
                    throw new ConflictException("The task moved to another attempt while the answer waited.");
            }
            if (authorityRevision is { } revision
                && (task.Status != AgentTaskStatus.Blocked || task.ConcurrencyToken != revision))
                throw new ConflictException("The task changed before answer acceptance.", "answer_revision_changed");
            var tasks = scope.ServiceProvider.GetRequiredService<AgentTaskService>();
            // CARD-1069: fields stay until a later tick matches the UserPrompt. A live
            // ask_user_question in the current turn is this turn's reply, not a second acceptance.
            // The tool-call id captured here is checked again at enqueue.
            var liveAtDecision = await LiveQuestionInReleasedSeatWindowAsync(scope.ServiceProvider, db, task, ct);
            if (liveAtDecision is null
                && await tasks.TryAcceptReleasedSeatAnswerAsync(task, message, origin, round, ct))
            {
                saved = true;
                var releasedFamily = await db.ListFamilyUntrackedAsync(task.RootTaskId, ct);
                return await tasks.GetSummaryAsync(task, releasedFamily);
            }
            admitted = await AdmitWorkspaceAsync(scope.ServiceProvider, task, ct, admissionWait);
            if (task.Status == AgentTaskStatus.Blocked)
            {
                if (task.FailureCode == AgentTaskFailureCode.SubscriptionQuotaExceeded)
                {
                    var latestQuota = await db.LatestQuotaBlockedRecoveryAsync(task.AgentSessionId, ct);
                    if (latestQuota?.AppliedHoldId is Guid quotaHoldId)
                    {
                        var hold = await db.FindHoldUntrackedAsync(quotaHoldId, ct);
                        if (hold is { ClearedAt: null }
                            && (hold.DisabledUntil is null || hold.DisabledUntil > UtcNow()))
                            throw new ConflictException(task.FailureReason ?? "Provider quota hold is active.",
                                "subscription_quota_hold");
                    }
                }
                if (task.AgentSessionId is not Guid blockedSessionId)
                    throw new ConflictException("The delegate's session is no longer available.");

                var blockCount = await db.CountBlockRoundsAsync(taskId, ct);
                var currentRound = blockCount == 0 ? 1 : blockCount;
                if (round is int requested && requested != currentRound)
                {
                    throw new ConflictException(
                        $"Task {DelegationReportFormatter.Short(taskId)} has moved on: it asked a new question (round {currentRound}) since the one you are answering (round {requested}).");
                }

                var now = UtcNow();
                var watermark = await db.MaxTranscriptSequenceAsync(blockedSessionId, ct) ?? 0;
                await HoldUnreservedParkAsync(scope.ServiceProvider, db, task, ct);
                await RearmNeverTypedClosingNudgeAsync(db, task, ct);
                task.Status = AgentTaskStatus.Working;
                task.RepliedAt = now;
                task.RepliedAtSequence = watermark;
                task.ConcurrencyToken = Guid.NewGuid();
                var repliedDetail = BlockedQuestion.RepliedEventDetail(origin, currentRound, message.Trim());
                if (authorityRevision is not null)
                    repliedDetail = BlockedNote.RepliedContinuePrefix + repliedDetail;
                // CARD-1472 D-1: the reopened turn settles this task again, so the wire restates the
                // complete-report contract. The caller's text stays first; the contract follows it.
                var blockedBody = ($"{DelegationReportFormatter.TaskMarker(taskId)}\n\n{message.Trim()}\n\n"
                    + DelegationReportFormatter.BlockedReplyContract(taskId, task.Stage)).ReplaceLineEndings("\n");
                var replyEvent = NewEvent(
                    taskId,
                    AgentTaskEventType.Replied,
                    repliedDetail,
                    now);
                replyEvent.AgentSessionId = blockedSessionId;
                replyEvent.InputBody = blockedBody;
                db.AddEvent(replyEvent);

                // The marker rides the answer so the delegate's NEXT turn correlates back to this task.
                var blockedSession = await db.FindSessionUntrackedSingleAsync(blockedSessionId, ct);
                var reported = await RunnerBoundDelivery.ReportedBackendAsync(
                    scope.ServiceProvider.GetService<ISessionRunnerDirectory>(), blockedSession.RunnerId, ct);
                var replyWire = FitBlockedReplyForTyping(task, replyEvent.Id, blockedBody,
                    blockedSession, queue, out var replyApiOnly, reported);
                if (replyApiOnly)
                {
                    db.AddEvent(NewEvent(taskId, AgentTaskEventType.Warning,
                        $"task_input_file_unavailable: {AgentTaskInputService.Route(taskId, replyEvent.Id)}", now));
                }
                // Persist the accepted answer and the recipient's queue row together while
                // holding the recipient gate. An insert failure leaves the question answerable.
                await queue.EnqueueBlockedReplyLockedAsync(db.QueueOnSameContext(), blockedSessionId, replyWire,
                    AgentTaskInputService.ConversationKey(taskId, replyEvent.Id), () => saved = true, ct);
                answerGate?.Release(); answerGate = null;

                await PublishAsync(task, ct);
                var blockedFamily = await db.ListFamilyUntrackedAsync(task.RootTaskId, ct);
                return await scope.ServiceProvider.GetRequiredService<AgentTaskService>().GetSummaryAsync(task, blockedFamily);
            }

            if (task.Status is AgentTaskStatus.Dispatched or AgentTaskStatus.Working)
            {
                answerGate?.Release(); answerGate = null;
                if (task.AgentSessionId is not Guid sessionId)
                    throw new ConflictException("The delegate's session is no longer available.");

                var runtime = scope.ServiceProvider.GetRequiredService<AgentSessionRuntime>();
                await runtime.CatchUpTranscriptAsync(sessionId, ct);
                var liveAtEnqueue = await FindLiveQuestionToolAsync(db, sessionId, ct);
                if (liveAtDecision is { } decided && !SameLiveQuestion(decided, liveAtEnqueue))
                {
                    await db.ReloadAsync(task, ct);
                    if (await tasks.TryAcceptReleasedSeatAnswerAsync(task, message, origin, round, ct))
                    {
                        await ReleaseAdmittedAsync(scope.ServiceProvider, admitted);
                        saved = true;
                        var racedFamily = await db.ListFamilyUntrackedAsync(task.RootTaskId, ct);
                        return await tasks.GetSummaryAsync(task, racedFamily);
                    }

                    throw NotWaitingForAnswer(taskId);
                }

                if (liveAtEnqueue is null)
                    throw NotWaitingForAnswer(taskId);

                var now = UtcNow();
                var previousRepliedAt = task.RepliedAt;
                task.RepliedAt = now;
                var replyEvent = NewEvent(
                    taskId, AgentTaskEventType.Replied,
                    "Caller answered an in-turn question-tool popup.", now);
                db.AddEvent(replyEvent);
                await db.SaveAsync(ct);
                saved = true;

                // Same turn as the brief: type the answer only. Prefixing the task marker would fail
                // option matching and appear inside the completed ToolResult, not as a UserPrompt.
                // The queue reads this question unlocked, then holds the AgentSessions row lock
                // across a second read and the insert. A closure that commits before that lock,
                // including one still in flight when the lock is requested, fails the second read
                // and the accepted-answer guard applies. A closure that waits on the lock until
                // the insert commits does not retract the row. The queue gate and the session-state
                // lease do not serialize ingestion; ReadCommitted without the row lock does not either.
                try
                {
                    await queue.EnqueueDeliveringNowAsync(
                        sessionId, message.Trim(), ct, QueuedMessageOrigin.Delegation,
                        new ExpectedOpenQuestion(sessionId, liveAtEnqueue.Sequence, liveAtEnqueue.ToolUseId));
                }
                catch (OverlayQuestionClosedException)
                {
                    task.RepliedAt = previousRepliedAt;
                    db.RemoveEvent(replyEvent);
                    await db.SaveAsync(ct);
                    saved = false;
                    await db.ReloadAsync(task, ct);
                    if (await tasks.TryAcceptReleasedSeatAnswerAsync(task, message, origin, round, ct))
                    {
                        await ReleaseAdmittedAsync(scope.ServiceProvider, admitted);
                        saved = true;
                        var closedFamily = await db.ListFamilyUntrackedAsync(task.RootTaskId, ct);
                        return await tasks.GetSummaryAsync(task, closedFamily);
                    }

                    throw NotWaitingForAnswer(taskId);
                }

                await PublishAsync(task, ct);
                var family = await db.ListFamilyUntrackedAsync(task.RootTaskId, ct);
                return await scope.ServiceProvider.GetRequiredService<AgentTaskService>().GetSummaryAsync(task, family);
            }

            throw new ConflictException($"Task {DelegationReportFormatter.Short(taskId)} is not waiting for an answer.");
        }
        catch when (!saved)
        {
            // CARD-0664 D-5: an answer refused after admission must not leave its Launch row behind.
            await ReleaseAdmittedAsync(scope.ServiceProvider, admitted);
            throw;
        }
        finally { answerGate?.Release(); }
    }

    /// <summary>
    /// CARD-0294 S1: replay the standing authority given at dispatch as the answer to a
    /// Blocked-on-question task. Merge conflicts, cost ceilings and routing exhaustion are
    /// not answered this way.
    /// </summary>
    public async Task<AgentTaskSummaryDto> ContinueWithAuthorityAsync(
        Guid taskId, AnswerOrigin origin, CancellationToken ct,
        WorkspaceAdmissionWaitPolicy admissionWait = WorkspaceAdmissionWaitPolicy.Background)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IAgentTaskReplyStore>();
        var task = await db.FindTaskUntrackedAsync(taskId, ct)
            ?? throw new NotFoundException(nameof(AgentTask), taskId);

        if (task.Status != AgentTaskStatus.Blocked)
        {
            throw new ConflictException(
                $"Task {DelegationReportFormatter.Short(taskId)} is not blocked.",
                "not_blocked");
        }

        var events = await db.ListEventDtosAsync(taskId, ct);
        var kind = BlockedContextBuilder.Describe(task, events).Kind;
        if (kind != BlockedKind.Question)
        {
            throw new ConflictException(
                $"Task {DelegationReportFormatter.Short(taskId)} is not waiting on a question. Use reply only when it is, or resolve the {kind} another way.",
                "not_a_question");
        }

        if (string.IsNullOrWhiteSpace(task.StandingAuthority))
        {
            throw new ConflictException(
                $"Task {DelegationReportFormatter.Short(taskId)} has no standing authority. Answer it with reply instead.",
                "no_authority");
        }

        return await AnswerAsync(
            taskId,
            BlockedNote.ContinueMessage(task.StandingAuthority.Trim()),
            origin,
            BlockedContextBuilder.CurrentRound(events),
            ct,
            task.ConcurrencyToken, admissionWait);
    }

    /// <summary>
    /// CARD-1069. A released-seat continuation can still hold the six answer fields until the
    /// dispatcher matches the complete UserPrompt. While it is Dispatched or Working, a live
    /// question in the current turn is answered by the overlay instead of the accepted-answer guard.
    /// </summary>
    private static async Task<LiveQuestionTool?> LiveQuestionInReleasedSeatWindowAsync(
        IServiceProvider services, IAgentTaskReplyStore db, AgentTask task, CancellationToken ct)
    {
        if (task.Status is not (AgentTaskStatus.Dispatched or AgentTaskStatus.Working))
            return null;
        if (task.ReleasedSeatAnswerId is null
            || task.ReleasedSeatAnswerTargetAttempt != task.Attempt
            || task.AgentSessionId is not Guid sessionId)
            return null;

        await services.GetRequiredService<AgentSessionRuntime>().CatchUpTranscriptAsync(sessionId, ct);
        return await FindLiveQuestionToolAsync(db, sessionId, ct);
    }

    /// <summary>
    /// A question tool call is live only in the current turn: after the last persisted turn
    /// boundary (<see cref="TranscriptWorkingStateQuery.EndPredicate"/>: TurnEnd, session-restart,
    /// manual compact, or an interrupt prompt) and with no later ToolResult or boundary.
    /// </summary>
    private sealed record LiveQuestionTool(long Sequence, string ToolUseId);

    private static bool SameLiveQuestion(LiveQuestionTool decided, LiveQuestionTool? now) =>
        now is { } live
        && live.Sequence == decided.Sequence
        && string.Equals(live.ToolUseId, decided.ToolUseId, StringComparison.Ordinal);

    /// <summary>
    /// True when <paramref name="expected"/> is still the live question on <paramref name="sessionId"/>.
    /// Called from the queue insert, under that session's gate.
    /// </summary>
    internal static async Task<bool> StillExpectedOpenQuestionAsync(
        IAgentTaskReplyStore db, Guid sessionId, ExpectedOpenQuestion expected, CancellationToken ct)
    {
        if (expected.SessionId != sessionId)
            return false;
        var live = await FindLiveQuestionToolAsync(db, sessionId, ct);
        return SameLiveQuestion(new LiveQuestionTool(expected.Sequence, expected.ToolUseId), live);
    }

    private static ConflictException NotWaitingForAnswer(Guid taskId) => new(
        $"Task {DelegationReportFormatter.Short(taskId)} is not waiting for an answer. "
        + "Refine a running task (WhenIdle) to steer it between turns; "
        + "reply while Blocked to answer a question; "
        + "or reply while an ask_user_question popup is open to answer in-turn.");

    /// <summary>
    /// Transcript-grounded. Screen guesses are not evidence.
    /// </summary>
    internal static async Task<bool> HasOpenQuestionToolAsync(
        IAgentTaskReplyStore db, Guid sessionId, CancellationToken ct) =>
        await FindLiveQuestionToolAsync(db, sessionId, ct) is not null;

    private static async Task<LiveQuestionTool?> FindLiveQuestionToolAsync(
        IAgentTaskReplyStore db, Guid sessionId, CancellationToken ct)
    {
        var live = await db.FindLiveQuestionAsync(sessionId, ct);
        return live is null ? null : new LiveQuestionTool(live.Sequence, live.ToolUseId);
    }

    /// <summary>
    /// Tell a delegate something while it is STILL WORKING (CARD-0062): a constraint remembered, a
    /// failure already diagnosed elsewhere, "skip slice 3". The alternative was cancel-and-redispatch,
    /// throwing away everything done so far. Rides the same queue as a reply — WhenIdle, so it lands
    /// between turns and can never corrupt work in progress, and delivery is transcript-confirmed
    /// (CARD-0055) rather than assumed.
    ///
    /// <para>Deliberately NOT a state change: the task stays Dispatched/Working and only a
    /// <see cref="AgentTaskEventType.Refined"/> event records what the delegate was told and when.
    /// A still-Queued task has no session to speak to, so its refinement amends the BRIEF instead —
    /// the goal is what the dispatcher types at dispatch, so the amendment rides the brief itself.
    /// A Blocked task is redirected to the reply verb (a refinement would not unblock it), and a
    /// settled one is refused. The settle gate orders the enqueue against report settlement,
    /// which retires the attempt's remaining inputs before releasing the session.</para>
    /// </summary>
    public async Task<AgentTaskSummaryDto> RefineAsync(
        Guid taskId, string message, CancellationToken ct,
        bool interruptCurrentTurn = false, Guid? requestId = null,
        WorkspaceAdmissionWaitPolicy admissionWait = WorkspaceAdmissionWaitPolicy.Background, bool sendNow = false)
    {
        if (sendNow && interruptCurrentTurn)
            throw new ValidationException("now", "Choose either immediate delivery or interruption.");
        if (string.IsNullOrWhiteSpace(message))
            throw new ValidationException(nameof(message), "A refinement message is required.");

        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IAgentTaskReplyStore>();

        var task = await db.FindTaskTrackedAsync(taskId, ct)
            ?? throw new NotFoundException(nameof(AgentTask), taskId);

        // A repeated interrupt request returns the recorded outcome. No second row, event, or key.
        Guid? interruptRequestId = interruptCurrentTurn ? requestId ?? Guid.NewGuid() : null;
        if (interruptRequestId is Guid replayId)
        {
            var replayed = await TryReplayInterruptAsync(scope.ServiceProvider, db, task, replayId, ct);
            if (replayed is not null)
                return replayed;
        }

        // Take the queued revision before workspace admission, and hold it through the
        // event and goal write. A probe alone would race the dispatcher before save.
        await using var edit = task.Status == AgentTaskStatus.Queued ? await db.BeginAsync(ct) : null;
        if (edit is not null && !await db.TryLockQueuedRevisionAsync(taskId, task.ConcurrencyToken, ct))
            throw new ConflictException(
                "The task is being prepared or has changed. Your message was not taken. Retry the refinement.",
                "task_being_prepared");
        var admitted = await AdmitWorkspaceAsync(scope.ServiceProvider, task, ct, admissionWait);

        var saved = false;
        SemaphoreSlim? refineGate = null;
        var recipient = task.AgentSessionId;
        string? interruptWritten = null;
        string? refinementDelivered = null;
        try
        {
            var now = UtcNow();
            var trimmed = message.Trim();

            switch (task.Status)
            {
                case AgentTaskStatus.Queued:
                {
                    if (sendNow) throw new ConflictException("The delegate is not running yet. Use refine without --now to update its brief.");
                    // Nothing is running yet, so there is nobody to message — fold the refinement into
                    // the goal, which is what BuildBrief types verbatim at dispatch.
                    task.Goal = $"{task.Goal.TrimEnd()}\n\nREFINEMENT (added by the caller before dispatch):\n{trimmed}";
                    task.ConcurrencyToken = Guid.NewGuid();
                    var queuedEvent = NewEvent(
                        taskId, AgentTaskEventType.Refined,
                        $"Caller refined the brief before dispatch: {trimmed}", now);
                    db.AddEvent(queuedEvent);
                    if (interruptRequestId is Guid queuedId)
                    {
                        interruptWritten = "refused:task-status";
                        StampInterrupt(queuedEvent, interruptWritten, null, queuedId);
                    }
                    await db.SaveAsync(ct);
                    await edit!.CommitAsync(ct);
                    saved = true;
                    break;
                }

                case AgentTaskStatus.Dispatched:
                case AgentTaskStatus.Working:
                    if (task.AgentSessionId is not Guid sessionId)
                        throw new ConflictException("The delegate's session is no longer available.");

                    // A request may have read Working before the report won the gate.
                    refineGate = await EnterSettleAsync(sessionId, "refine", ct);
                    var attempt = task.Attempt;
                    await db.ReloadAsync(task, ct);
                    if (task.Attempt != attempt || task.AgentSessionId != sessionId
                        || task.Status is not (AgentTaskStatus.Dispatched or AgentTaskStatus.Working))
                        throw new ConflictException("The delegate settled or changed attempts before the refinement was queued.");

                    // The event is saved BEFORE the enqueue: if delivery fails the timeline still shows
                    // what the caller tried to say, which is the record a diverging report is judged by.
                    var inputEvent = NewEvent(
                        taskId, AgentTaskEventType.Refined,
                        $"Caller refined the running task: {trimmed}", now);
                    inputEvent.AgentSessionId = sessionId;
                    inputEvent.InputBody = DelegationReportFormatter.BuildRefinement(task, trimmed);
                    db.AddEvent(inputEvent);
                    await db.SaveAsync(ct);
                    saved = true;

                    var queue = scope.ServiceProvider.GetRequiredService<SessionMessageQueueService>();
                    // Whose composer this is typed into decides whether it may be typed at all
                    // (CARD-0084 S1) — a Grok session joins every line, so its refinement spills.
                    var boundSession = await db.FindSessionUntrackedSingleAsync(sessionId, ct);
                    var reported = await RunnerBoundDelivery.ReportedBackendAsync(
                        scope.ServiceProvider.GetService<ISessionRunnerDirectory>(), boundSession.RunnerId, ct);
                    var body = FitRefinementForTyping(task, inputEvent, now, boundSession,
                        queue, out var refineApiOnly, reported);
                    if (refineApiOnly)
                    {
                        db.AddEvent(NewEvent(taskId, AgentTaskEventType.Warning,
                            $"task_input_file_unavailable: {AgentTaskInputService.Route(taskId, inputEvent.Id)}", now));
                        await db.SaveAsync(ct);
                    }
                    var conversationKey = interruptRequestId is Guid keyedId
                        ? MidTurnInterruptPolicy.ConversationKey(taskId, keyedId)
                        : AgentTaskInputService.ConversationKey(taskId, inputEvent.Id);
                    // Keep the event, spill and both markers on one durable row. Mode.Now has no row.
                    Guid rowId = default;
                    await queue.EnqueueAsync(sessionId, body, MessageSendMode.WhenIdle, ct,
                        QueuedMessageOrigin.Delegation, conversationKey: conversationKey,
                        onCreated: id => rowId = id, deliverIfIdle: !sendNow);
                    if (sendNow)
                    {
                        await queue.RequireSendNowAsync(sessionId, rowId, ct);
                        refinementDelivered = "delivered";
                    }

                    if (interruptRequestId is Guid activeId)
                    {
                        (interruptWritten, refinementDelivered) = await EvaluateInterruptAsync(
                            scope.ServiceProvider, db, queue, inputEvent, sessionId, activeId, ct);
                    }
                    break;

                case AgentTaskStatus.Blocked:
                    throw new ConflictException(
                        $"Task {DelegationReportFormatter.Short(taskId)} is waiting for an ANSWER — "
                        + "reply to its question instead (the reply verb), so it resumes.");

                default:
                    throw new ConflictException(
                        $"Task {DelegationReportFormatter.Short(taskId)} has already settled "
                        + $"({task.Status}) — there is nothing left to refine.");
            }
        }
        catch when (!saved)
        {
            // CARD-0664 D-5: a refinement refused after admission must not leave its Launch row behind.
            await ReleaseAdmittedAsync(scope.ServiceProvider, admitted);
            throw;
        }
        finally
        {
            if (refineGate is not null) ExitSettle(recipient!.Value, refineGate);
        }

        await PublishAsync(task, ct);
        var family = await db.ListFamilyUntrackedAsync(task.RootTaskId, ct);
        var summary = await scope.ServiceProvider.GetRequiredService<AgentTaskService>().GetSummaryAsync(task, family);
        if (!interruptCurrentTurn && !sendNow)
            return summary;
        return summary with
        {
            InterruptWritten = interruptWritten,
            RefinementDelivered = refinementDelivered,
        };
    }

    private async Task<AgentTaskSummaryDto?> TryReplayInterruptAsync(
        IServiceProvider services, IAgentTaskReplyStore db, AgentTask task, Guid requestId, CancellationToken ct)
    {
        var key = MidTurnInterruptPolicy.ConversationKey(task.Id, requestId);
        var row = await db.FindQueuedByConversationKeyAsync(key, ct);
        if (row is null)
            return null;

        var details = await db.ListRefinedDetailsAsync(task.Id, ct);
        var interruptWritten = "not-confirmed:unknown";
        string? refinementDelivered = null;
        foreach (var detail in details)
        {
            if (MidTurnInterruptStamp.TryRead(detail, out var id, out var written, out var delivered)
                && id == requestId)
            {
                interruptWritten = written;
                refinementDelivered = delivered;
                break;
            }
        }

        var family = await db.ListFamilyUntrackedAsync(task.RootTaskId, ct);
        var summary = await services.GetRequiredService<AgentTaskService>().GetSummaryAsync(task, family);
        return summary with
        {
            InterruptWritten = interruptWritten,
            RefinementDelivered = refinementDelivered,
        };
    }

    private const int InterruptLooks = 3;
    private const int InterruptWrites = 10;
    private static readonly TimeSpan InterruptLookPause = TimeSpan.FromMilliseconds(400);
    // The tries hold the session's queue lock and its settle gate.
    internal TimeSpan InterruptLimit { get; init; } = TimeSpan.FromSeconds(10);

    private async Task<(string InterruptWritten, string? RefinementDelivered)> EvaluateInterruptAsync(
        IServiceProvider services, IAgentTaskReplyStore db, SessionMessageQueueService queue,
        AgentTaskEvent refined, Guid sessionId, Guid requestId, CancellationToken ct)
    {
        var runtime = services.GetRequiredService<AgentSessionRuntime>();
        var key = MidTurnInterruptPolicy.ConversationKey(refined.AgentTaskId, requestId);
        var gate = queue.GetLock(sessionId);
        await gate.WaitAsync(ct);
        // It starts with the first key.
        using var limit = new CancellationTokenSource();
        try
        {
            string interruptWritten;
            long? stampedAfter = null;
            for (int looks = 1, writes = 1; ; )
            {
                // Catch-up persists only. OnTurnEndAsync would take this same lock and deadlock,
                // and it can settle the task. Flush the pending row here when the new entries
                // show the turn has ended.
                var known = await db.MaxTranscriptSequenceAsync(sessionId, ct);
                var records = await runtime.CatchUpLastRecordsAsync(sessionId, ct);
                var working = await db.IsWorkingAsync(sessionId, ct);
                if (!working && await db.MaxTranscriptSequenceAsync(sessionId, ct) != known)
                    await queue.FlushPendingUnderHeldLockAsync(sessionId, ct);

                var (facts, lastSequence) = await ReadInterruptFactsAsync(
                    services, db, queue, refined.AgentTaskId, sessionId, key, requestId, working, ct);
                var decision = MidTurnInterruptPolicy.Decide(facts);
                if (!decision.Admitted)
                {
                    // The screen may have been read in the middle of a repaint.
                    if (decision.Reason is MidTurnInterruptPolicy.ComposerUnreadable or MidTurnInterruptPolicy.TurnNotShown
                        && looks < InterruptLooks)
                    {
                        looks++;
                        await Task.Delay(InterruptLookPause, ct);
                        continue;
                    }

                    interruptWritten = decision.Reason == "already-sent"
                        ? "already-sent"
                        : $"refused:{decision.Reason}";
                    break;
                }

                // Without the runner's records the end of this turn may be unknown here. It would be stored after the key
                // and count as the answer to it.
                if (records != AgentSessionRuntime.LastRecords.Read)
                {
                    interruptWritten = $"refused:{MidTurnInterruptPolicy.TranscriptUnread}";
                    break;
                }

                // The mark comes first: when the server stops here, the next request takes the key as sent. From here on
                // the caller cannot break off, so that the real outcome replaces the mark.
                var after = await db.MaxTranscriptSequenceAsync(sessionId, ct) ?? 0;
                if (after != stampedAfter)
                {
                    StampInterrupt(refined, MidTurnInterruptStamp.KeyUnknown, null, requestId, after);
                    await db.SaveAsync(ct);
                    if (stampedAfter is null)
                        limit.CancelAfter(InterruptLimit);
                    stampedAfter = after;
                    ct = CancellationToken.None;
                }

                // The time ended after a stale try: this key does not leave, and the stamp must not say that it may have.
                if (limit.IsCancellationRequested)
                {
                    interruptWritten = $"not-confirmed:{ConditionalInputOutcomes.StaleObservation}";
                    break;
                }

                try
                {
                    var result = await runtime.SendConditionalInputAsync(
                        sessionId,
                        new RunnerConditionalInputRequest(facts.SessionStartedAt!.Value, lastSequence, "\x03"),
                        limit.Token);
                    // A working Grok repaints every 50 ms. A stale reading is the one refusal that says both: nothing was
                    // written, and a new reading can succeed. Judge everything again; any other outcome is final.
                    if (result.Outcome == ConditionalInputOutcomes.StaleObservation
                        && writes < InterruptWrites && !limit.IsCancellationRequested)
                    {
                        writes++;
                        continue;
                    }

                    interruptWritten = result.Outcome == ConditionalInputOutcomes.Written
                        ? ConditionalInputOutcomes.Written
                        : $"not-confirmed:{result.Outcome}";
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex,
                        "Mid-turn interrupt write was not confirmed for session {SessionId}", sessionId);
                    interruptWritten = MidTurnInterruptStamp.KeyUnknown;
                }

                break;
            }

            var row = await db.FindQueuedByConversationKeyAsync(key, ct);
            var delivered = MidTurnInterruptPolicy.ReadRefinementDelivered(row?.DeliveryVerdict);
            StampInterrupt(refined, interruptWritten, delivered, requestId, stampedAfter);
            await db.SaveAsync(ct);
            return (interruptWritten, delivered);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// CARD-2824: another request sent a key in this start of the session, or may have, and no turn has ended after it.
    /// </summary>
    private static async Task<bool> IsInterruptUnansweredAsync(
        IAgentTaskReplyStore db, Guid taskId, AgentSession session, Guid requestId, CancellationToken ct)
    {
        var details = await db.ListRefinedDetailsAsync(
            taskId, session.Id, session.StartedAt, MidTurnInterruptStamp.Prefix, ct);
        var last = details
            .Where(detail => MidTurnInterruptStamp.TryRead(detail, out var id, out _, out _) && id != requestId)
            .Max(MidTurnInterruptStamp.KeyAfter);
        return last is { } after && !await db.HasTurnEndAfterAsync(session.Id, after, ct);
    }

    private async Task<(MidTurnInterruptFacts Facts, long LastSequence)> ReadInterruptFactsAsync(
        IServiceProvider services, IAgentTaskReplyStore db, SessionMessageQueueService queue,
        Guid taskId, Guid sessionId, string conversationKey, Guid requestId, bool working, CancellationToken ct)
    {
        var fresh = await db.FindTaskUntrackedSingleAsync(taskId, ct);
        var session = await db.FindSessionUntrackedSingleOrDefaultAsync(sessionId, ct);
        var row = await db.FindQueuedByConversationKeyAsync(conversationKey, ct);
        var client = services.GetRequiredService<ISessionRunnerClient>();

        var runnerFound = false;
        var runnerExited = false;
        DateTime? runnerGeneration = null;
        long lastSequence = 0;
        try
        {
            var runnerSession = await client.GetAsync(sessionId, ct);
            runnerFound = true;
            runnerExited = string.Equals(runnerSession.Status, "Exited", StringComparison.OrdinalIgnoreCase);
            runnerGeneration = runnerSession.AcceptedStartedAt;
            lastSequence = runnerSession.LastSequence;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Mid-turn interrupt runner read failed for session {SessionId}", sessionId);
            runnerFound = false;
        }

        var conditional = false;
        try
        {
            var caps = await client.GetCapabilitiesAsync(ct);
            conditional = caps?.Features is { } features
                && features.Contains(RunnerCapabilityFeatures.ConditionalMaintenanceInputV1, StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Mid-turn interrupt capability read failed for session {SessionId}", sessionId);
            conditional = false;
        }

        var questionOpen = session is not null && await HasOpenQuestionToolAsync(db, sessionId, ct);
        var rulesReadRunning = session?.GrokRulesState == GrokRulesState.Pending && await GrokRulesRefreshService.IsReadRunningAsync(
            services.GetRequiredService<IGrokRulesStore>(), session, UtcNow(), ct);
        var modalBlocked = await queue.IsModalBlockedAsync(sessionId, ct);
        var unanswered = session is not null && await IsInterruptUnansweredAsync(db, taskId, session, requestId, ct);

        // Last, and with its own sequence: the key is refused when the screen has changed since this reading.
        var composer = GrokComposerState.Unreadable;
        var turnShown = false;
        try
        {
            var snap = await client.GetSnapshotAsync(sessionId, ct);
            if (snap is not null
                && session is not null
                && SessionGeneration.Equal(session.StartedAt, snap.AcceptedStartedAt))
            {
                composer = GrokComposerScreen.Classify(snap.RenderedScreen);
                turnShown = GrokComposerScreen.ShowsRunningTurn(snap.RenderedScreen);
                lastSequence = snap.LastSequence;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Mid-turn interrupt snapshot read failed for session {SessionId}", sessionId);
        }

        var facts = new MidTurnInterruptFacts
        {
            Enabled = _settings.GrokMidTurnInterruptEnabled,
            Requested = true,
            Status = fresh.Status,
            TaskSessionId = fresh.AgentSessionId,
            RowSessionId = row?.AgentSessionId,
            Kind = session?.AgentKind ?? AgentKind.Raw,
            SessionStatus = session?.Status ?? SessionStatus.Created,
            RunnerFound = runnerFound,
            RunnerExited = runnerExited,
            SessionStartedAt = session?.StartedAt,
            RunnerAcceptedStartedAt = runnerGeneration,
            Working = working,
            RowStatus = row?.Status ?? QueuedMessageStatus.Canceled,
            DeliveryAttempts = row?.DeliveryAttempts ?? 0,
            RulesReadRunning = rulesReadRunning,
            QuestionOpen = questionOpen,
            ModalBlocked = modalBlocked,
            InterruptUnanswered = unanswered,
            Composer = composer,
            TurnShown = turnShown,
            ConditionalCapability = conditional,
        };
        return (facts, lastSequence);
    }

    internal static void StampInterrupt(
        AgentTaskEvent refined, string interruptWritten, string? refinementDelivered, Guid requestId,
        long? afterSequence = null)
    {
        var stamp = MidTurnInterruptStamp.Format(interruptWritten, refinementDelivered, requestId, afterSequence);
        var human = refined.Detail ?? "";
        if (human.StartsWith(MidTurnInterruptStamp.Prefix, StringComparison.Ordinal))
            human = human[(human.IndexOf('\n') + 1)..];
        var combined = stamp + "\n" + human;
        refined.Detail = ColumnText.Cut(combined, 4000);
    }

    /// <summary>
    /// The refinement as it will actually be typed — the same spill-or-inline gate a brief gets
    /// (<see cref="AgentTaskDispatcher.FitBriefForTyping"/>), against the same ceiling: a refinement
    /// is an instruction, not a deliverable, so <c>BriefInlineMaxBytes</c> is the number that
    /// governs it. Above the ceiling the full text goes to a timestamped file (never overwriting an
    /// earlier refinement's) and a pointer is typed instead; if the file cannot be written the
    /// pointer names the task's event timeline, where the head of the text is on record.
    /// </summary>
    /// <param name="agentKind">
    /// See <see cref="AgentTaskDispatcher.FitBriefForTyping"/> — a kind whose composer joins the
    /// lines we type has an inline ceiling of 0, so its refinement always travels as a file plus a
    /// join-proof pointer (CARD-0084 S1).
    /// </param>
    private string FitRefinementForTyping(
        AgentTask task, AgentTaskEvent inputEvent, DateTime now, AgentSession session,
        SessionMessageQueueService queue, out bool apiOnly, string? reportedPtyBackend = null)
    {
        apiOnly = false;
        var remote = !string.IsNullOrWhiteSpace(session.RunnerId);
        var ceilings = (remote
            ? RunnerBoundDelivery.ForRunner(_settings, reportedPtyBackend)
            : _ptyProfile?.Ceilings
                ?? _settings.CeilingsFor(PtyBackend.InboxConhost, "no pty profile — assuming the default backend"))
            .ForAgentKind(session.AgentKind);
        var body = inputEvent.InputBody!;
        if (System.Text.Encoding.UTF8.GetByteCount(body) <= ceilings.BriefInlineMaxBytes)
            return body;

        if (remote)
        {
            if (string.IsNullOrWhiteSpace(session.RunnerCwd))
            {
                apiOnly = true;
                return DelegationReportFormatter.BuildTaskInputPointer(task, inputEvent.Id, null,
                    body.Length, session.AgentKind, ceilings.SingleWriteMaxBytes);
            }
            var temporary = $".antiphon/i-{inputEvent.Id:N}";
            var bound = TypedBodySpill.InboxRelativePath(Guid.Empty.ToString("D"));
            var pointer = DelegationReportFormatter.BuildTaskInputPointer(task, inputEvent.Id, temporary,
                body.Length, session.AgentKind, ceilings.SingleWriteMaxBytes,
                boundSpillPath: bound);
            if (!queue.TryStageTaskInputSpill(session.Id, session.RunnerCwd,
                    new PhoneHomeInputSpill(temporary, body)))
            {
                apiOnly = true;
                return DelegationReportFormatter.BuildTaskInputPointer(task, inputEvent.Id, null,
                    body.Length, session.AgentKind, ceilings.SingleWriteMaxBytes);
            }
            return pointer;
        }

        string? spillPath = null;
        try
        {
            var absolute = Path.Combine(
                task.WorkingDirectory,
                ".antiphon",
                $"task-{DelegationReportFormatter.Short(task.Id)}-refinement-{now:yyyyMMddHHmmss}.md");
            Directory.CreateDirectory(Path.GetDirectoryName(absolute)!);
            File.WriteAllText(absolute, body);
            spillPath = absolute;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(
                ex, "Task {ShortId}: could not write the refinement spill file; pointing at the API instead",
                DelegationReportFormatter.Short(task.Id));
        }

        apiOnly = spillPath is null;
        return spillPath is not null
            ? DelegationReportFormatter.BuildRefinementPointer(
                task, _settings, spillPath, body.Length, session.AgentKind)
            : DelegationReportFormatter.BuildTaskInputPointer(task, inputEvent.Id, null,
                body.Length, session.AgentKind, ceilings.SingleWriteMaxBytes);
    }

    private string FitBlockedReplyForTyping(
        AgentTask task, Guid eventId, string body, AgentSession session,
        SessionMessageQueueService queue, out bool apiOnly, string? reportedPtyBackend = null)
    {
        apiOnly = false;
        if (string.IsNullOrWhiteSpace(session.RunnerId))
            return body; // The established local queue spill handles oversized desktop replies.
        var ceilings = RunnerBoundDelivery.ForRunner(_settings, reportedPtyBackend)
            .ForAgentKind(session.AgentKind);
        if (System.Text.Encoding.UTF8.GetByteCount(body) <= ceilings.SingleWriteMaxBytes)
            return body;
        if (string.IsNullOrWhiteSpace(session.RunnerCwd))
        {
            apiOnly = true;
            return DelegationReportFormatter.BuildTaskInputPointer(task, eventId, null,
                body.Length, session.AgentKind, ceilings.SingleWriteMaxBytes, reply: true);
        }
        var temporary = $".antiphon/i-{eventId:N}";
        var bound = TypedBodySpill.InboxRelativePath(Guid.Empty.ToString("D"));
        var pointer = DelegationReportFormatter.BuildTaskInputPointer(task, eventId, temporary,
            body.Length, session.AgentKind, ceilings.SingleWriteMaxBytes, reply: true,
            boundSpillPath: bound);
        if (!queue.TryStageTaskInputSpill(session.Id, session.RunnerCwd,
                new PhoneHomeInputSpill(temporary, body)))
        {
            apiOnly = true;
            return DelegationReportFormatter.BuildTaskInputPointer(task, eventId, null,
                body.Length, session.AgentKind, ceilings.SingleWriteMaxBytes, reply: true);
        }
        return pointer;
    }

    /// <summary>
    /// One Warning per cancelled boundary (CARD-0159). Deduped on the boundary's sequence so a
    /// re-trigger (split response, replay, deferred sweep that we now skip) cannot stack the same
    /// line. Task status is untouched — the task stays Working.
    /// </summary>
    private async Task RecordInterruptedTurnAsync(
        IAgentTaskReplyStore db, AgentTask task, InterruptedFacts interrupted, CancellationToken ct)
    {
        var reason = interrupted.StopReason ?? "interrupted";
        var needle = $"at #{interrupted.Sequence}";
        var already = await db.HasWarningContainingAsync(task.Id, needle, ct);
        if (already)
            return;

        db.AddEvent(NewEvent(
            task.Id, AgentTaskEventType.Warning,
            $"Turn interrupted ({reason}) at #{interrupted.Sequence} — not a report; the task stays Working.",
            UtcNow()));
        await db.SaveAsync(ct);
        _logger.LogInformation(
            "Task {ShortId}: cancelled turn at #{Seq} is not a report; staying {Status}",
            DelegationReportFormatter.Short(task.Id), interrupted.Sequence, task.Status);
    }

    private async Task<bool> SettleAsync(
        IServiceProvider services, IAgentTaskReplyStore db, AgentTask task, string report, TurnOutcome turn,
        CancellationToken ct)
    {
        using var observation = new RuntimePhase(_logger, _timeProvider, task.AgentSessionId ?? Guid.Empty,
            "settlement.entry", task.Id);
        var now = UtcNow();
        var settlementIdentity = ReviewSettlementIdentity.Capture(task);
        var previousCompletionEvidence = task.CompletionProgressEvidenceJson;
        if (!DelegationReportFormatter.TryReadReportVerdict(task.Id, report, out var verdict, out var body))
        {
            body = report;
            verdict = string.Empty;
        }

        var remote = new RemotePreparation();
        var classified = await ClassifyReportAsync(
            services, db, task, body, verdict, turn, now, remote, ct);
        if (classified is null)
            return SettlementSyncDebtPolicy.IsWaitingForAdmission(remote.Result);

        var (status, evidence, settledBody, failureReason) = classified.Value;
        // CARD-1472 D-2: a bare closing line after a retained report adds nothing. The classifier
        // handed the retained body back as the settled body; the handoff, the deliverable pointer
        // and the report file keep their values below, and the record says the turn added nothing.
        var retainedTokenOnly = IsTokenOnlyAfterRetainedReport(task, verdict, body);
        // CARD-1486 S2 (D-3): an unmarked turn the classifier Blocked with the retained marked report
        // (an unmarked arm that returns Marked) keeps every retained field the same way.
        var retainedUnmarked = verdict.Length == 0 && status == AgentTaskStatus.Blocked
            && evidence == AgentTaskReportEvidence.Marked && RetainedReportStands(task);
        // CARD-1503: the question-shaped unmarked turn is the other such arm, beside the ack after the ask.
        var retainedQuestion = retainedUnmarked && LooksLikeAQuestion(body);

        // A permitted landing is advisory evidence. It never requires progress on the task branch.
        CompletionProgressEvidence? master = null;
        if (status == AgentTaskStatus.Succeeded && task.MayPushMaster == true)
        {
            try
            {
                master = await services.GetRequiredService<TaskCompletionProgressService>()
                    .VerifyPublishedMasterAsync(task, settledBody, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Could not check master for task {ShortId}", DelegationReportFormatter.Short(task.Id));
                master = new(1, CompletionProgressAssessment.Indeterminate, TaskCompletionProgressService.MasterUnavailable);
            }
            if (remote.Result is { } syncResult)
                master = master with { RemoteSync = RemoteSyncEvidence.From(task.Attempt, syncResult) };
            RecordProgress(task, master);
        }

        // CARD-0657 D-5. Never publish Succeeded for an unconfirmed canonical checkout: Blocked
        // keeps the report, the session and the workspace, and is not a no-progress accusation.
        var remoteBlock = status == AgentTaskStatus.Succeeded ? RemoteSyncBlockReason(task, remote.Result) : null;
        if (remoteBlock is not null)
            status = AgentTaskStatus.Blocked;

        task.Result = settledBody;
        task.ReportEvidence = evidence;
        if (failureReason is not null)
            task.FailureReason = failureReason;
        task.CompletedAt = now;
        task.ConcurrencyToken = Guid.NewGuid();
        task.Status = status;
        // CARD-2583 D-6: an unpublished land child's reason is caller-visible like the no-progress failure.
        // CARD-2619 D-4: keyed on the server's own verdict, never on a report's first-line text.
        var unpublishedLandChild = status == AgentTaskStatus.Failed && remote.UnpublishedLandChild;

        // Roll the delegate's token spend up onto the task so the board and the per-root ceiling
        // see it. The four counters stay SEPARATE all the way to the price: collapsing them and
        // applying the input rate to the total is what made a $2.47 task read as $31.29
        // (CARD-0023). Cost is derived from the tier, since Claude Code reports no dollars per turn.
        if (task.AgentSessionId is Guid sessionId)
        {
            // Bounded to THIS task's window: a warm pool delegate's session outlives its first
            // task, and charging its tokens to the next one would double-count them against the
            // per-root ceiling.
            var spend = await DelegationUsageRollup.ForSessionAsync(
                db.Usage, sessionId, task.AgentKind, task.DispatchedAt, now, ct);
            task.TokensIn = spend.InputTokens;
            task.CacheReadTokens = spend.CacheReadTokens;
            task.CacheCreationTokens = spend.CacheCreationTokens;
            task.TokensOut = spend.OutputTokens;
            // Priced by KIND as well as tier: the tiers are an abstraction over model families
            // that cost nothing alike, and a Grok delegate run through the Claude ladder reads
            // several times its real spend (CARD-0084 S5). ClaudeCode is the column default, so
            // every Claude task — and every row written before kinds existed — is unmoved.
            task.CostUsd = DelegationCost.Estimate(
                _settings.Pricing, task.ModelLevel, spend, now, task.AgentKind);
            task.CostPricingVersion = DelegationCost.PricingVersionFor(task.AgentKind);
        }

        if (!retainedTokenOnly && !retainedUnmarked)
        {
            // The delegate was told to spill a long report to a file. Note it if it did — and if it
            // ignored the instruction, write the file ourselves so the excerpt has somewhere to point.
            task.ResultFilePath = await ResolveReportFileAsync(services, task, settledBody, ct);
            var handoff = PipelineHandoff.TryParse(settledBody);
            handoff = InterimVerificationPolicy.CapHandoff(task, handoff);
            task.NextStage = handoff.Kind;
            task.NextHandoff = handoff.Handoff;
            await db.ApplySuccessorFenceAsync(task, now, ct);
            if (remoteBlock is not null)
            {
                // Nobody dispatches Review against an unknown SHA.
                task.NextStage = PipelineHandoffKind.Decide;
                task.NextHandoff = remoteBlock is RemoteSettlementSyncReasons.MirrorUnpublished
                    or RemoteSettlementSyncReasons.MirrorNotOnBranch or RemoteSettlementSyncReasons.MirrorSequencer
                    ? $"Runner sync blocked ({remoteBlock}). Recover the retained runner mirror, "
                      + "then reply to this task for a fresh completion report."
                    : remoteBlock == WorkspaceAdmissionBusyException.ProblemCode
                    ? $"Runner sync blocked ({remoteBlock}): wait for workspace admission to clear, then reply "
                      + "to this task for a fresh completion report."
                    : $"Runner sync blocked ({remoteBlock}): repair the desktop checkout or the task branch "
                      + "on origin, then reply to this task for a fresh completion report.";
            }
            (task.DeliverablePath, task.DeliverableRef) = await ResolveDeliverableAsync(
                services, task, settledBody, handoff.ArtifactPath, ct, remote.Result);
            if (task.Status == AgentTaskStatus.Succeeded && task.OutboundDeliveryId is null)
                await TryBuildDeliverableBundleAsync(services, db, task, settledBody, ct);
        }

        // What the report was built from, on the record. The report is the turn-ending response's
        // own text, so a delegate that front-loaded findings mid-turn left some behind — name how
        // much, or that loss is invisible from every surface (CARD-0046 slice 2). CARD-0159 adds
        // the verdict / evidence class so a Succeeded that was not positively reported is never silent.
        // CARD-1472: a token-only turn is recorded as adding nothing, never as a report of N characters.
        var reported = retainedTokenOnly
            ? RetainedReportStandsDetail(verdict, settledBody.Length)
            : retainedQuestion
            ? UnmarkedQuestionRetainedDetail(turn.Boundary?.Sequence, body, settledBody.Length)
            : retainedUnmarked
            ? UnmarkedAfterAskRetainedDetail(turn.Boundary?.Sequence, body.Length, settledBody.Length)
            : DescribeReported(
                settledBody.Length, turn, evidence, string.IsNullOrEmpty(verdict) ? null : verdict);

        var eventType = task.Status switch
        {
            AgentTaskStatus.Blocked => AgentTaskEventType.Blocked,
            AgentTaskStatus.Failed => AgentTaskEventType.Failed,
            _ => AgentTaskEventType.Completed,
        };
        var eventDetail = (task.FailureCode == AgentTaskFailureCode.CompletedWithoutProgress || unpublishedLandChild)
            && failureReason is not null
            ? failureReason
            : task.Status == AgentTaskStatus.Blocked && evidence == AgentTaskReportEvidence.QuestionHeuristic
                ? BlockedQuestion.BlockedEventDetail(settledBody)
                : retainedQuestion
                ? BlockedQuestion.BlockedEventDetail(body)
                : reported;
        var publishedMasterSha = master is { Assessment: CompletionProgressAssessment.ProgressObserved }
            ? master.ClaimedSha : null;
        if (publishedMasterSha is not null)
            eventDetail = $"Landed on origin/master at {publishedMasterSha}. {eventDetail}";
        // CARD-0544 D-9: retain this exact event object; a later merge-back may append another
        // Completed event, and the completion obligation is keyed to this settlement's event only.
        var settlementEvent = NewEvent(task.Id, eventType, eventDetail, now);
        db.AddEvent(settlementEvent);
        // CARD-1503: the Block records the question; the record also says the retained report stands.
        // The caller note names the question and carries this settlement's own identity (review D-1/D-2).
        RetainedQuestionBlock? questionBlock = null;
        if (retainedQuestion)
        {
            db.AddEvent(NewEvent(task.Id, AgentTaskEventType.Warning, reported, now));
            if (BlockedNote.RetainedQuestion(task, settlementEvent.Detail) is { } asked)
                questionBlock = new RetainedQuestionBlock(settlementEvent.Id, asked);
        }
        if (task.Status == AgentTaskStatus.Failed)
            await TaskSupervisionNoticeWriter.RecordFailureAsync(db.SupervisionNotices, task, settlementEvent, now, ct);
        // Reuse a done report's inspection. A stopped report is inspected only after its save.
        var runnerWarning = remote.Result is { } inspected
            ? MirrorWarning(task, inspected.MirrorSha, inspected.MirrorRelation, inspected.MirrorDirty,
                inspected.MirrorInspection ?? inspected.Reason, inspected.UnpublishedCommits, inspected.MirrorPushed)
            : null;
        if (remoteBlock is not null)
        {
            var sync = remote.Result!;
            var recovery = sync.Reason switch
            {
                RemoteSettlementSyncReasons.MirrorUnpublished or RemoteSettlementSyncReasons.MirrorNotOnBranch
                    or RemoteSettlementSyncReasons.MirrorSequencer or RemoteSettlementSyncReasons.MirrorUnavailable =>
                    $"Inspect the retained mirror at {sync.MirrorSha ?? "unknown"} "
                    + "and recover the work before replying with a fresh completion report.",
                RemoteSettlementSyncReasons.MirrorDiverged =>
                    $"The mirror is at {sync.MirrorSha}, "
                    + $"baseline {sync.BaselineSha}. This branch is fast-forward-only. Dispatch a fresh Code task "
                    + $"on the same runner with --runner {task.RunnerId} --start-ref <wanted-base>; cherry-pick "
                    + $"the retained commits from local branch {task.WorktreeBranch} and push.",
                RemoteSettlementSyncReasons.Diverged =>
                    $"Review the pushed tip {sync.RemoteSha} (Worktree Review with --start-ref {sync.RemoteSha}), "
                    + $"then scripts/antiphon delegate land <owner> --expected-source-sha {sync.RemoteSha} "
                    + "--review-evidence-id <guid> --recover-reviewed-source.",
                WorkspaceAdmissionBusyException.ProblemCode =>
                    "The report is retained. Once workspace admission is available, reply to this task "
                    + "for a fresh completion report.",
                _ => "The report is retained and the desktop checkout was left as found; repair it, then reply "
                    + "to this task for a fresh completion report.",
            };
            var state = sync.State == RemoteSettlementSyncState.Pending ? "unavailable" : sync.State.ToString().ToLowerInvariant();
            var block = $"Runner sync {state}: {remoteBlock}. {recovery}";
            runnerWarning = runnerWarning is null ? block : $"{block}\n{runnerWarning}";
        }
        if (runnerWarning is not null)
            db.AddEvent(NewEvent(task.Id, AgentTaskEventType.Warning, runnerWarning, now));

        // A settlement that could not get the final message is LOUD (CARD-0046 slice 3). Succeeded
        // is still the right status — the work happened and the text is real — but "Succeeded" on
        // its own says the caller got the verdict, and here it did not. Three surfaces, because the
        // whole character of this failure was that every surface said the task was fine: an event on
        // the task, an incident on the agent's timeline, and a line the CALLER reads above the
        // report itself.
        string? callerWarning = runnerWarning;
        if (retainedTokenOnly || retainedUnmarked)
            callerWarning = callerWarning is null ? reported : $"{callerWarning}\n\n{reported}";
        if (remoteBlock is null
            && remote.Result is { State: RemoteSettlementSyncState.Pending } pendingSync
            && task.Status is AgentTaskStatus.Succeeded or AgentTaskStatus.Failed)
        {
            var pendingWarning = SettlementSyncDebtPolicy.PendingWarning(task, pendingSync);
            callerWarning = callerWarning is null ? pendingWarning : $"{pendingWarning}\n\n{callerWarning}";
            db.AddEvent(NewEvent(task.Id, AgentTaskEventType.Warning, pendingWarning, now));
        }

        if (master is null && task.CompletionProgressEvidenceJson is not null
            && TaskProgressJson.TryReadEvidence(task.CompletionProgressEvidenceJson) is { } progressEvidence
            && (TaskCompletionProgressService.ProgressWarning(progressEvidence)
                ?? (task.Workspace == WorkspaceMode.Worktree
                    && TaskCompletionProgressService.MissingCommitIsAWarning(task.Role, task.Goal)
                    ? TaskCompletionProgressService.NoPushedProgressWarning(progressEvidence,
                        task.WorktreeBranch is null ? null : task.WorktreeBranch.StartsWith("refs/", StringComparison.Ordinal)
                            ? task.WorktreeBranch : "refs/heads/" + task.WorktreeBranch)
                    : null)) is { } progressWarning)
        {
            callerWarning = callerWarning is null ? progressWarning : $"{callerWarning}\n\n{progressWarning}";
            db.AddEvent(NewEvent(task.Id, AgentTaskEventType.Warning, progressWarning, now));
        }

        if (turn.FinalMessageMissing)
        {
            var missing = FinalMessageMissingWarning(settledBody.Length, _settings.FinalMessageGraceSeconds);
            callerWarning = callerWarning is null ? missing : $"{missing}\n\n{callerWarning}";
            db.AddEvent(NewEvent(
                task.Id, AgentTaskEventType.Warning,
                FinalMessageMissingDetail(settledBody.Length, _settings.FinalMessageGraceSeconds), now));
        }

        if (turn.Boundary is { AnswerUnconfirmed: true })
        {
            const string warning = "The caller's answer was not confirmed in the transcript before this report. Check the result against that answer.";
            callerWarning = callerWarning is null ? warning : $"{warning}\n\n{callerWarning}";
            db.AddEvent(NewEvent(task.Id, AgentTaskEventType.Warning, warning, now));
        }

        // Same three surfaces, different fact: the turn handed work to background subagents that
        // never came back (CARD-0046 slice 4). Succeeded is still right — the delegate did what it
        // could — but this report is at best incomplete and may be the announcement of work that
        // never landed, which is not something the caller can tell from the text.
        if (turn.AbandonedSubagents > 0)
        {
            var detail = SubagentsNeverReportedDetail(turn.AbandonedSubagents, _settings.SubagentGraceMinutes);
            callerWarning = callerWarning is null ? detail : $"{callerWarning}\n\n{detail}";
            db.AddEvent(NewEvent(task.Id, AgentTaskEventType.Warning, detail, now));
        }

        // Direct landing tasks leave the branch for the caller. Only ordinary tasks merge back.
        string? workspaceNote = publishedMasterSha is null ? null : $"origin/master contains {publishedMasterSha}";
        if (master is null && task.Status == AgentTaskStatus.Succeeded && task.Workspace == WorkspaceMode.Worktree)
        {
            var progressEvidenceForMerge = TaskProgressJson.TryReadEvidence(task.CompletionProgressEvidenceJson);
            var cleanupOnly = task.Role != AgentTaskRole.Code && remote.Result is null
                && progressEvidenceForMerge is
                    { Assessment: CompletionProgressAssessment.NoAttributedProgress, Reason: "no_movement" };
            if (progressEvidenceForMerge is not null
                && !TaskCompletionProgressService.AllowsAutomaticWorkspaceMutation(progressEvidenceForMerge)
                && !cleanupOnly)
            {
                workspaceNote = $"branch {task.WorktreeBranch} left for review";
                db.AddEvent(NewEvent(
                    task.Id, AgentTaskEventType.Completed,
                    $"Alternate or unavailable progress does not authorize merge-back; {workspaceNote}.", now));
            }
            else
                workspaceNote = await MergeBackAsync(services, db, task, now, ct, remote.Result, cleanupOnly);
        }

        // CARD-0657 D-6/D-7. The caller reads the full source SHA it reviews and lands against.
        if (task.Status == AgentTaskStatus.Succeeded
            && remote.Result is { State: RemoteSettlementSyncState.Synchronized, DesktopAfterSha: { } syncedSha })
        {
            db.AddEvent(NewEvent(
                task.Id, AgentTaskEventType.Merged,
                $"Desktop worktree confirmed at the runner's pushed commit {syncedSha}.", now));
            workspaceNote = workspaceNote is null ? $"source {syncedSha}" : $"{workspaceNote}; source {syncedSha}";
        }

        if (remoteBlock is null
            && publishedMasterSha is null
            && remote.Result is { State: RemoteSettlementSyncState.Pending } pendingNote
            && task.Status is AgentTaskStatus.Succeeded or AgentTaskStatus.Failed)
            workspaceNote = SettlementSyncDebtPolicy.WorkspaceNote(task, pendingNote);

        string? gitHeader;
        string? gitWarning;
        var commitNote = await TryCommitOnSettleAsync(services, db, task, settledBody, now, ct);
        if (master?.Reason is { } reason)
        {
            gitHeader = "unverified";
            gitWarning = $"Warning: {reason}. Check the landing on origin/master.";
            db.AddEvent(NewEvent(task.Id, AgentTaskEventType.Warning, gitWarning, now));
        }
        else if (publishedMasterSha is not null)
        {
            (gitHeader, gitWarning) = ("landed", null);
        }
        else if (commitNote is not null)
        {
            gitHeader = commitNote.Header;
            gitWarning = commitNote.Warning;
        }
        else
        {
            (gitHeader, gitWarning) = await TryDescribeGitAsync(services, db, task, settledBody, now, ct, remote.Result);
        }

        if (task.Role == AgentTaskRole.Commit)
        {
            var audit = await AuditCommitChildAsync(services, db, task, now, ct);
            if (audit is not null)
                gitWarning = gitWarning is null ? audit : $"{gitWarning}\n\n{audit}";
        }

        if (gitWarning is not null)
            callerWarning = callerWarning is null ? gitWarning : $"{callerWarning}\n\n{gitWarning}";

        // Both settlement and the caller must classify the same raw report. The displayed body
        // omits the final token and may itself contain a token-shaped line.
        var reviewEvidence = task.Role == AgentTaskRole.Review && task.Stage == OrchestrationStage.Review
            ? ReviewEvidence.TryParse(report) : default;
        var stageRecording = task.Stage is not null
            ? await RecordDelegateStageOutcomeAsync(services, db, task, report, reviewEvidence, now,
                remote.Result, settlementEvent, settlementIdentity, ct) : null;
        if (stageRecording?.Warning is { } consistencyWarning)
            callerWarning = string.IsNullOrWhiteSpace(callerWarning)
                ? consistencyWarning : callerWarning.Trim() + "\n\n" + consistencyWarning;
        if (task.Role == AgentTaskRole.Review && task.Status == AgentTaskStatus.Succeeded
            && reviewEvidence.Warning == ReviewEvidence.NotStandaloneWarning)
        {
            const string evidenceWarning = "review-evidence-warning=review_evidence_not_standalone: "
                + "Evidence was ignored because it was fenced, quoted or indented; "
                + "submit the evidence block as bare lines before the next-stage block.";
            callerWarning = string.IsNullOrWhiteSpace(callerWarning)
                ? evidenceWarning : callerWarning.Trim() + "\n\n" + evidenceWarning;
        }

        // A finished Merge task is what un-blocks the conflicted task it was spawned for.
        ResolvedOwner? resolvedOwner = null;
        if (task.Status == AgentTaskStatus.Succeeded && task.Role == AgentTaskRole.Merge)
            resolvedOwner = await ResolveConflictedParentAsync(services, db, task, now, ct);
        else if (task.Role == AgentTaskRole.Merge)
            await MergeHelperOutcome.RecordUnresolvedAsync(db.MergeHelpers, task, now, ct);

        // What the delegate ACTUALLY touched, against what it said it would (CARD-0063 S4).
        // Before ReleaseDelegateAsync, which retires the ephemeral agent whose working directory
        // the file data hangs off. Observability only: it can add an event and fill a column, and
        // it can do neither of those things badly enough to stop a settlement.
        var drift = await RecordScopeDriftAsync(services, db, task, now, ct);

        // A settled delegate is not spent — it is WARM. A Shared task's agent goes into the pool
        // for follow-ups and unrelated work in its directory; only worktree delegates retire on
        // the spot (their directory dies with the merge). Blocked tasks keep everything — the
        // session is how the conversation continues. CARD-0286's zero-progress failure keeps the
        // worktree for inspection and records the incident before release so cascade-delete of
        // the ephemeral agent cannot erase it (CARD-0085's ownership-safe order).
        //
        // CARD-0319: persist the task row and deliver the parent note BEFORE releasing the
        // agent. KillAsync's own SaveChanges used to flush this tracker (including the still-
        // uncommitted settlement); the pool sweeper then deleted the agent; the later save
        // threw; OnTurnEndAsync swallowed it and skipped delivery.
        if ((task.FailureCode == AgentTaskFailureCode.CompletedWithoutProgress || unpublishedLandChild)
            && failureReason is not null)
        {
            callerWarning = callerWarning is null ? failureReason : $"{failureReason}\n\n{callerWarning}";
        }

        // CARD-0544 D-9: the caller's completion is an obligation committed WITH the settlement.
        // Added before any helper below can flush this tracker (the zero-progress incident saves),
        // so a terminal task/outcome can never commit without it. CARD-0657: a runner-sync block is a
        // decide repair handoff, not a question, and owes the same obligation.
        var runnerSyncBlock = remoteBlock is not null || task.Status == AgentTaskStatus.Blocked
            && services.GetService<IOptions<BlockedTaskParkingOptions>>()?.Value.Enabled == true;
        // The expiry obligation survives a more specific Diverged or Rewound refusal.
        var owesCompletion = remote.Result?.AdmissionExpired == true
            ? TaskCompletionNotification.AppliesToAdmissionExpiry(task)
            : runnerSyncBlock
                ? TaskCompletionNotification.AppliesToRunnerSyncBlock(task)
                : TaskCompletionNotification.Applies(task);
        // Snapshot the final successor observation before composing the caller's header.
        // Child reservation rechecks under the existing card/handoff admission locks.
        await db.ApplySuccessorFenceAsync(task, now, ct);
        using var refinements = await SettleRefinementsAsync(services, db, task, turn.Boundary, now, ct);
        if ((!retainedTokenOnly && !retainedUnmarked)
            || TaskProgressJson.TryReadReportSettlement(previousCompletionEvidence)?.Attempt == task.Attempt)
        {
            var currentHandoff = SettledHandoff(task, settledBody);
            task.CompletionProgressEvidenceJson = TaskProgressJson.RecordReportSettlement(task.CompletionProgressEvidenceJson,
                new(task.Attempt, settlementEvent.Id, currentHandoff.Kind, currentHandoff.Handoff, evidence));
        }
        var completion = owesCompletion
            ? await AddCompletionObligationAsync(services, db, task, settlementEvent, settledBody, now,
                workspaceNote, callerWarning, drift, gitHeader, ct, questionBlock)
            : null;

        if (task.FailureCode == AgentTaskFailureCode.CompletedWithoutProgress
            && task.AgentSessionId is Guid noProgressFrom)
        {
            await RecordIncidentOnceAsync(
                services, db, task, noProgressFrom,
                AgentIncidentKind.DelegateCompletedWithoutProgress,
                $"Delegate task {DelegationReportFormatter.Short(task.Id)} reported completion without worktree progress",
                failureReason ?? "The delegate reported completion but Antiphon observed no post-dispatch worktree progress.",
                ct, AlertSeverity.Error);
        }

        // CARD-0691 D-2: a reported failed verdict releases exactly like Succeeded. The judgement is
        // about the agent, not the verdict (see ReleaseDelegateAsync); skipping it left the delegate
        // Running with no PoolIdleSince and no owner, invisible to the janitor, for days. Blocked
        // still keeps: its session is the conversation the caller continues.
        var shouldRelease = task.FailureCode == AgentTaskFailureCode.CompletedWithoutProgress
            || task.Status is AgentTaskStatus.Succeeded or AgentTaskStatus.Failed
            || (task.Status == AgentTaskStatus.Blocked
                && services.GetService<TerminalRunnerSeatReleaseService>()?.OwnsAutomaticPath(task) == true);
        var killSession = task.FailureCode != AgentTaskFailureCode.CompletedWithoutProgress;

        // CARD-1082 D-5. The debt row commits with this settlement. A crash before commit rolls
        // both back; the unique (TaskId, Attempt) index is the duplicate guard, not a pre-query.
        if (remoteBlock is null
            && remote.Result is { State: RemoteSettlementSyncState.Pending } owed
            && task.Status is AgentTaskStatus.Succeeded or AgentTaskStatus.Failed
            && !db.HasLocalSyncDebt(task.Id, task.Attempt))
        {
            db.AddSyncDebt(new AgentTaskSyncDebt
            {
                Id = Guid.NewGuid(),
                TaskId = task.Id,
                Attempt = task.Attempt,
                SettlementEventId = settlementEvent.Id,
                RunnerId = task.RunnerId,
                WorktreePath = task.WorktreePath,
                RemoteWorktreePath = task.RemoteWorktreePath,
                RepositoryPath = task.RepoPath,
                FullRef = owed.FullRef,
                BaselineSha = owed.BaselineSha,
                SourceSha = owed.RemoteSha,
                DesktopBeforeSha = owed.DesktopBeforeSha,
                EndpointFingerprint = owed.EndpointFingerprint,
                WorkspaceSnapshotJson = await SettlementSyncWorkspaceSnapshot.CaptureAsync(new TaskWorkspaceContextResolver(db.WorkspaceContexts, db.UnitOfWork, db.RowLocks), task, ct),
                State = AgentTaskSyncDebtState.Pending,
                ReasonCode = owed.Reason ?? RemoteSettlementSyncReasons.LeaseBusy,
                Attempts = 0,
                Revision = 0,
                NextAttemptAt = now,
                CreatedAt = now,
                UpdatedAt = now,
            });
        }

        await PersistDeliverThenReleaseAsync(
            services, db, task, now, settledBody, ct,
            release: shouldRelease,
            killSession: killSession,
            workspaceNote: workspaceNote,
            warning: callerWarning,
            drift: drift,
            git: gitHeader,
            commitOutcome: commitNote?.Durable == true,
            completion: completion,
            inspectStoppedMirror: remote.Result is null && verdict is ("failed" or "blocked") && HasStoppedMirror(task),
            reviewRepair: stageRecording?.Repair,
            questionBlock: questionBlock,
            resolvedOwner: resolvedOwner,
            afterPersist: async token =>
            {
                refinements?.Dispose();
                // CARD-1474: before the parent hears the report and before the turn-end flush.
                await RetireObsoleteClosingNudgeAsync(services, db, task, token);

                if (turn.FinalMessageMissing && task.AgentSessionId is Guid missingFrom)
                {
                    await RecordFinalMessageMissingAsync(
                        services, db, task, missingFrom,
                        $"Task {DelegationReportFormatter.Short(task.Id)} settled without the delegate's final "
                        + $"message. {FinalMessageMissingDetail(settledBody.Length, _settings.FinalMessageGraceSeconds)} "
                        + "The caller has been told the report may be preamble; the whole turn is in this "
                        + "session's transcript.",
                        token);
                }

                if (turn.AbandonedSubagents > 0 && task.AgentSessionId is Guid abandonedFrom)
                {
                    await RecordIncidentOnceAsync(
                        services, db, task, abandonedFrom,
                        AgentIncidentKind.DelegateSubagentsNeverReported,
                        $"Delegate task {DelegationReportFormatter.Short(task.Id)} settled with background "
                        + "subagents unreported",
                        $"Task {DelegationReportFormatter.Short(task.Id)} settled while "
                        + $"{turn.AbandonedSubagents} background subagent(s) it launched had still not "
                        + $"reported after {_settings.SubagentGraceMinutes} minutes. The stored report may be "
                        + "the delegate's announcement of that work rather than its outcome — the launches "
                        + "and any notifications are in this session's transcript.",
                        token);
                }

                _logger.LogInformation(
                    "Task {ShortId} settled as {Status} ({Chars:N0} chars, ${Cost:0.000}, {Evidence})",
                    DelegationReportFormatter.Short(task.Id), task.Status, settledBody.Length, task.CostUsd, evidence);
            });
        return false;
    }

    /// <summary>
    /// Map the task's touched paths onto the repo's areas, store them on the row, and write one
    /// <see cref="AgentTaskEventType.ScopeDrift"/> event when the declaration did not cover them
    /// (CARD-0063 S4). Returns the completion header's <c>drift=</c> value, or null.
    ///
    /// <para><b>It never blocks, holds, kills or re-types anything</b> — that is the whole design
    /// decision (§2.5): a path hook could only ever be armed in a worktree, where an out-of-area
    /// write is already isolated, and it would turn every wrong prediction into a stuck delegate at
    /// exactly the moment it found the file nobody predicted. And it never throws: observability
    /// must not be able to break settlement.</para>
    /// </summary>
    private async Task<string?> RecordScopeDriftAsync(
        IServiceProvider services, IAgentTaskReplyStore db, AgentTask task, DateTime now, CancellationToken ct)
    {
        if (task.AgentId is not Guid agentId)
            return null;

        try
        {
            if (services.GetService<AgentFilesService>() is not { } files)
                return null;

            var dto = await files.GetFilesAsync(agentId, since: null, ct);
            if (dto?.Files is not { Count: > 0 } touched)
                return null;

            var map = services.GetService<AreaMapLoader>()?.Load(task.RepoPath) ?? AreaMap.Empty;
            var result = ScopeDriftPolicy.Evaluate(task.Scope, touched.Select(f => f.Path), map);
            task.ObservedScope = result.ObservedScope;

            if (ScopeDriftPolicy.DescribeDrift(task.Scope, result.Drifted) is not { } detail)
                return null;

            db.AddEvent(NewEvent(task.Id, AgentTaskEventType.ScopeDrift, detail, now));
            _logger.LogInformation(
                "Task {ShortId} drifted: {Detail}", DelegationReportFormatter.Short(task.Id), detail);
            return ScopeDriftPolicy.DescribeHeader(result.Drifted);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                ex, "Could not record scope drift for task {ShortId}.",
                DelegationReportFormatter.Short(task.Id));
            return null;
        }
    }

    /// <summary>
    /// CARD-0085: the delivery watchdog (or the dead-session twin) was about to write Failed
    /// because the session ingested nothing, but the working directory has positive evidence the
    /// work happened. Succeeded is the right status — Failed is what makes a less-careful caller
    /// redispatch on top of already-pushed work — and CARD-0046's "Succeeded but loud" is how the
    /// recovered verdict stays visible: Warning event, incident, caller-facing caveat.
    ///
    /// Does not bind or ingest the refused file. Does not kill the session (CARD-0056: a kill on
    /// a false Failed is how you kill a live worker).
    /// </summary>
    public async Task RecoverFromBindRefusalAsync(
        Guid taskId, DelegateBindRefusalEvidence evidence, CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IAgentTaskReplyStore>();
        var task = await db.FindOpenTaskTrackedAsync(taskId, ct);
        if (task is null)
            return;

        var now = UtcNow();
        var where = evidence.Describe();
        var ingested = task.AgentSessionId is Guid sid
            ? await db.CountTranscriptEntriesAsync(sid, ct)
            : 0;
        var (note, warning, incidentSummary, incidentDetail) = BindRefusalRecoveryText(
            DelegationReportFormatter.Short(task.Id), where, ingested);

        // CARD-0657 D-5. A runner task's work is on its pushed branch, and no prompt correlated a report
        // with this task. Only a full SHA its own done report names (as this server received it) can
        // confirm it: fetch the task's own branch and settle like a correlated report only when origin's tip
        // IS that commit and descends from the dispatch base. Anything else blocks, keeping the session and
        // the workspace, until a fresh correlated report confirms S; Review must not start from an unconfirmed branch.
        var runnerTask = RemoteWorkspaceService.IsEligible(task);
        RemoteSettlementSyncResult? prepared = null;
        string? unconfirmed = null;
        if (runnerTask)
        {
            var named = evidence.NamedCommits();
            if (named.Count == 0)
                unconfirmed = "the recovered evidence names no full commit SHA";
            else
            {
                prepared = await PrepareRemoteAsync(scope.ServiceProvider, task, ct, named);
                // Left open: the delivery watchdog's next sweep recovers again and continues the wait.
                if (StillWaitingForSync(task, prepared))
                    return;
                unconfirmed = await RunnerRecoveryBlockReasonAsync(scope.ServiceProvider, task, note, named, prepared, ct);
            }
        }

        var runnerUnconfirmed = unconfirmed is not null;
        var confirmedSha = runnerTask && !runnerUnconfirmed ? prepared!.DesktopAfterSha : null;
        if (runnerUnconfirmed)
        {
            note = $"Blocked: bind refusal recovery cannot confirm the runner's pushed commit ({unconfirmed}; work may be "
                + $"at {where}); no correlated completion report settled it and the desktop checkout was not confirmed.";
            warning = $"WARNING: runner task {DelegationReportFormatter.Short(task.Id)} was recovered from a bind refusal "
                + $"without a confirmed desktop SHA or a matching completion report ({unconfirmed}). Branch "
                + $"{task.WorktreeBranch} is unconfirmed and not prepared for Review; reply to this task for a fresh "
                + "completion report.";
        }
        else if (confirmedSha is not null)
        {
            note = $"Succeeded: bind refusal recovery confirmed the runner's pushed commit {confirmedSha} on "
                + $"{prepared!.FullRef}: origin's tip is the commit the recovered evidence names ({where}) and descends "
                + "from the dispatch base. No prompt correlated the report with this task.";
        }

        task.Status = runnerUnconfirmed ? AgentTaskStatus.Blocked : AgentTaskStatus.Succeeded;
        task.Result = note;
        if (task.DesktopWorkspaceKind == DesktopWorkspaceKind.RefOnly && evidence.HeldReport is { Length: > 0 } held)
        {
            task.Result = note + "\n\nRetained uncorrelated completion report:\n\n" + held;
            task.ResultFilePath = await ResolveReportFileAsync(scope.ServiceProvider, task, task.Result, ct);
        }
        task.FailureReason = null;
        task.CompletedAt = now;
        task.RecoveredAt = now;
        task.ConcurrencyToken = Guid.NewGuid();
        if (runnerUnconfirmed)
        {
            task.NextStage = PipelineHandoffKind.Decide;
            task.NextHandoff = "Runner bind-refusal recovery is unconfirmed: reply to this task for a fresh completion "
                + "report that confirms the pushed commit before any Review or land.";
        }

        // CARD-0544 D-9: retain this exact event; the completion obligation is keyed to it.
        var settlementEvent = NewEvent(
            task.Id, runnerUnconfirmed ? AgentTaskEventType.Blocked : AgentTaskEventType.Completed, note, now);
        db.AddEvent(settlementEvent);
        db.AddEvent(NewEvent(task.Id, AgentTaskEventType.Warning, warning, now));

        string? workspaceNote = null;
        if (runnerUnconfirmed)
            workspaceNote = $"branch {task.WorktreeBranch} unconfirmed; workspace retained";
        else if (task.Workspace == WorkspaceMode.Worktree)
        {
            if (confirmedSha is not null
                && TaskProgressJson.TryReadEvidence(task.CompletionProgressEvidenceJson) is { } progressEvidence
                && !TaskCompletionProgressService.AllowsAutomaticWorkspaceMutation(progressEvidence))
            {
                workspaceNote = $"branch {task.WorktreeBranch} left for review";
                db.AddEvent(NewEvent(
                    task.Id, AgentTaskEventType.Completed,
                    $"Alternate or unavailable progress does not authorize merge-back; {workspaceNote}.", now));
            }
            else
                workspaceNote = await MergeBackAsync(scope.ServiceProvider, db, task, now, ct, prepared);
        }

        // CARD-0657 D-6/D-7: the caller reads the full source SHA it reviews and lands against.
        if (confirmedSha is not null && prepared!.State == RemoteSettlementSyncState.Synchronized)
        {
            db.AddEvent(NewEvent(
                task.Id, AgentTaskEventType.Merged,
                $"Desktop worktree confirmed at the runner's pushed commit {confirmedSha}.", now));
            workspaceNote = workspaceNote is null ? $"source {confirmedSha}" : $"{workspaceNote}; source {confirmedSha}";
        }

        // CARD-0544 D-9: a profile-v1 caller's completion is an obligation committed WITH this
        // settlement — added before the incident below flushes the tracker.
        using var refinements = await SettleRefinementsAsync(scope.ServiceProvider, db, task, null, now, ct);
        var completion = TaskCompletionNotification.AppliesToRunnerSyncBlock(task)
            ? await AddCompletionObligationAsync(scope.ServiceProvider, db, task, settlementEvent, note, now,
                workspaceNote, warning, drift: null, git: null, ct)
            : null;

        // Incident before release: AgentIncidents cascade-delete with the agent row, and a
        // worktree pool delegate's ordinary success removes that row.
        if (task.AgentSessionId is Guid sessionId)
        {
            await RecordIncidentOnceAsync(
                scope.ServiceProvider, db, task, sessionId,
                AgentIncidentKind.DelegateBindRefusalRecovered,
                incidentSummary,
                incidentDetail,
                ct);
        }

        // Ordinary success release, minus the kill: the session may still be a live worker whose
        // only crime was an unbound transcript (CARD-0056). killSession: false also skips the
        // agent-row delete so the incident just recorded is not cascaded away.
        // CARD-0319: persist + deliver before release, same order as SettleAsync.
        await PersistDeliverThenReleaseAsync(
            scope.ServiceProvider, db, task, now, note, ct,
            release: task.Status == AgentTaskStatus.Succeeded,
            killSession: false,
            workspaceNote: workspaceNote,
            warning: warning,
            completion: completion,
            afterPersist: _ =>
            {
                refinements?.Dispose();
                _logger.LogWarning(
                    "Task {ShortId} {Phrase} ({Evidence}); settled {Status}. Session not killed.",
                    DelegationReportFormatter.Short(task.Id),
                    ingested == 0
                        ? "recovered from an unbound session (zero ingested transcript rows)"
                        : $"settled from workspace evidence with a bound transcript ({ingested} ingested transcript row(s); no report was read)",
                    where, task.Status);
                return Task.CompletedTask;
            });
    }

    /// <summary>
    /// CARD-0551 D-3: the recovery text states the real ingested-row count. Zero keeps today's
    /// unbound-session wording; N &gt; 0 names the bound transcript so the warning cannot lie.
    /// </summary>
    internal static (string Note, string Warning, string IncidentSummary, string IncidentDetail)
        BindRefusalRecoveryText(string shortId, string where, int ingested)
    {
        if (ingested <= 0)
        {
            return (
                $"Recovered from an unbound session; work is at {where}. C1–C4 were not changed.",
                $"WARNING: this task was recovered from an unbound session (zero ingested transcript "
                + $"rows). The work is at {where}. C1–C4 were not changed. Do not redispatch — that "
                + "would run again on top of already-landed work.",
                $"Delegate task {shortId} recovered from an unbound session",
                $"task {shortId} recovered from an unbound session; work is at {where}. C1–C4 were not changed.");
        }

        var phrase =
            $"settled from workspace evidence with a bound transcript ({ingested} ingested transcript row(s); no report was read)";
        return (
            $"Succeeded: {phrase}; work is at {where}. C1–C4 were not changed.",
            $"WARNING: this task was {phrase}. The work is at {where}. C1–C4 were not changed. Do not redispatch — that would run again on top of already-landed work.",
            $"Delegate task {shortId} {phrase}",
            $"task {shortId} {phrase}; work is at {where}. C1–C4 were not changed.");
    }

    /// <summary>
    /// The turn ended and produced NO text at all — not the turn-ending response's, not anything
    /// earlier. Measured 1 in 180 responses: a lone <c>end_turn</c> thinking record followed 106 ms
    /// later by "API Error: Connection lost mid-response".
    ///
    /// <para>Failing is the correct verdict, not a fallback. Succeeded with an empty report tells the
    /// caller the work is done and hands it nothing; leaving the task Dispatched hides it until the
    /// 10-minute delivery watchdog kills it with a reason about undelivered briefs that is simply
    /// untrue here. Failed with this reason is retryable by the caller and says what happened.</para>
    ///
    /// <para>The delegate goes through the ordinary release path: its session is alive and healthy —
    /// one response died, not the agent — so a Shared delegate is pooled warm rather than killed.
    /// Skipping the release would leak the agent Busy forever, since only settlement frees it.</para>
    /// </summary>
    private async Task FailUnreportedTurnAsync(
        IServiceProvider services, IAgentTaskReplyStore db, AgentTask task, Guid sessionId, BoundaryFacts? boundary, CancellationToken ct)
    {
        var now = UtcNow();
        var reason =
            $"The delegate's turn ended with no report at all: the response that ended it never wrote "
            + $"any text within the {_settings.FinalMessageGraceSeconds}s grace, and neither did the "
            + "rest of the turn. This is the shape an API error mid-response leaves (CARD-0046). The "
            + $"work may well be real — read session {sessionId} before re-running this task.";

        task.Status = AgentTaskStatus.Failed;
        task.FailureReason = reason;
        task.CompletedAt = now;
        task.ConcurrencyToken = Guid.NewGuid();
        var failed = NewEvent(task.Id, AgentTaskEventType.Failed, reason, now);
        db.AddEvent(failed);
        await TaskSupervisionNoticeWriter.RecordFailureAsync(db.SupervisionNotices, task, failed, now, ct);

        using var refinements = await SettleRefinementsAsync(services, db, task, boundary, now, ct);
        await PersistDeliverThenReleaseAsync(
            services, db, task, now, reason, ct,
            afterPersist: async token =>
            {
                refinements?.Dispose();
                await RecordFinalMessageMissingAsync(
                    services, db, task, sessionId,
                    $"Task {DelegationReportFormatter.Short(task.Id)} failed with no report: its turn-ending "
                    + $"response wrote no text within the {_settings.FinalMessageGraceSeconds}s grace and the "
                    + "turn produced none either. The delegate may have done the work — the session's "
                    + "transcript is the only record of it.",
                    token);

                _logger.LogWarning(
                    "Task {ShortId} failed: session {SessionId} ended a turn with no text at all within the "
                    + "{Grace}s grace",
                    DelegationReportFormatter.Short(task.Id), sessionId, _settings.FinalMessageGraceSeconds);
            });
    }

    /// <summary>
    /// The marked turn was ended by an API-error stub (CARD-0071 S3 / CARD-0072 S5a-3, spec §D6):
    /// the API killed the turn after Claude Code's own retry was exhausted, and the stub's error
    /// string is not a report. A retryable class leaves the task <see cref="AgentTaskStatus.Working"/>
    /// with a scheduled resume (do not release the delegate, do not tell the parent it failed).
    /// NeedsHuman, Unknown-exhausted, and wall-parked still Fail — visibly dead beats invisibly
    /// "Succeeded".
    ///
    /// <para>Idempotency is the <see cref="ApiErrorRecovery"/> row: SettleDeferredReportsAsync
    /// re-triggers this on every pass while the task stays Working, and without the marker it
    /// would write an event and re-enter forever. The event is written exactly once per stub.</para>
    /// </summary>
    private async Task HandleApiErrorTurnAsync(
        IServiceProvider services, IAgentTaskReplyStore db, AgentTask task, Guid sessionId,
        ApiErrorStubFacts stub, CancellationToken ct)
    {
        var now = UtcNow();
        var classification = ApiErrorClassifier.Classify(stub.ErrorClass, stub.ErrorStatus, stub.ErrorText);
        var errorText = string.IsNullOrWhiteSpace(stub.ErrorText)
            ? "(the stub carried no error text)"
            : stub.ErrorText.Trim();
        if (errorText.Length > 600)
            errorText = errorText[..600] + "…";

        var recovery = services.GetService<ApiErrorRecoveryService>() is { } recoveryService
            ? await recoveryService.EnsureAdoptedAsync(
                sessionId, stub.Sequence, stub.Uuid, stub.ErrorClass, stub.ErrorStatus, stub.ErrorText,
                ct, raiseIncident: false)
            : null;

        // A cyber_policy kill is a new stub and a new recovery row each time, so the per-row
        // Unknown cap never trips. Cap the resumes per task, cumulatively across resumes.
        if (IsCyberPolicyKill(stub.ErrorClass))
        {
            var cap = Math.Max(0, services.GetService<IOptions<SupervisionSettings>>()?.Value
                .ApiErrorRecovery.CyberPolicyResumeCap ?? new ApiErrorRecoverySettings().CyberPolicyResumeCap);
            var priorKills = await CountPriorCyberPolicyKillsAsync(db, task.Id, stub.Sequence, ct);
            if (priorKills >= cap)
            {
                await ResolveRecoveryAsync(db, recovery, ApiErrorRecoveryReasons.CyberPolicyLoop, ct);
                await FailApiErrorTurnAsync(
                    services, db, task, sessionId, stub, classification, recovery, errorText, now, ct,
                    loop: $"{CyberPolicyLoopReason}: this is cyber_policy kill {priorKills + 1} of this task "
                        + $"and only {cap} are resumed; the task is not resumed again. Re-dispatch it on "
                        + "another agent kind (Claude).");
                return;
            }
        }

        // The newest TurnEnd can still be the dead turn while its successor is working.
        // Adoption comes first; every classification then follows the transcript's verdict.
        if (await TranscriptPromptSpan.HasTurnPromptAfterAsync(db.PromptSpans, db.UnitOfWork, sessionId, stub.Sequence, ct))
        {
            var promoted = task.Status == AgentTaskStatus.Dispatched;
            if (promoted)
                task.Status = AgentTaskStatus.Working;
            var prompts = await TranscriptPromptSpan.LoadAsync(db.PromptSpans, db.UnitOfWork, sessionId, dispatchedAt: null, ct);
            var resumed = prompts.TurnPrompts.First(p => p.Sequence > stub.Sequence);
            var recorded = await RecordApiErrorDeferredAsync(
                db, task, stub, classification, $"session resumed at seq {resumed.Sequence}", now, ct);
            await db.SaveAsync(ct);
            if (recorded || promoted)
                await PublishAsync(task, ct);
            _logger.LogDebug("Task {ShortId}: ignoring stale API-error seq {Sequence}; session resumed at seq {Resumed}",
                DelegationReportFormatter.Short(task.Id), stub.Sequence, resumed.Sequence);
            return;
        }

        if (classification == ApiErrorClassification.Wall
            && (string.Equals(stub.ErrorClass, "usage_limit_exceeded", StringComparison.OrdinalIgnoreCase)
                || UsageLimitWallParser.IsQuotaRefusal(stub.ErrorText)))
        {
            var hold = recovery?.AppliedHoldId is Guid holdId
                ? await db.FindHoldUntrackedAsync(holdId, ct)
                : null;
            var reset = recovery?.ResetAtUtc;
            var until = hold?.DisabledUntil;
            var session = await db.FindSessionUntrackedFirstAsync(sessionId, ct);
            var alias = hold?.ModelAlias ?? "model alias unresolved; hold not written";
            var resetText = reset is { } resetAt
                ? $"reset {resetAt:yyyy-MM-ddTHH:mm:ss}Z"
                : hold?.Reason.Contains("reset timezone unavailable", StringComparison.OrdinalIgnoreCase) == true
                    ? "reset timezone unavailable; estimated hold"
                : "reset unavailable or unparseable; estimated hold";
            var holdText = until is { } disabledUntil
                ? $"hold until {disabledUntil:yyyy-MM-ddTHH:mm:ss}Z"
                : "hold unavailable";
            var quotaReason = $"Provider quota exceeded for {session?.AgentKind} {alias}: {resetText}; {holdText}. "
                + $"Session {sessionId} remains owned; choose a provider and explicitly re-dispatch. "
                + $"Diagnostic: {errorText}";
            task.Status = AgentTaskStatus.Blocked;
            task.FailureCode = AgentTaskFailureCode.SubscriptionQuotaExceeded;
            task.FailureReason = quotaReason;
            task.CompletedAt = null;
            task.CapacityWaitId = null;
            task.CapacityWaitRetained = false;
            task.CapacityWaitReason = null;
            task.ConcurrencyToken = Guid.NewGuid();
            if (recovery is not null)
            {
                var tracked = await db.FindRecoveryTrackedAsync(recovery.Id, ct);
                if (tracked is not null)
                {
                    tracked.ResolvedAt = now;
                    tracked.ResolvedReason = ApiErrorRecoveryReasons.QuotaBlocked;
                    tracked.NextAttemptAt = null;
                }
            }
            if (services.GetService<CapacityRecoveryService>() is { } capacity)
                await capacity.SupersedeTaskWaitsOnAsync(db.CapacityRecovery, task.Id, "subscription-quota-blocked", ct);
            db.AddEvent(NewEvent(task.Id, AgentTaskEventType.Blocked, quotaReason, now));
            using (await SettleRefinementsAsync(services, db, task, stub.ExpiredBoundary, now, ct))
                await db.SaveAsync(ct);
            await DeliverToParentAsync(task, quotaReason, ct);
            await PublishAsync(task, ct);
            return;
        }

        // CARD-0090 S5: a chain-chosen task re-walks on a Wall (both subclasses). The hold is
        // already written. Kill goes through StopDelegateAsync via RequeueAsync, never a raw
        // session kill. Required pins and a session-limit with no alternative fall through.
        if (ComplexityRoutingService.IsListGoverned(task)
            && classification == ApiErrorClassification.Wall
            && services.GetService<AgentTaskService>() is { } tasks)
        {
            var fallbackAlias = ModelLevelAliases.For(task.AgentKind, task.ModelLevel);
            var evidenceAt = recovery?.EvidenceAt ?? now;
            var wall = UsageLimitWallParser.Parse(evidenceAt, stub.ErrorText, fallbackAlias);
            var walledAlias = wall?.ModelAlias ?? fallbackAlias;
            var sessionLimitResume = recovery is { ResolvedAt: null, NextAttemptAt: not null };
            var decision = await tasks.RerouteOnWallAsync(
                task, walledAlias, errorText, sessionLimitResume, ct);
            if (decision.Kind is AgentTaskService.WallRerouteKind.Rerouted
                or AgentTaskService.WallRerouteKind.Blocked)
            {
                await ResolveRecoveryAfterChainRerouteAsync(db, recovery, ct);
                return;
            }
        }

        if (recovery is { ResolvedAt: null })
        {
            await DeferApiErrorTurnAsync(services, db, task, sessionId, stub, classification, recovery, errorText, now, ct);
            return;
        }

        if (classification == ApiErrorClassification.Wall
            && recovery?.ResolvedReason is ApiErrorRecoveryReasons.WallModelPaused
                or ApiErrorRecoveryReasons.WallParked
            && recovery.CapacityWaitId is { } waitId)
        {
            var wait = await db.FindCapacityWaitUntrackedAsync(waitId, ct);
            if (wait is not { State: CapacityRecoveryWaitState.Exhausted })
            {
                task.Status = AgentTaskStatus.Working;
                task.CapacityWaitId = waitId;
                task.CapacityWaitRetained = true;
                task.CapacityWaitReason = recovery.ResolvedReason;
                db.AddEvent(NewEvent(
                    task.Id,
                    AgentTaskEventType.CapacityRecovery,
                    $"Waiting for capacity ({recovery.ResolvedReason}); next due {wait?.DueAt:u}.",
                    now));
                await db.SaveAsync(ct);
                return;
            }
        }

        await FailApiErrorTurnAsync(
            services, db, task, sessionId, stub, classification, recovery, errorText, now, ct);
    }

    /// <summary>Stable reason prefix and header value for <see cref="AgentTaskFailureCode.CyberPolicyLoop"/>.</summary>
    internal const string CyberPolicyLoopReason = "cyber_policy_loop";

    private static bool IsCyberPolicyKill(string? errorClass) =>
        string.Equals(errorClass, "cyber_policy", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Earlier cyber_policy kills of this task: one <see cref="AgentTaskEventType.ApiErrorDeferred"/>
    /// event per stub, tagged by <see cref="RecordApiErrorDeferredAsync"/>. Task-scoped events
    /// survive resumes and are never reset by an intermediate turn.
    /// </summary>
    private static Task<int> CountPriorCyberPolicyKillsAsync(
        IAgentTaskReplyStore db, Guid taskId, long stubSequence, CancellationToken ct) =>
        db.CountPriorCyberPolicyKillsAsync(taskId, stubSequence, CyberPolicyEventTag, ct);

    private const string CyberPolicyEventTag = "[cyber_policy]";

    private async Task ResolveRecoveryAsync(
        IAgentTaskReplyStore db, ApiErrorRecovery? recovery, string reason, CancellationToken ct)
    {
        if (recovery is null)
            return;
        var live = await db.FindRecoveryTrackedAsync(recovery.Id, ct);
        if (live is not { ResolvedAt: null })
            return;
        live.ResolvedAt = UtcNow();
        live.ResolvedReason = reason;
        live.NextAttemptAt = null;
        recovery.ResolvedAt = live.ResolvedAt;
        recovery.ResolvedReason = reason;
        recovery.NextAttemptAt = null;
    }

    private async Task FailApiErrorTurnAsync(
        IServiceProvider services, IAgentTaskReplyStore db, AgentTask task, Guid sessionId,
        ApiErrorStubFacts stub, ApiErrorClassification classification, ApiErrorRecovery? recovery,
        string errorText, DateTime now, CancellationToken ct, string? loop = null)
    {
        var terminalReason = recovery?.ResolvedReason;
        var sessionLiveness = await SessionLivenessAsync(db, sessionId, ct);
        var sessionDescription = sessionLiveness switch
        {
            "live-working" => "live and mid-turn",
            "live-idle" => "live and idle",
            _ => "already ended",
        };
        var reason =
            (loop is null ? string.Empty : loop + " ")
            + $"The delegate's turn was killed by an API error ({classification}: "
            + (stub.ErrorClass ?? "no error class")
            + (stub.ErrorStatus is int status ? $", HTTP {status}" : string.Empty)
            + $") — {errorText}"
            + (terminalReason is null
                ? string.Empty
                : $" Recovery ended ({terminalReason}).")
            + " The error text is not a report and no report exists. The work may "
            + $"well be real — read session {sessionId} before re-running this task."
            + $" At settlement that session was {sessionDescription}; a Shared release with pooling enabled"
            + " pools it warm rather than killing it; a Worktree release stops the delegate.";

        task.Status = AgentTaskStatus.Failed;
        task.FailureReason = reason;
        if (loop is not null)
            task.FailureCode = AgentTaskFailureCode.CyberPolicyLoop;
        else if (stub.ErrorStatus == 401)
            task.FailureCode = AgentTaskFailureCode.AuthenticationRequired;
        task.CompletedAt = now;
        task.ConcurrencyToken = Guid.NewGuid();
        var failed = NewEvent(task.Id, AgentTaskEventType.Failed, reason, now);
        db.AddEvent(failed);
        await TaskSupervisionNoticeWriter.RecordFailureAsync(db.SupervisionNotices, task, failed, now, ct);

        using var refinements = await SettleRefinementsAsync(services, db, task, stub.ExpiredBoundary, now, ct);
        await PersistDeliverThenReleaseAsync(
            services, db, task, now, reason, ct,
            afterPersist: async token =>
            {
                refinements?.Dispose();
                // Severity is the CARD-0055/0067 rule: Critical when the agent is channel-bound (a human is
                // waiting on a line this death just went silent on) — and for NeedsHuman, where no retry
                // will ever exist and a human is the ONLY recovery.
                var channelBound = task.AgentId is Guid boundAgentId
                    && await db.AgentHasChannelAsync(boundAgentId, token);
                var severity = channelBound || classification == ApiErrorClassification.NeedsHuman
                    ? AlertSeverity.Critical
                    : AlertSeverity.Warning;

                // A dirty SHARED checkout is the human's exposure to see when deciding about the dead task
                // (spec §D6): auto-salvage is rejected — the operator's own edits live there too — so the
                // incident carries the evidence instead. Best-effort by design.
                var dirt = task.Workspace == WorkspaceMode.Shared
                    ? await TryReadGitStatusShortAsync(task.WorkingDirectory, token)
                    : null;

                await RecordIncidentOnceAsync(
                    services, db, task, sessionId, AgentIncidentKind.ApiErrorTurnDied,
                    $"Delegate task {DelegationReportFormatter.Short(task.Id)} died on an API error ({classification})",
                    $"Task {DelegationReportFormatter.Short(task.Id)} was killed by an API error, not "
                    + $"finished: {classification} ({stub.ErrorClass ?? "no error class"}"
                    + (stub.ErrorStatus is int s ? $", HTTP {s}" : string.Empty)
                    + $"). The task is Failed and the error text was NOT stored as its result: {errorText}"
                    + (string.IsNullOrWhiteSpace(dirt)
                        ? string.Empty
                        : $"\n\nThe shared checkout at {task.WorkingDirectory} has uncommitted changes the "
                          + $"dead task may own (git status --short):\n{dirt}"),
                    token, severity);

                _logger.LogWarning(
                    "Task {ShortId} failed: session {SessionId}'s turn was killed by an API error "
                    + "({Classification}: {Class}/{Status})",
                    DelegationReportFormatter.Short(task.Id), sessionId, classification,
                    stub.ErrorClass, stub.ErrorStatus);
            });
    }

    /// <summary>
    /// A chain reroute (or Blocked-at-wall) killed this session. Cancel a pending SessionLimit
    /// resume so CARD-0022 does not type into a corpse.
    /// </summary>
    private async Task ResolveRecoveryAfterChainRerouteAsync(
        IAgentTaskReplyStore db, ApiErrorRecovery? recovery, CancellationToken ct)
    {
        if (recovery is not { ResolvedAt: null })
            return;

        var live = await db.FindRecoveryTrackedAsync(recovery.Id, ct);
        if (live is not { ResolvedAt: null })
            return;

        live.ResolvedAt = UtcNow();
        live.ResolvedReason = ApiErrorRecoveryReasons.Rerouted;
        live.NextAttemptAt = null;
        await db.SaveAsync(ct);
    }

    /// <summary>
    /// Retryable death: keep the task Working, write the timeline event once, do not release the
    /// delegate (it still owns the session for the resumed turn), do not deliver a failure to the
    /// parent. A second pass on the same stub is a no-op besides the already-recorded incident.
    /// </summary>
    private async Task DeferApiErrorTurnAsync(
        IServiceProvider services, IAgentTaskReplyStore db, AgentTask task, Guid sessionId,
        ApiErrorStubFacts stub, ApiErrorClassification classification, ApiErrorRecovery recovery,
        string errorText, DateTime now, CancellationToken ct)
    {
        if (task.Status == AgentTaskStatus.Dispatched)
            task.Status = AgentTaskStatus.Working;

        var when = recovery.NextAttemptAt is DateTime fire
            ? $"resume scheduled {fire:u}"
            : "resume pending";
        var alreadyDeferred = !await RecordApiErrorDeferredAsync(
            db, task, stub, classification, when, now, ct);

        await db.SaveAsync(ct);
        if (!alreadyDeferred)
            await PublishAsync(task, ct);

        var channelBound = task.AgentId is Guid boundAgentId
            && await db.AgentHasChannelAsync(boundAgentId, ct);
        var severity = channelBound || classification == ApiErrorClassification.NeedsHuman
            ? AlertSeverity.Critical
            : AlertSeverity.Warning;

        var dirt = task.Workspace == WorkspaceMode.Shared
            ? await TryReadGitStatusShortAsync(task.WorkingDirectory, ct)
            : null;

        await RecordIncidentOnceAsync(
            services, db, task, sessionId, AgentIncidentKind.ApiErrorTurnDied,
            $"Delegate task {DelegationReportFormatter.Short(task.Id)} died on an API error ({classification})",
            $"Task {DelegationReportFormatter.Short(task.Id)} was killed by an API error, not "
            + $"finished: {classification} ({stub.ErrorClass ?? "no error class"}"
            + (stub.ErrorStatus is int s ? $", HTTP {s}" : string.Empty)
            + $"). A timed resume is scheduled"
            + (recovery.NextAttemptAt is DateTime at ? $" for {at:u}" : string.Empty)
            + $". The error text was NOT stored as its result: {errorText}"
            + (string.IsNullOrWhiteSpace(dirt)
                ? string.Empty
                : $"\n\nThe shared checkout at {task.WorkingDirectory} has uncommitted changes the "
                  + $"dead task may own (git status --short):\n{dirt}"),
            ct, severity);

        if (!alreadyDeferred)
        {
            _logger.LogWarning(
                "Task {ShortId} deferred: session {SessionId}'s turn was killed by an API error "
                + "({Classification}: {Class}/{Status}); resume at {Next:u}",
                DelegationReportFormatter.Short(task.Id), sessionId, classification,
                stub.ErrorClass, stub.ErrorStatus, recovery.NextAttemptAt);
        }
    }

    private static async Task<bool> RecordApiErrorDeferredAsync(
        IAgentTaskReplyStore db, AgentTask task, ApiErrorStubFacts stub, ApiErrorClassification classification,
        string detail, DateTime now, CancellationToken ct)
    {
        // Include the parentheses: seq 3 must not match seq 30 or the resumed prompt's seq.
        var seqNeedle = $"(seq {stub.Sequence})";
        if (await db.HasApiErrorDeferredSequenceAsync(task.Id, seqNeedle, ct))
            return false;
        db.AddEvent(NewEvent(task.Id, AgentTaskEventType.ApiErrorDeferred,
            $"turn killed by {classification}"
            + (IsCyberPolicyKill(stub.ErrorClass) ? $" {CyberPolicyEventTag}" : string.Empty)
            + $" — {detail} {seqNeedle}", now));
        return true;
    }

    /// <summary>
    /// <c>git status --short</c> of a directory, or null when it cannot be read (not a repo, no
    /// git, timeout). Diagnostics only — a failure here must never affect settlement.
    /// </summary>
    private async Task<string?> TryReadGitStatusShortAsync(string workingDirectory, CancellationToken ct)
    {
        try
        {
            using var process = new System.Diagnostics.Process();
            process.StartInfo = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "git",
                ArgumentList = { "status", "--short" },
                WorkingDirectory = workingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            ServerGitProcess.DisableAutoMaintenance(process.StartInfo);
            if (!process.Start())
                return null;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var output = await process.StandardOutput.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            if (process.ExitCode != 0)
                return null;

            var trimmed = output.TrimEnd();
            if (trimmed.Length == 0)
                return null;
            return trimmed.Length <= 2000 ? trimmed : trimmed[..2000] + "\n…(truncated)";
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Could not read git status of {Dir} for the API-error incident", workingDirectory);
            return null;
        }
    }

    /// <summary>
    /// What the caller reads ABOVE the report, in the note delivered to its terminal. The report is
    /// forwarded either way — it is real text and it may well be useful — but a caller that acts on
    /// preamble as though it were a verdict is exactly what CARD-0046 cost six times over.
    /// </summary>
    private static string FinalMessageMissingWarning(int reportChars, int graceSeconds) =>
        $"WARNING: this may be PREAMBLE, not the verdict. The delegate's turn-ending response never "
        + $"wrote any text within {graceSeconds}s, so what follows is the {reportChars:N0} characters "
        + "it produced earlier in the same turn. Check the session transcript before acting on it.";

    private static string FinalMessageMissingDetail(int reportChars, int graceSeconds) =>
        $"The response that ended the turn never wrote its own text within {graceSeconds}s. This "
        + $"report is the {reportChars:N0} characters the turn produced BEFORE it — most likely "
        + "mid-turn narration, not the delegate's verdict.";

    /// <summary>
    /// What the caller reads above a report whose turn handed work to background subagents that
    /// never came back (CARD-0046 slice 4). "Four review agents are running in parallel" reads
    /// exactly like a finished report unless something says otherwise.
    /// </summary>
    private static string SubagentsNeverReportedDetail(int unanswered, int graceMinutes) =>
        $"WARNING: {unanswered} background subagent(s) this delegate launched never reported within "
        + $"{graceMinutes} minutes, so what follows may be its ANNOUNCEMENT of that work rather than "
        + "the outcome. Check the session transcript before acting on it.";

    /// <summary>
    /// The incident behind CARD-0046 slice 3, ONCE per session for the same reason
    /// <see cref="RecordUncorrelatedReportAsync"/> is: a delegate in this state keeps ending turns,
    /// and the same finding on every one of them buries the first.
    /// </summary>
    private Task RecordFinalMessageMissingAsync(
        IServiceProvider services, IAgentTaskReplyStore db, AgentTask task, Guid sessionId, string message,
        CancellationToken ct) =>
        RecordIncidentOnceAsync(
            services, db, task, sessionId, AgentIncidentKind.DelegateFinalMessageMissing,
            $"Delegate task {DelegationReportFormatter.Short(task.Id)} settled without its final message",
            message, ct);

    /// <summary>
    /// One incident + alert per (session, kind), Warning unless overridden — the shared body behind
    /// <see cref="RecordFinalMessageMissingAsync"/>, slice 4's abandoned-subagent incident and the
    /// API-error death (whose severity varies with channel-binding and error class). The dedup is
    /// what keeps a delegate that keeps ending turns from burying its own first finding.
    /// </summary>
    private async Task RecordIncidentOnceAsync(
        IServiceProvider services, IAgentTaskReplyStore db, AgentTask task, Guid sessionId,
        AgentIncidentKind kind, string title, string message, CancellationToken ct,
        AlertSeverity severity = AlertSeverity.Warning)
    {
        if (task.AgentId is not Guid agentId)
            return;

        try
        {
            var already = await db.IncidentKindExistsAsync(sessionId, kind, ct);
            if (already)
                return;

            db.AddIncident(new AgentIncident
            {
                Id = Guid.NewGuid(),
                AgentId = agentId,
                SessionId = sessionId,
                Kind = kind,
                Severity = severity,
                Message = message,
                CreatedAt = UtcNow(),
            });
            await db.SaveAsync(ct);

            if (services.GetService<IAlertService>() is { } alerts)
            {
                await alerts.RaiseAsync(
                    new AlertRaise(
                        severity,
                        Source: "delegation",
                        Title: title,
                        Detail: message,
                        DedupKey: $"delegation:{kind}:{task.Id}",
                        AgentId: agentId,
                        SessionId: sessionId),
                    ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Observability must never be able to break settlement.
            _logger.LogError(
                ex, "Could not record a {Kind} incident for task {ShortId}",
                kind, DelegationReportFormatter.Short(task.Id));
        }
    }

    internal static bool HasStoppedMirror(AgentTask task) =>
        RemoteWorkspaceService.IsEligible(task) && !string.IsNullOrWhiteSpace(task.RemoteWorktreePath);

    private static readonly TimeSpan StoppedMirrorBudget = TimeSpan.FromSeconds(15);

    internal static async Task<string?> InspectStoppedMirrorAsync(
        AgentTask task, ISessionRunnerDirectory? runners, TimeProvider clock)
    {
        PhoneHomeWorkspacePublishResponse? mirror = null;
        var baseline = TaskProgressJson.TryReadBaseline(task.ProgressBaselineJson)?.Primary?.LocalSha ?? task.WorktreeBaseSha;
        if (runners is not null && baseline is not null)
        {
            using var budget = new CancellationTokenSource(StoppedMirrorBudget, clock);
            try
            {
                mirror = await new PhoneHomeRunnerMirrorPublisher(runners).InspectAsync(task, baseline, budget.Token);
            }
            catch (Exception)
            {
                // Inspection is best effort. Never put a transport error in the caller's note.
            }
        }
        return MirrorWarning(task, mirror?.Tip, mirror?.Relation, mirror?.Dirty, mirror?.Refusal, mirror?.UnpublishedCommits);
    }

    private static string? MirrorWarning(AgentTask task, string? tip, string? relation, bool? dirty,
        string? inspection, string[]? commits, bool pushed = false)
    {
        var issues = new List<string>();
        if (dirty == true) issues.Add("dirty files");
        if (inspection == "not_on_branch") issues.Add("detached HEAD or on another branch");
        if (inspection == "sequencer_active") issues.Add("stopped rebase or another Git operation in progress");
        if (relation is "behind" or "diverged") issues.Add(relation);
        // Equal and successfully pushed tips are already accounted for by the exact ref.
        if (commits is null && !pushed && relation is not (null or "equal"))
            issues.Add("commits could not be checked");
        else if (tip is null || inspection is "inspection_unavailable" or RemoteSettlementSyncReasons.MirrorUnavailable)
            issues.Add("could not be inspected for unpublished commits");

        var location = $"Runner mirror {task.RemoteWorktreePath} on '{task.RunnerId}'";
        if (issues.Count > 0) location += $" — {string.Join(", ", issues)}";
        if (commits is { Length: > 0 })
            return $"{location}\n{commits.Length} commits not pushed: {string.Join("\n", commits)}";
        return issues.Count == 0 ? null : location + ".";
    }

    /// <summary>CARD-0657 D-1. The one preparation a settlement makes, shared by every reader after it.</summary>
    private sealed class RemotePreparation
    {
        public RemoteSettlementSyncResult? Result { get; set; }

        /// <summary>CARD-2619 D-4: set only where the server itself fails an unpublished land child.</summary>
        public bool UnpublishedLandChild { get; set; }
    }

    /// <summary>
    /// CARD-0657 D-1/D-6. Prepare an eligible runner-bound task's canonical desktop checkout
    /// before any Git-dependent completion decision. Null for every task outside that flow.
    /// </summary>
    private static async Task<RemoteSettlementSyncResult?> PrepareRemoteAsync(
        IServiceProvider services, AgentTask task, CancellationToken ct, IReadOnlyCollection<string>? reportedTips = null,
        bool reviewEvidenceRepair = false)
    {
        if (!RemoteWorkspaceService.IsEligible(task))
            return null;
        IRemoteSettlementSync? sync;
        try
        {
            sync = services.GetService<IRemoteSettlementSync>();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            sync = null;
        }
        var prepared = await TaskCompletionProgressService.PrepareAsync(sync, task, ct, reportedTips, reviewEvidenceRepair);
        if (prepared is null)
            return null;
        // CARD-1082 D-2. One state for progress, the block, the evidence JSON and the debt row.
        // Missing settings fail closed: the raw result keeps today's Blocked settlement.
        DelegationSettings? settings;
        try
        {
            settings = services.GetService<IOptions<DelegationSettings>>()?.Value;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            settings = null;
        }
        return settings is null ? prepared : SettlementSyncDebtPolicy.Classify(task, prepared, settings);
    }

    /// <summary>
    /// CARD-0657 R4. Retryable sync admission leaves the task open so the next settlement sweep
    /// re-hands the report from the transcript. Sync debt requires a known source tip.
    /// </summary>
    private bool StillWaitingForSync(AgentTask task, RemoteSettlementSyncResult? prepared)
    {
        if (!SettlementSyncDebtPolicy.IsWaiting(prepared))
            return false;
        _logger.LogInformation(
            "Task {ShortId}: runner sync deferred ({Reason}) until the next settlement sweep",
            DelegationReportFormatter.Short(task.Id), prepared!.Reason);
        return true;
    }

    // A progress probe replaces the Git observation, but a reply reopens the same attempt.
    private static void RecordProgress(AgentTask task, CompletionProgressEvidence evidence)
    {
        var missed = TaskProgressJson.UndeliveredRefinements(task.CompletionProgressEvidenceJson, task.Attempt);
        if (missed is not null)
            evidence = evidence with { Refinements = new(task.Attempt, missed) };
        task.CompletionProgressEvidenceJson = TaskProgressJson.SerializeEvidence(evidence);
    }

    /// <summary>
    /// CARD-0657 D-4. Persist the prepared sync facts (and the progress read against them) for a
    /// runner task whose status the Code no-progress rule does not decide. Never changes status.
    /// </summary>
    private async Task RecordRemoteEvidenceAsync(
        IServiceProvider services, AgentTask task, string body, RemoteSettlementSyncResult? prepared,
        CancellationToken ct)
    {
        if (prepared is null || prepared.State == RemoteSettlementSyncState.NotApplicable)
            return;
        var fallback = new CompletionProgressEvidence(1, CompletionProgressAssessment.Indeterminate,
            prepared.Reason ?? "primary_status_unavailable", RemoteSync: RemoteSyncEvidence.From(task.Attempt, prepared));
        try
        {
            var completion = services.GetService<TaskCompletionProgressService>();
            var evidence = completion is null
                ? fallback
                : (await completion.EvaluateAsync(task, body, prepared, ct)).Evidence;
            RecordProgress(task, evidence);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Runner progress evidence unavailable for task {ShortId}",
                DelegationReportFormatter.Short(task.Id));
            RecordProgress(task, fallback);
        }
    }

    /// <summary>
    /// CARD-0657 D-5. Why a would-be Succeeded runner task must instead block: its canonical
    /// checkout was not confirmed at a pushed commit, a non-Code task's branch is missing, or the
    /// Code progress read against the prepared commit is itself uncertain. Null when it may succeed.
    /// </summary>
    private static string? RemoteSyncBlockReason(AgentTask task, RemoteSettlementSyncResult? prepared) =>
        SettlementSyncDebtPolicy.BlockReason(
            task, prepared, TaskProgressJson.TryReadEvidence(task.CompletionProgressEvidenceJson));

    /// <summary>
    /// CARD-0657 D-5, bind-refusal recovery. Null when the prepared sync confirmed the desktop at a
    /// tip the recovered evidence names (the sync itself fetched only the task's own branch and
    /// refused a tip that does not descend from the dispatch base) AND that commit passes the same
    /// progress policy a correlated report gets. Otherwise the reason the task must stay Blocked;
    /// without a report it never becomes a no-progress accusation.
    /// </summary>
    private async Task<string?> RunnerRecoveryBlockReasonAsync(
        IServiceProvider services, AgentTask task, string body, IReadOnlyList<string> named,
        RemoteSettlementSyncResult? prepared, CancellationToken ct)
    {
        if (prepared is not { Confirmed: true, DesktopAfterSha: { } sha }
            || !named.Any(n => RemoteWorkspaceService.NamesCommit(n, sha)))
        {
            await RecordRemoteEvidenceAsync(services, task, body, prepared, ct);
            return prepared?.Reason ?? RemoteSettlementSyncReasons.InspectionUnavailable;
        }

        if (await TryClassifyCompletedWithoutProgressAsync(services, task, body, prepared, ct) is { } noProgress)
        {
            task.FailureCode = null;
            return TaskProgressJson.TryReadEvidence(task.CompletionProgressEvidenceJson)?.Reason
                ?? noProgress.FailureReason ?? RemoteSettlementSyncReasons.NoPushedProgress;
        }
        return RemoteSyncBlockReason(task, prepared);
    }

    /// <summary>
    /// Land a succeeded Worktree task's branch on its target. On conflict the task flips to
    /// Blocked and a Merge-role delegate is spawned with the conflict list — never an automatic
    /// resolution. Returns the one-phrase outcome for the completion note's header.
    /// </summary>
    private async Task<string?> MergeBackAsync(
        IServiceProvider services, IAgentTaskReplyStore db, AgentTask task, DateTime now, CancellationToken ct,
        RemoteSettlementSyncResult? prepared = null, bool cleanupOnly = false)
    {
        if (task.Role == AgentTaskRole.Mutation || task.SourceLandingOperationId is not null)
            return "verification snapshot retained";
        // CARD-2448 Review r1 D-1: both settlement callers (ordinary and bind-refusal recovery) come through here.
        // A land child's branch is unreviewed: it never rebases onto or advances the local target.
        if (AgentTaskService.IsLandResolverChild(task))
            cleanupOnly = true;
        // CARD-2140 Review 90496e19 N-1: a direct slot task has no registered checkout to merge back; land publishes its branch.
        if (WindowsSlotCheckout.IsDirectSlot(task))
            return $"branch {task.WorktreeBranch} left for review";

        // CARD-0657 D-7 (was CARD-0604 D-15's late sync). A runner task's checkout is prepared
        // BEFORE attribution; merge-back only ever reads a checkout confirmed at the pushed commit,
        // and never synchronizes one itself. Anything unprepared stays on its branch for Land.
        if (RemoteWorkspaceService.IsEligible(task) && prepared?.Confirmed != true)
            return $"branch {task.WorktreeBranch} left for review";

        DelegationWorktreeService.MergeOutcome outcome;
        try
        {
            var worktrees = services.GetRequiredService<DelegationWorktreeService>();
            outcome = cleanupOnly
                ? await worktrees.TryCleanupNoChangeAsync(task, ct)
                : await worktrees.TryMergeBackAsync(task, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            outcome = new DelegationWorktreeService.MergeOutcome(
                DelegationWorktreeService.MergeResult.Failed, [], ex.Message);
        }

        switch (outcome.Result)
        {
            case DelegationWorktreeService.MergeResult.Merged:
                db.AddEvent(NewEvent(task.Id, AgentTaskEventType.Merged, $"Merged: {outcome.Detail}", now));
                return $"merged → {task.MergeTargetRef}";

            case DelegationWorktreeService.MergeResult.NothingToMerge:
                db.AddEvent(NewEvent(
                    task.Id, AgentTaskEventType.Merged, outcome.Detail ?? "No changes beyond the target; cleanup state unknown.", now));
                return "no changes";

            case DelegationWorktreeService.MergeResult.LeftForHuman:
                db.AddEvent(NewEvent(task.Id, AgentTaskEventType.Completed, outcome.Detail!, now));
                return $"branch {task.WorktreeBranch} left for review";

            case DelegationWorktreeService.MergeResult.AlreadyCleanedUp:
                db.AddEvent(NewEvent(
                    task.Id, AgentTaskEventType.Merged,
                    outcome.Detail ?? "worktree already cleaned up by the task", now));
                return "worktree already cleaned up by the task";

            case DelegationWorktreeService.MergeResult.Conflicted:
                // The report said "done", but done work that cannot land is not done — Blocked
                // until the Merge delegate integrates it.
                task.Status = AgentTaskStatus.Blocked;
                task.FailureReason =
                    $"Rebase onto {task.MergeTargetRef} conflicted in {outcome.ConflictFiles.Count} file(s).";
                // CARD-1706: the CARD-1637 D-1 summary, not every name; the Merge task's goal keeps the full list.
                var conflictSummary = AgentTaskLandingProtocol.ConflictFileSummary(outcome.ConflictFiles);
                db.AddEvent(NewEvent(
                    task.Id, AgentTaskEventType.Conflicted, $"Conflicts: {conflictSummary}", now));

                var merge = await services.GetRequiredService<AgentTaskService>()
                    .CreateMergeTaskAsync(task, outcome.ConflictFiles, ct);
                return merge is null
                    ? $"MERGE CONFLICT in {conflictSummary} — run at task cap, resolve by hand"
                    : $"merge conflict → task {DelegationReportFormatter.Short(merge.Id)} is resolving it";

            default:
                db.AddEvent(NewEvent(
                    task.Id, AgentTaskEventType.Failed, $"Merge-back failed: {outcome.Detail}", now));
                return $"NOT merged ({outcome.Detail}) — branch {task.WorktreeBranch} kept";
        }
    }

    /// <summary>
    /// A Merge delegate finishing means its conflicted parent's work has finally landed — flip that
    /// parent from Blocked to Succeeded and release its session, or the row (and its delegate)
    /// dangle forever on a conflict that no longer exists.
    /// <para>CARD-2720: this only stages the owner. The settlement's save supersedes the request under the owner's
    /// row lock (<see cref="SupersedeOwnerRequestAsync"/>); the owner's release and publish follow that save.</para>
    /// </summary>
    private async Task<ResolvedOwner?> ResolveConflictedParentAsync(
        IServiceProvider services, IAgentTaskReplyStore db, AgentTask merge, DateTime now, CancellationToken ct)
    {
        if (merge.ParentTaskId is not Guid parentId)
            return null;

        var conflicted = await db.FindBlockedWorktreeTaskTrackedAsync(parentId, ct);
        if (conflicted is null)
            return null;

        // A merge helper cannot turn an explicitly reviewed recovery into an ordinary
        // Succeeded landing. Its reviewed source and approval must be requested again.
        if (conflicted.CurrentLandRequestId is Guid currentId
            && await db.LandRequestRecoversAsync(currentId, ct))
            return null;

        // CARD-2448 D-4/D-5: a pending NeedsResolution request is superseded only when the fetched destination
        // contains the reviewed SHA as a Preserved publication. Otherwise the owner stays Blocked and says why.
        // CARD-2720: read untracked; the land monitor restamps the row every few seconds of this git read.
        AgentTaskLandRequest? request = null;
        MergeHelperContainment.Result? containment = null;
        if (conflicted.CurrentLandRequestId is Guid requestId
            && await db.ReadLandRequestAsync(requestId, ct) is { IsPending: true, State: LandRequestState.NeedsResolution } open)
        {
            request = open;
            containment = await MergeHelperContainment.ReadAsync(services.GetService<ILandingGit>(),
                services.GetService<IRepositoryMutationLease>(), conflicted, open, ct);
            if (containment.Verdict != MergeHelperContainment.Verdict.Supersede)
            {
                RecordHelperNotPublished(db, conflicted, open, merge, containment, now);
                return null;
            }
        }

        conflicted.Status = AgentTaskStatus.Succeeded;
        conflicted.FailureReason = null;
        conflicted.LandRequestedAt = null;
        conflicted.LandVerifyFilter = null;
        conflicted.LandStartedAt = null;
        conflicted.ConcurrencyToken = Guid.NewGuid();
        var resolved = $"Conflict resolved by merge task {DelegationReportFormatter.Short(merge.Id)}.";
        var mergedEvent = NewEvent(
            conflicted.Id, AgentTaskEventType.Merged,
            containment is null ? resolved
                : $"{resolved} {containment.Target} {containment.TargetTip} contains reviewed {request!.ExpectedSourceSha} "
                    + $"(published as {containment.Pushed}).", now);
        if (request is not null)
        {
            mergedEvent.LandRequestId = request.Id;
            mergedEvent.IsLandTerminal = true;
        }
        db.AddEvent(mergedEvent);
        await StageOutcomeService.AttachMergeResolutionAsync(db.StageOutcomes, merge, ct);
        return new ResolvedOwner(conflicted, request?.Id, request?.Attempt ?? 0, mergedEvent);
    }

    /// <summary>CARD-2720: the owner a finished Merge helper resolved, and the request attempt its containment read.</summary>
    private sealed record ResolvedOwner(AgentTask Owner, Guid? RequestId, int Attempt, AgentTaskEvent Merged);

    /// <summary>
    /// CARD-2720: inside the settlement's save transaction, take the owner-task row lock the land monitor takes,
    /// load the request afresh and recheck it is the same pending NeedsResolution attempt, then supersede it. Any other
    /// state is a real writer: return the reason, and the settlement gives way for a later pass.
    /// </summary>
    private async Task<Exception?> SupersedeOwnerRequestAsync(IAgentTaskReplyStore db, ResolvedOwner resolved,
        CancellationToken ct)
    {
        if (resolved.RequestId is not Guid requestId)
            return null;
        await db.RowLocks.LockAsync<AgentTask>(resolved.Owner.Id, ct);
        // The first tracked load of the request in this settlement, so it reads the row as it stands under the lock.
        var request = await db.FindLandRequestTrackedAsync(requestId, ct);
        if (request is not { IsPending: true, State: LandRequestState.NeedsResolution }
            || request.Attempt != resolved.Attempt)
            return new InvalidOperationException(
                $"Land request {requestId:N} changed before the merge supersession saved "
                + $"({request?.State.ToString() ?? "missing"}, attempt {request?.Attempt}, last writer "
                + $"{request?.LastWriterOperation}); the settlement gives way.");
        request.State = LandRequestState.Superseded;
        request.IsPending = false;
        request.TerminalEventId = resolved.Merged.Id;
        LandRequestWriteProvenance.Stamp(request, "merge-supersession", _timeProvider);
        return null;
    }

    /// <summary>
    /// CARD-2448 D-4: the helper succeeded and the request stays open. An unconfirmed check writes one Warning;
    /// an uncontained destination writes one Warning and one Conflicted event with its land notification.
    /// </summary>
    private static void RecordHelperNotPublished(IAgentTaskReplyStore db, AgentTask owner, AgentTaskLandRequest request,
        AgentTask helper, MergeHelperContainment.Result containment, DateTime now)
    {
        var detail = ColumnText.Cut(MergeHelperContainment.Describe(containment, helper, owner, request), 3600);
        db.AddEvent(NewEvent(owner.Id, AgentTaskEventType.Warning, detail, now));
        if (containment.Verdict == MergeHelperContainment.Verdict.Unconfirmed)
            return;
        var conflict = NewEvent(owner.Id, AgentTaskEventType.Conflicted, detail, now);
        conflict.LandRequestId = request.Id;
        db.AddEvent(conflict);
        db.MergeHelpers.AddLandNotification(LandNotificationPayload.Create(request, conflict, LandNotificationKind.Conflict));
    }

    /// <summary>
    /// CARD-0319: persist the task row, notify the parent, THEN release the agent. A later
    /// concurrency exception on an unrelated row (the agent the pool sweeper already deleted)
    /// must not skip delivery — the task being correctly Succeeded is the delivery trigger,
    /// not a successful save of the retire.
    /// </summary>
    private async Task PersistDeliverThenReleaseAsync(
        IServiceProvider services,
        IAgentTaskReplyStore db,
        AgentTask task,
        DateTime now,
        string report,
        CancellationToken ct,
        bool release = true,
        bool killSession = true,
        string? workspaceNote = null,
        string? warning = null,
        string? drift = null,
        string? git = null,
        bool commitOutcome = false,
        Func<CancellationToken, Task>? afterPersist = null,
        AgentTaskLandNotification? completion = null,
        ReviewSettlementRepair? reviewRepair = null,
        RetainedQuestionBlock? questionBlock = null,
        ResolvedOwner? resolvedOwner = null,
        bool inspectStoppedMirror = false)
    {
        // Reuse the durable outbox (also used by dispatch warnings). The original report and
        // source event commit with settlement and any spawned child, before queue insertion.
        // CARD-0544 D-9: one producer per settlement event. A profile-v1 obligation already added
        // to this tracker (TaskCompletionNotification.Applies) supersedes this legacy mint.
        var durableCompletion = completion is null
            && task.SourceLandingOperationId is null
            && (task.Status == AgentTaskStatus.Blocked
                    && services.GetService<IOptions<BlockedTaskParkingOptions>>()?.Value.Enabled == true
                || task.Workspace == WorkspaceMode.Shared
                    && (commitOutcome || task.Role == AgentTaskRole.Commit || git is not null
                && (git.StartsWith("committed:", StringComparison.Ordinal)
                    || git.StartsWith("commit refused:", StringComparison.Ordinal)
                    || git.Contains("commit task", StringComparison.Ordinal))))
            && task.ReplyTo == AgentTaskReplyTo.Session && task.ParentSessionId is not null;
        var notification = completion;
        if (durableCompletion)
        {
            var note = await BuildParentNoteAsync(task, report, ct, workspaceNote, warning, drift, git,
                questionBlock: questionBlock);
            var source = db.AddedTerminalEvent(task.Id);
            notification = new AgentTaskLandNotification
            {
                Id = Guid.NewGuid(), TaskId = task.Id, SourceEventId = source.Id,
                Kind = LandNotificationKind.TaskCompletion, ReplyTo = task.ReplyTo,
                ParentSessionId = task.ParentSessionId, Body = note.Body,
                ContentDigest = DelegationNoteDigest.Compute(report), CreatedAt = now, NextAttemptAt = now,
                State = LandNotificationState.Queued,
            };
            db.AddNotification(notification);
        }
        // Reserve the first rendering for the inspection. If this process dies the scanner
        // can still deliver the committed report after one budget plus a save margin.
        if (inspectStoppedMirror && notification is not null)
            notification.NextAttemptAt = UtcNow() + StoppedMirrorBudget * 2;
        Exception? conflict = null;
        using (var observation = new RuntimePhase(_logger, _timeProvider, task.AgentSessionId ?? Guid.Empty,
            "settlement.save", task.Id))
        {
            var boundary = services.GetService<LandDeliveryBoundary>();
            if (task.Role == AgentTaskRole.Review || resolvedOwner?.RequestId is not null)
            {
                // Keep the Review verdict, evidence and completion obligation in one transaction.
                // CARD-2720: a land child's owner supersession commits in the same transaction as its settlement.
                // The second boundary observes saved but still uncommitted rows on this connection.
                // A concurrency conflict leaves the transaction uncommitted so dispose rolls it back.
                await using var transaction = await db.BeginAsync(ct);
                if (reviewRepair is not null && !await ReviewRepairStillCurrentAsync(db, task.Id, reviewRepair, ct))
                {
                    // Another settlement/override owns the current history. Do not flush this
                    // stale tracker or mint a second completion obligation.
                    _logger.LogInformation("Review {TaskId}: prepared continuation became stale", task.Id);
                    return;
                }
                if (boundary is not null)
                    await boundary.ReachedAsync("settlement-before-save", task.Id, task.Id, ct);
                if (resolvedOwner is not null)
                    conflict = await SupersedeOwnerRequestAsync(db, resolvedOwner, ct);
                conflict ??= await db.SaveCatchingConcurrencyAsync(ct);
                if (conflict is null)
                {
                    if (boundary is not null)
                        await boundary.ReachedAsync("settlement-before-commit", task.Id, task.Id, ct);
                    await transaction.CommitAsync(ct);
                }
            }
            else
            {
                if (boundary is not null)
                    await boundary.ReachedAsync("settlement-before-save", task.Id, task.Id, ct);
                conflict = await db.SaveCatchingConcurrencyAsync(ct);
            }
            if (conflict is null)
                observation.Completed();
        }
        // CARD-2720: the owner is released and published only after this settlement saved its supersession.
        var ownerSaved = conflict is null ? resolvedOwner?.Owner : null;
        if (conflict is not null)
        {
            if (!await TaskAlreadyPersistedAsync(task, ct, completion))
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(conflict).Throw();
            _logger.LogWarning(
                conflict,
                "Settlement of task {ShortId} raced on a later row; the task is already {Status} (CARD-0319)",
                DelegationReportFormatter.Short(task.Id), task.Status);
        }

        if (inspectStoppedMirror) ct = CancellationToken.None;
        try
        {
            // CARD-0664 D-2/D-3: the settlement is committed; give back the task's Launch rows.
            if (task.Status == AgentTaskStatus.Failed)
                services.GetRequiredService<SessionMessageQueueService>().SupervisionChanged(task.Id);
            // Best-effort, and never on Blocked (the owner is still live).
            if (task.Status is AgentTaskStatus.Succeeded or AgentTaskStatus.Failed or AgentTaskStatus.Canceled
                && services.GetService<WorkspaceUseAdmission>() is { } workspaceUse)
                await workspaceUse.ReleaseTaskConsumersAsync(task.Id, CancellationToken.None);

            if (services.GetService<LandDeliveryBoundary>() is { } saved)
                await saved.ReachedAsync("settlement-saved", task.Id, task.Id, ct);
            if (afterPersist is not null)
                await afterPersist(ct);

            if (inspectStoppedMirror && conflict is null)
            {
                var extra = await InspectStoppedMirrorAsync(task, services.GetService<ISessionRunnerDirectory>(), _timeProvider);
                if (extra is not null)
                {
                    db.AddEvent(NewEvent(task.Id, AgentTaskEventType.Warning, extra, UtcNow()));
                    warning = warning is null ? extra : $"{warning}\n\n{extra}";
                    if (notification is not null)
                    {
                        // Keep the snapshot, digest and source event fixed. Only enrich the
                        // outgoing rendering, after the header every rendering must retain.
                        var header = TaskCompletionNotification.TryReadSnapshot(notification.CompletionSnapshotJson)?.NoteHeader;
                        notification.Body = notification.Body.Insert(header?.Length ?? notification.Body.Length, "\n\n" + extra);
                    }
                }
                if (notification is not null) notification.NextAttemptAt = UtcNow();
                if (extra is not null || notification is not null) await db.SaveAsync(ct);
            }
            if (completion is not null)
                await DeliverCompletionObligationAsync(completion, ct);
            else if (durableCompletion)
            {
                await using var deliveryScope = _scopeFactory.CreateAsyncScope();
                var store = deliveryScope.ServiceProvider.GetRequiredService<IAgentTaskReplyStore>();
                var notificationId = await store.LatestCompletionNotificationIdAsync(
                    task.Id, DelegationNoteDigest.Compute(report), notification?.Id, ct);
                await deliveryScope.ServiceProvider.GetRequiredService<AgentTaskLandNotificationService>()
                    .ReconcileAsync(notificationId, ct);
            }
            else
                await DeliverToParentAsync(task, report, ct, workspaceNote, warning, drift, git, questionBlock);
            await PublishAsync(task, ct);
        }
        finally
        {
            services.GetService<SessionMessageQueueService>()?.CompletionSettled(task);
        }

        if (ownerSaved is not null)
        {
            try
            {
                await ReleaseDelegateAsync(services, db, ownerSaved, now, ct);
                await db.SaveAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Could not persist the delegate release of resolved owner {OwnerId} after task {ShortId} "
                    + "settled (CARD-0319)", DelegationReportFormatter.Short(ownerSaved.Id), DelegationReportFormatter.Short(task.Id));
            }
            await PublishAsync(ownerSaved, ct);
        }

        if (!release)
            return;

        try
        {
            await ReleaseDelegateAsync(services, db, task, now, ct, killSession);
            await db.SaveAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                ex,
                "Could not persist delegate release for task {ShortId} after the parent note was delivered (CARD-0319)",
                DelegationReportFormatter.Short(task.Id));
        }
    }

    /// <summary>
    /// Fresh-context read: true when the store already has this task in the status we just
    /// assigned, with a CompletedAt. Used to keep delivering after an unrelated row (the
    /// agent) caused the settlement SaveChanges to throw.
    /// </summary>
    private async Task<bool> TaskAlreadyPersistedAsync(AgentTask task, CancellationToken ct,
        AgentTaskLandNotification? completion = null)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<IAgentTaskReplyStore>();
            var stored = await store.ReadPersistedTaskAsync(task.Id, ct);
            if (stored is null || stored.Status != task.Status || stored.CompletedAt is null
                || stored.Attempt != task.Attempt || stored.AgentSessionId != task.AgentSessionId)
                return false;
            // CARD-0544 D-9: status alone is not this settlement. Continue delivery only when the
            // exact committed settlement event owns the exact committed obligation.
            return completion is null || await store.CompletionNotificationExistsAsync(
                completion.Id, completion.SourceEventId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                ex,
                "Could not re-read task {ShortId} after a settlement concurrency exception",
                DelegationReportFormatter.Short(task.Id));
            return false;
        }
    }

    /// <summary>
    /// What happens to the delegate when its task settles: a Shared pool delegate with a live
    /// session goes WARM — reserved for its own run for a window, then open to any work in its
    /// directory, until the pool janitor retires it. Everything else pool-spawned (worktree
    /// delegates, dead sessions) retires now. A user's standing agent is never touched.
    ///
    /// <para>Also runs when a task FAILS, unreported (CARD-0046 slice 3) or on a reported failed verdict
    /// (CARD-0691 D-2). The judgement is about the
    /// agent, not the verdict: one response died, the session did not, so a live Shared delegate is
    /// as reusable as after any success — and skipping the release would leak it Busy forever,
    /// because settlement is the only thing that frees a delegate.</para>
    ///
    /// <para>CARD-0221: a CARD-0085 recovery (<paramref name="killSession"/> false) used to
    /// <c>return</c> leaving the Worktree row <c>Running</c> with no owner. That is a zombie by
    /// construction. The arm now marks the row Idle for the janitor without making it claimable
    /// (no reservation; reuse skips worktree-shaped directories) and without killing now.</para>
    ///
    /// <para>CARD-0691 D-3: the kill arm removes the row only once the session is verified terminal
    /// (<see cref="PoolDelegateRelease"/>). A kill that threw or did not take keeps the row Idle for
    /// the janitor and records one <see cref="AgentIncidentKind.DelegateReleaseUnresolved"/>. This
    /// path is the fast one; the dispatcher's pool-release sweep enforces the same rule for any
    /// terminal writer that never calls it.</para>
    /// </summary>
    private async Task ReleaseDelegateAsync(
        IServiceProvider services, IAgentTaskReplyStore db, AgentTask task, DateTime now, CancellationToken ct,
        bool killSession = true)
    {
        if (task.Status == AgentTaskStatus.Blocked)
        {
            await using var parkScope = _scopeFactory.CreateAsyncScope();
            var parking = parkScope.ServiceProvider.GetService<TerminalRunnerSeatReleaseService>();
            if (parking is not null) await parking.TryHandleTaskAsync(task.Id, ct);
            return;
        }
        if (task.AgentId is not Guid agentId)
            return;

        var agent = await db.FindAgentTrackedAsync(agentId, ct);
        if (agent is null || !PoolDelegateRelease.CanRelease(agent))
            return;

        var sessionAlive = task.AgentSessionId is Guid sid
            && await db.SessionIsStartingOrRunningAsync(sid, ct);

        if (task.SourceLandingOperationId is not null && !killSession)
        {
            // A recovery uncertainty is not authority to kill or pool. The terminal sourced
            // task keeps assignment ownership until imported Exited/NeverStarted receipts
            // authorize the ordinary stop path, or an operator stop runs.
            agent.Status = AgentStatus.Running;
            agent.PoolIdleSince = null;
            agent.PoolReservedForRootTaskId = null;
            agent.UpdatedAt = now;
            task.VerificationCleanupResidue = "verification_release_unresolved";
            return;
        }

        if (_settings.PoolEnabled && task.SourceLandingOperationId is null && task.Workspace == WorkspaceMode.Shared
            && sessionAlive && PoolDelegateRelease.MayWarmPool(task.RequestedModelAlias))
        {
            if (await db.IsWorkingAsync(task.AgentSessionId!.Value, ct))
                _logger.LogWarning(
                    "Delegate '{Name}' pooled warm while session {Id} is mid-turn (task {ShortId} {Status}) — the janitor defers retirement while the turn remains active",
                    agent.Name, task.AgentSessionId, DelegationReportFormatter.Short(task.Id), task.Status);
            // Reserved for ITS run first: the caller that just used it can send follow-up work to
            // the same context without racing the rest of the queue for the agent.
            PoolDelegateRelease.PoolWarm(agent, task.RootTaskId, now);
            _logger.LogInformation(
                "Delegate '{Name}' pooled warm in {Dir} (reserved for run {Root} first)",
                agent.Name, agent.WorkingDirectory, DelegationReportFormatter.Short(task.RootTaskId));
            return;
        }

        // Settlement and its parent obligation are already committed. Intentional Shared
        // pooling above keeps ownership; every other remote retirement (including unpooled
        // Shared) uses conditional evidence. Never fall through after a hold or unsupported peer.
        await using (var releaseScope = _scopeFactory.CreateAsyncScope())
        {
            var terminalSeats = releaseScope.ServiceProvider.GetService<TerminalRunnerSeatReleaseService>();
            if (terminalSeats is not null && await terminalSeats.TryHandleTaskAsync(task.Id, ct)) return;
        }

        // CARD-0085 / CARD-0221: do not kill now (a kill on a false Failed is how you kill a live
        // worker) and do not delete the row (AgentIncidents cascade with it). Mark Idle so the
        // janitor owns the process after PoolIdleRetireMinutes — the same hour a Shared recovery
        // already gets. Clear the reservation: this is not a warm reuse candidate.
        if (!killSession)
        {
            PoolDelegateRelease.MarkIdleForJanitor(agent, now);
            if (task.Workspace == WorkspaceMode.Worktree)
            {
                _logger.LogWarning(
                    "Worktree delegate '{Name}' for task {ShortId} marked Idle for retirement in {Minutes} minutes (CARD-0085 recovery; session not killed)",
                    agent.Name,
                    DelegationReportFormatter.Short(task.Id),
                    _settings.PoolIdleRetireMinutes);
            }
            return;
        }

        var outcome = await PoolDelegateRelease.KillAndVerifyAsync(db.PoolRelease, agent, task.AgentSessionId,
            async (sessionId, token) =>
            {
                try
                {
                    ObserveWorktreeRelease(task, sessionId, "StopRequested");
                    // CARD-0319: resolve the stopper from a NEW scope so KillAsync's SaveChanges
                    // cannot flush this caller's still-dirty change tracker. AgentSessionService is
                    // scoped and IDelegateSessionStopper is the same instance.
                    await using var killScope = _scopeFactory.CreateAsyncScope();
                    await killScope.ServiceProvider
                        .GetRequiredService<IDelegateSessionStopper>()
                        .KillAsync(sessionId, token);
                    ObserveWorktreeRelease(task, sessionId, "StopReturned");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    ObserveWorktreeRelease(task, sessionId, "StopFailed");
                    throw;
                }
            },
            _logger, services.GetService<AgentSessionRuntime>(), ct);
        if (outcome == PoolDelegateRelease.KillOutcome.SessionTerminal)
        {
            db.RemoveAgent(agent);
            return;
        }

        // CARD-0691 D-3: the kill did not take, so this row is the live process's only owner.
        // Keep it Idle for the janitor (which retries the kill at its TTL) and say so, instead of
        // deleting it and leaving a session nothing will ever stop.
        PoolDelegateRelease.MarkIdleForJanitor(agent, now);
        _logger.LogWarning(
            "Delegate '{Name}' kept Idle for the janitor: session {SessionId} is still live after the release kill (task {ShortId}, CARD-0691)",
            agent.Name, task.AgentSessionId, DelegationReportFormatter.Short(task.Id));
        if (task.AgentSessionId is Guid liveSession)
        {
            await RecordIncidentOnceAsync(
                services, db, task, liveSession, AgentIncidentKind.DelegateReleaseUnresolved,
                $"Delegate {agent.Name} was not released: its session is still live",
                $"Task {DelegationReportFormatter.Short(task.Id)} settled {task.Status}; the release kill of session "
                + $"{liveSession} did not end it, so the pool row was kept Idle for the janitor instead of deleted.",
                ct, AlertSeverity.Error);
        }
    }

    private void ObserveWorktreeRelease(AgentTask task, Guid sessionId, string step)
    {
        if (task.Workspace != WorkspaceMode.Worktree) return;
        try { _logger.LogInformation("Worktree release observation task {TaskId} session {SessionId} step {Step}; process exit unverified",
            task.Id, sessionId, step); }
        catch (Exception) { /* Observation failure cannot change release or parent delivery. */ }
    }

    /// <summary>
    /// Deliver the completion note into the parent's session — WhenIdle, so it lands between the
    /// parent's turns rather than interrupting one.
    /// </summary>
    private async Task DeliverToParentAsync(
        AgentTask task, string report, CancellationToken ct, string? workspaceNote = null,
        string? warning = null, string? drift = null, string? git = null, RetainedQuestionBlock? questionBlock = null)
    {
        if (task.ReplyTo != AgentTaskReplyTo.Session || task.ParentSessionId is not Guid parentSession)
            return;

        var note = await BuildParentNoteAsync(task, report, ct, workspaceNote, warning, drift, git,
            questionBlock: questionBlock);
        await EnqueueParentNoteAsync(task, report, parentSession, note, ct, questionBlock);
    }

    /// <summary>
    /// The caller completion note. <paramref name="settlementDb"/> is the settlement's own context
    /// when the note is composed BEFORE its commit (CARD-0544 D-9): the stage outcome then comes
    /// from that tracker, not from a fresh read that cannot see it yet.
    /// </summary>
    private async Task<DelegationReportFormatter.Note> BuildParentNoteAsync(
        AgentTask task, string report, CancellationToken ct, string? workspaceNote = null,
        string? warning = null, string? drift = null, string? git = null, IAgentTaskReplyStore? settlementDb = null,
        RetainedQuestionBlock? questionBlock = null)
    {
        if (BlockedNote.IsQuestionBlock(task))
        {
            var bits = BlockedNote.Format(task, report, _settings, questionBlock?.Question);
            warning = string.IsNullOrWhiteSpace(warning) ? bits : warning.Trim() + "\n\n" + bits;
        }

        await using var factsScope = _scopeFactory.CreateAsyncScope();
        var factsDb = factsScope.ServiceProvider.GetRequiredService<IAgentTaskReplyStore>();
        var sessionLiveness = task.Status is AgentTaskStatus.Failed or AgentTaskStatus.Blocked
            && task.AgentSessionId is Guid sessionId
            ? await SessionLivenessAsync(factsDb, sessionId, ct)
            : null;
        var localOutcome = settlementDb is null ? null : SettlementOutcome(settlementDb, task);
        var review = settlementDb is null
            ? await LandCompletionFacts.LoadReviewAsync(factsDb.LandCompletion, task, ct)
            : localOutcome is { Outcome: StageOutcomeKind.Clean, SubjectTaskId: { } subject, ReviewedSourceSha: { } sha }
                ? new ReviewEvidenceFacts(localOutcome.Id, subject, sha) : null;
        var scopeOutcome = localOutcome ?? (task.VerificationProfileVersion is null ? null
            : await factsDb.LatestReviewOutcomeUntrackedAsync(task.Id, ct));
        return DelegationReportFormatter.BuildCompletionNote(
            task, _settings, report, workspaceNote, ReplyInlineMaxChars, warning,
            await DescribeOverlappingRunningAsync(task, ct), drift,
            ReportEvidenceHeader(task.ReportEvidence), git,
            DescribeDeliverable(task),
            PipelineHandoff.HeaderBit(task.Role, SettledHandoff(task, report)),
            await LandCompletionFacts.LoadAsync(factsDb.LandCompletion, task, ct),
            review, sessionLiveness,
            TaskCompletionNotification.HeaderBit(task, scopeOutcome?.OrdinaryScopeCompleted));
    }

    internal static async Task<string?> CorrectionWaitingAsync(
        IAgentTaskReplyStore? db, AgentTask task, DateTime now, CancellationToken ct)
    {
        if (db is null || task.AgentSessionId is not Guid sessionId
            || task.Status is not (AgentTaskStatus.Working or AgentTaskStatus.Dispatched))
            return null;
        var times = await UnreadRefinementTimesAsync(db, task.Id, sessionId, ct);
        if (times.Count == 0) return null;
        var minutes = Math.Max(0, (int)(now - times[0]).TotalMinutes);
        return $"correction waiting for {minutes} minutes" + (minutes >= 5 ? " (overdue)" : "");
    }

    /// <summary>
    /// CARD-2719: when each pending or typed but unconfirmed refinement was queued. Interrupt
    /// refinements carry their own key; ordinary ones share the task-input key with replies, so those
    /// count only when their event is a Refined one.
    /// </summary>
    private static async Task<List<DateTime>> UnreadRefinementTimesAsync(
        IAgentTaskReplyStore db, Guid taskId, Guid sessionId, CancellationToken ct)
    {
        var interrupt = MidTurnInterruptPolicy.ConversationKeyPrefix + taskId.ToString("N") + ":";
        var rows = await db.ListUnconfirmedByKeyPrefixAsync(sessionId, interrupt, AgentTaskInputService.ConversationKeyPrefix(taskId), ct);
        if (rows.Count == 0) return [];
        var refined = (await db.ListRefinedEventIdsAsync(taskId, ct)).ToHashSet();
        return rows.Where(r => IsRefinement(r, refined)).Select(r => r.CreatedAt).ToList();
    }

    private static bool IsRefinement(SessionQueuedMessage row, HashSet<Guid> refined) =>
        MidTurnInterruptPolicy.IsRefinementKey(row.ConversationKey)
        || AgentTaskInputService.TryParseConversationKey(row.ConversationKey, out _, out var id) && refined.Contains(id);

    // Cancel must wait for a refinement already between its open-task check and queue insert.
    // Keep the same lock order as RefineAsync and settlement.
    internal async Task<IDisposable> HoldForCancelAsync(Guid sessionId, CancellationToken ct)
    {
        var gate = await EnterSettleAsync(sessionId, "cancel", ct);
        return new RefinementHold(() => ExitSettle(sessionId, gate));
    }

    // Release just after the settlement save, before any caller delivery or nudge cancellation.
    // The enclosing using also releases on exceptions and discarded Review transactions.
    private sealed class RefinementHold(Action release) : IDisposable
    {
        private Action? _release = release;
        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }

    private static Task<List<SessionQueuedMessage>> TaskInputsAsync(
        IAgentTaskReplyStore db, AgentTask task, Guid session, CancellationToken ct)
    {
        var interrupt = MidTurnInterruptPolicy.ConversationKeyPrefix + task.Id.ToString("N") + ":";
        var input = AgentTaskInputService.ConversationKeyPrefix(task.Id);
        return db.QueueOnSameContext().ListTrackedForSessionAsync(session,
            m => m.Origin == QueuedMessageOrigin.Delegation
                && (task.DispatchedAt == null || m.CreatedAt >= task.DispatchedAt)
                && m.ConversationKey != null && (m.ConversationKey.StartsWith(interrupt) || m.ConversationKey.StartsWith(input)),
            orderBySequence: true, ct);
    }

    // The canceling service holds the recipient gate and commits these rows with Canceled.
    internal static async Task CancelTaskInputsAsync(
        IAgentTaskReplyStore db, AgentTask task, Guid session, DateTime now, CancellationToken ct)
    {
        foreach (var row in await TaskInputsAsync(db, task, session, ct))
            SettleInput(row, seen: false, now);
    }

    private static bool SettleInput(SessionQueuedMessage row, bool seen, DateTime now)
    {
        if (row.Status == QueuedMessageStatus.Canceled
            || row.Status == QueuedMessageStatus.Sent && row.DeliveryVerdict != null) return false;
        if (seen)
        {
            row.Status = QueuedMessageStatus.Sent;
            row.SentAt ??= now;
            row.DeliveryVerdict = DeliveryVerdict.LateConfirmed;
            row.DeliveryVerdictAt = now;
        }
        else
        {
            row.Status = QueuedMessageStatus.Canceled;
            row.CanceledAt = now;
        }
        return true;
    }

    // Only an expired answer needs the recipient gate across the decision. A deferred turn
    // drops the hold unchanged. A settlement hands it to the same save as the corrections.
    private sealed class AnswerExpiry : IDisposable
    {
        public SessionQueuedMessage? Answer { get; set; }
        public RefinementHold? Hold { get; set; }
        public void Dispose()
        {
            Hold?.Dispose();
            Hold = null;
        }
    }

    // CARD-0731. The queue's verdict can lag the transcript or confirm a later turn.
    // A Blocked report warns the caller but leaves unseen corrections deliverable.
    private static async Task<RefinementHold?> SettleRefinementsAsync(
        IServiceProvider services, IAgentTaskReplyStore db, AgentTask task, BoundaryFacts? boundary,
        DateTime now, CancellationToken ct)
    {
        if (task.AgentSessionId is not Guid session
            || services.GetService<SessionMessageQueueService>() is not { } queue) return null;
        var expiry = boundary?.Expiry;
        var hold = expiry?.Hold;
        if (hold is null)
        {
            var gate = queue.GetLock(session);
            await gate.WaitAsync(ct);
            hold = new RefinementHold(() => gate.Release());
        }
        var keep = false;
        try
        {
            if (expiry?.Answer is { } answer)
            {
                // Recovery can release the gate and allow delivery before deciding to fail.
                if (expiry.Hold is null)
                {
                    expiry.Hold = hold;
                    await db.ReloadAsync(answer, ct);
                }
                keep = SettleInput(answer, seen: false, now);
            }
            var rows = await TaskInputsAsync(db, task, session, ct);
            if (rows.Count == 0) return keep ? hold : null;
            var refined = (await db.ListRefinedEventIdsAsync(task.Id, ct)).ToHashSet();
            var previous = TaskProgressJson.UndeliveredRefinements(task.CompletionProgressEvidenceJson, task.Attempt)?.ToList() ?? [];
            // Older Blocked settlements canceled the very rows they counted. Ignore other withdrawals.
            rows.RemoveAll(row => !IsRefinement(row, refined)
                || row.Status == QueuedMessageStatus.Canceled && !previous.Contains(row.CreatedAt));
            if (rows.Count == 0) return keep ? hold : null;

            var prompts = boundary?.Span.TurnPrompts ?? (await LoadPromptsInSpanAsync(db, session, task.DispatchedAt, ct)).TurnPrompts;
            var before = boundary?.Sequence ?? long.MaxValue;
            // One complete prompt can satisfy only one submission, even for identical corrections.
            var receipts = prompts.Where(p => p.Sequence < before && p.Text is not null).ToList();
            var missed = new List<DateTime>();
            foreach (var row in rows)
            {
                previous.Remove(row.CreatedAt);
                var seen = TakeRefinementPrompt(receipts, row);
                if (!seen) missed.Add(row.CreatedAt);
                if (seen || task.Status != AgentTaskStatus.Blocked) SettleInput(row, seen, now);
            }
            // A missing queue row supplies no proof of delivery. Keep its original warning.
            if (previous.Count > 0)
            {
                missed.AddRange(previous);
                missed.Sort();
            }
            task.CompletionProgressEvidenceJson = TaskProgressJson.RecordRefinements(
                task.CompletionProgressEvidenceJson, task.Attempt, missed);
            keep = true;
            return hold;
        }
        finally
        {
            if (!keep) hold.Dispose();
        }
    }

    private static bool TakeRefinementPrompt(List<TranscriptPromptSpan.PromptRow> prompts, SessionQueuedMessage row)
    {
        var floor = row.LastDeliveryBaselineSequence ?? long.MinValue;
        // Take the earliest complete receipt, even if a draft came with it. A later receipt
        // may be the only one above the next submission's floor. Short bodies need equality.
        var identifiable = PromptSubmissionMatch.RequiresTextMatch(row.Body);
        var index = prompts.FindIndex(p => p.Sequence > floor
            && (SpecialistInputPolicy.CompletePromptEquals(row.Body, p.Text)
                || identifiable && PromptSubmissionMatch.IsCompleteIn(row.Body, p.Text)));
        if (index < 0) return false;
        prompts.RemoveAt(index);
        return true;
    }

    /// <summary>
    /// The handoff the caller dispatches from. CARD-0657 D-5: a runner task the server blocked on an
    /// unconfirmed checkout names <c>decide</c> and the repair handoff, never the stage its report
    /// asked for, so no Review is dispatched against an unconfirmed branch.
    /// </summary>
    private static PipelineHandoff.Result SettledHandoff(AgentTask task, string report)
    {
        var parsed = InterimVerificationPolicy.CapHandoff(task, PipelineHandoff.TryParse(report));
        var repairRefusal = task.Role == AgentTaskRole.Review && task.Stage == OrchestrationStage.Review
            && task.NextHandoff?.StartsWith(ReviewRepairRefusalPrefix, StringComparison.Ordinal) == true;
        return task.NextStage == PipelineHandoffKind.Decide
            && parsed.Kind != PipelineHandoffKind.Decide
            && (Antiphon.Server.Infrastructure.Data.TaskSuccessorFence.Forced(task) || repairRefusal
                || task.Status == AgentTaskStatus.Blocked && RemoteWorkspaceService.IsEligible(task))
                ? parsed with { Found = true, Kind = PipelineHandoffKind.Decide, Handoff = task.NextHandoff ?? parsed.Handoff }
                : parsed;
    }

    private async Task EnqueueParentNoteAsync(AgentTask task, string report, Guid parentSession,
        DelegationReportFormatter.Note note, CancellationToken ct, RetainedQuestionBlock? questionBlock = null)
    {
        using var observation = new RuntimePhase(_logger, _timeProvider, parentSession, "settlement.parent-note-enqueue");
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var queue = scope.ServiceProvider.GetRequiredService<SessionMessageQueueService>();

            // ConversationKey batches a contiguous run of same-root completions into ONE delivery,
            // so five delegates landing together produce one note, not five turns. The queue's
            // size-aware batching stops before the combined body crosses the inline ceiling.
            Guid? queuedId = null;
            var requestedAt = _timeProvider.GetUtcNow();
            var deadlineAt = requestedAt.AddSeconds(Math.Max(1, _settings.OutputDistillerWaitSeconds));
            var mode = _settings.OutputDistillerMode;
            var distill = OutputDistillationService.ShouldRequest(task, _settings);
            await queue.EnqueueAsync(
                parentSession, note.Body, MessageSendMode.WhenIdle, ct,
                QueuedMessageOrigin.Delegation, $"task:{task.RootTaskId:N}",
                task.Id, questionBlock?.NoteDigest(report) ?? DelegationNoteDigest.Compute(report), note.Header,
                onCreated: id => queuedId = id, deliverIfIdle: false,
                holdUntil: distill && mode == OutputDistillerMode.Apply ? deadlineAt.UtcDateTime : null);
            if (distill && queuedId is not null)
            {
                var request = new DistillRequest(task.Id, queuedId, requestedAt, deadlineAt, mode);
                var distillQueue = scope.ServiceProvider.GetService<OutputDistillationQueue>();
                if (distillQueue?.TryEnqueue(request) != true)
                {
                    var distiller = scope.ServiceProvider.GetService<OutputDistillationService>();
                    if (distiller is not null)
                        await distiller.RejectAdmissionAsync(request,
                            distillQueue is null || distillQueue.IsClosed ? "worker-unavailable" : "queue-full", ct);
                    else
                    {
                        using var cleanup = new ExecutionBudget(_timeProvider.GetUtcNow().AddSeconds(2), _timeProvider, ct);
                        var db = scope.ServiceProvider.GetRequiredService<IAgentTaskReplyStore>();
                        await db.ClearQueueHoldAsync(queuedId.Value, cleanup.Token);
                    }
                }
            }
            // Publication schedules the finite hold deadline; settlement also wakes an idle caller.
            scope.ServiceProvider.GetService<CompletionNoteFlushQueue>()?.TryEnqueue(parentSession);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A dead parent session must not lose the result — it is already persisted on the task.
            _logger.LogWarning(
                ex, "Could not deliver task {ShortId} report to parent session {SessionId}",
                DelegationReportFormatter.Short(task.Id), parentSession);
        }
    }

    private static StageOutcome? SettlementOutcome(IAgentTaskReplyStore db, AgentTask task) =>
        StageOutcomeService.ActiveReview(db.LocalStageOutcomes(), task.Id);

    /// <summary>
    /// CARD-0544 D-9. Compose the immutable snapshot and add the Completion obligation to the
    /// settlement's tracker. Display facts are resolved here, before the write; no transaction is
    /// held across git, native work or model calls. The caller's single SaveChanges commits it
    /// together with the terminal task, result, retained event and stage outcome.
    /// </summary>
    private async Task<AgentTaskLandNotification> AddCompletionObligationAsync(
        IServiceProvider services, IAgentTaskReplyStore db, AgentTask task, AgentTaskEvent settlementEvent, string report,
        DateTime now, string? workspaceNote, string? warning, string? drift, string? git, CancellationToken ct,
        RetainedQuestionBlock? questionBlock = null)
    {
        var note = await BuildParentNoteAsync(task, report, ct, workspaceNote, warning, drift, git, db, questionBlock);
        var outcome = SettlementOutcome(db, task);
        var handoff = SettledHandoff(task, report);
        var admission = VerificationAdmission.TryRead(task.VerificationAdmissionJson);
        var distill = OutputDistillationService.ShouldRequest(task, _settings);
        var requestedAt = _timeProvider.GetUtcNow();
        var deadlineAt = requestedAt.AddSeconds(Math.Max(1, _settings.OutputDistillerWaitSeconds));
        var snapshot = new TaskCompletionNotification.Snapshot(
            TaskCompletionNotification.SnapshotVersion, task.Id, task.RootTaskId, settlementEvent.Id, outcome?.Id,
            task.ParentSessionId!.Value, task.Status, report, TaskCompletionNotification.Sha256(report),
            DelegationNoteDigest.Compute(report), task.VerificationProfileVersion, task.VerificationRound,
            outcome?.OrdinaryScopeCompleted, task.VerificationSubjectTaskId, task.VerificationBaselineOutcomeId,
            admission?.Selection, task.VerificationRound == VerificationRound.Interim,
            handoff.Kind is { } kind ? PipelineHandoff.Token(kind) : null, handoff.Handoff,
            note.Header, note.Body, task.ResultFilePath, task.DeliverablePath, task.DeliverableRef,
            task.RepoPath, task.WorkingDirectory, task.WorktreePath,
            distill, _settings.OutputDistillerMode,
            distill ? requestedAt.UtcDateTime : null, distill ? deadlineAt.UtcDateTime : null);
        var notification = TaskCompletionNotification.Create(task, settlementEvent, snapshot, now);
        db.AddNotification(notification);
        return notification;
    }

    /// <summary>
    /// CARD-0544 D-9 immediate path, after the settlement commit: the same reconcile the hosted
    /// scanner runs on boot and every scan, from a fresh scope. A failure here is only logged —
    /// the committed obligation is what the scanner recovers. Distillation is commissioned only
    /// here, only once, and only inside the deadline fixed at settlement.
    /// </summary>
    private async Task DeliverCompletionObligationAsync(AgentTaskLandNotification completion, CancellationToken ct)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var notifications = scope.ServiceProvider.GetService<AgentTaskLandNotificationService>();
            if (notifications is null)
                return;
            await notifications.ReconcileAsync(completion.Id, ct);

            var snapshot = TaskCompletionNotification.TryReadSnapshot(completion.CompletionSnapshotJson);
            if (snapshot is not { DistillRequested: true, DistillRequestedAt: { } requested, DistillDeadlineAt: { } deadline })
                return;
            var db = scope.ServiceProvider.GetRequiredService<IAgentTaskReplyStore>();
            var queued = await db.ReadNotificationQueueMessageIdAsync(completion.Id, ct);
            if (queued is not Guid queueId || _timeProvider.GetUtcNow().UtcDateTime >= deadline)
                return;
            // A distillation from the original snapshot would discard the post-commit warning.
            if (completion.Body != snapshot.RawBody)
            {
                await db.ClearQueueHoldAsync(queueId, ct);
                return;
            }
            var request = new DistillRequest(snapshot.TaskId, queueId,
                new DateTimeOffset(requested, TimeSpan.Zero), new DateTimeOffset(deadline, TimeSpan.Zero), snapshot.DistillMode);
            var distillQueue = scope.ServiceProvider.GetService<OutputDistillationQueue>();
            if (distillQueue?.TryEnqueue(request) != true)
            {
                var distiller = scope.ServiceProvider.GetService<OutputDistillationService>();
                if (distiller is not null)
                    await distiller.RejectAdmissionAsync(request,
                        distillQueue is null || distillQueue.IsClosed ? "worker-unavailable" : "queue-full", ct);
                else
                    await db.ClearQueueHoldAsync(queueId, ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex,
                "Completion obligation {NotificationId} for task {ShortId} was committed but its immediate delivery failed; the notification scanner owns recovery",
                completion.Id, DelegationReportFormatter.Short(completion.TaskId));
        }
    }

    private static DelegationReportFormatter.DeliverableNote? DescribeDeliverable(AgentTask task)
    {
        var bit = DeliverableBundleService.FormatNoteBit(task);
        if (bit is null)
            return null;
        return new DelegationReportFormatter.DeliverableNote(bit, DeliverableBundleService.ListAttachableFiles(task));
    }

    /// <summary>
    /// Short ids of tasks still running in this task's repo whose areas it touched, or null when
    /// there are none (CARD-0063 S3).
    ///
    /// <para>This is the entire merge-ordering deliverable. The server's auto-merge has met zero
    /// conflicts in production because 216 of 246 merge-backs are LeftForHuman: the operator merges
    /// by hand, by design. Naming the live task that shares this one's ground lets them pick an
    /// order in which the second rebase is trivial - which is worth far more than a merge queue
    /// nothing would use.</para>
    ///
    /// <para>Declared-scope intersections only. D3's "two shared writers in one checkout" is a
    /// dispatch-safety rule, not a statement about which files this task's diff touches, so it has
    /// no business in a merge-order hint. Never throws: an observability line must not be able to
    /// stop a settlement (the same contract as the catch this method sits beside).</para>
    /// </summary>
    private async Task<string?> DescribeOverlappingRunningAsync(AgentTask task, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(task.Scope))
            return null;

        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<IAgentTaskReplyStore>();
            var map = scope.ServiceProvider.GetService<AreaMapLoader>()?.Load(task.RepoPath)
                ?? AreaMap.Empty;
            var mine = ScopeResolver.Resolve(task.Scope, map);
            var key = ScopeResolver.KeyFor(task.RepoPath, task.WorkingDirectory);

            var running = await db.ListRunningScopeCandidatesAsync(task.Id, ct);

            var ids = running
                .Where(t => string.Equals(
                    DelegationWorkspaceResolver.NormalizeSeparators(
                        ScopeResolver.KeyFor(t.RepoPath, t.WorkingDirectory)),
                    DelegationWorkspaceResolver.NormalizeSeparators(key),
                    StringComparison.OrdinalIgnoreCase))
                .Where(t => ScopeResolver.Intersects(ScopeResolver.Resolve(t.Scope, map), mine))
                .Select(t => DelegationReportFormatter.Short(t.Id))
                .ToList();

            return ids.Count == 0 ? null : string.Join(",", ids);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                ex, "Could not list running tasks overlapping task {ShortId}.",
                DelegationReportFormatter.Short(task.Id));
            return null;
        }
    }

    /// <summary>
    /// The TurnEnd ExtractMarkedTurnAsync resolved (CARD-0248). Sequence is the settle-anyway
    /// identity; CreatedAt is the store time, never the record's backdated Timestamp.
    /// </summary>
    private readonly record struct BoundaryFacts(long Sequence, DateTime CreatedAt,
        TranscriptPromptSpan.Result Span, bool AnswerUnconfirmed = false, AnswerExpiry? Expiry = null);

    /// <summary>
    /// What a finished turn was: our task's report, nothing yet, or — the dangerous one — a real
    /// report we cannot attribute because the prompt it answered carries no marker.
    /// </summary>
    /// <param name="Report">The report text, non-null only when the turn correlated.</param>
    /// <param name="UncorrelatedReport">
    /// The turn produced assistant text but failed the marker gate. Either a human typed in this
    /// delegate's terminal (benign, and what the gate is for), or the marker did not survive
    /// delivery and a finished task is about to strand (the 2026-08-11 miss).
    /// </param>
    /// <param name="DeferredForFinalMessage">
    /// The turn-ending response has not written its own text yet (CARD-0046). Not a verdict about
    /// the task at all — come back when the text lands, or when the grace expires.
    /// </param>
    /// <param name="FinalMessageMissing">
    /// The grace expired and the turn-ending response never wrote text, so this report was built
    /// from whatever else the turn produced — most likely mid-turn narration, not a verdict.
    /// </param>
    /// <param name="NarrationDiscardedChars">
    /// How much mid-turn text the report deliberately leaves out, because the report is the
    /// turn-ending response alone (CARD-0046 slice 2). Recorded on the task's Completed event so a
    /// delegate that front-loaded its findings can be seen to have done so.
    /// </param>
    /// <param name="AbandonedSubagents">
    /// How many background subagents this turn launched and never heard back from before the
    /// subagent grace expired (CARD-0046 slice 4). Non-zero means the report is at best incomplete
    /// and at worst the announcement of work that never landed.
    /// </param>
    /// <param name="ApiErrorStub">
    /// Non-null when the marked turn was ENDED by an API-error stub (CARD-0071 S3 / CARD-0072
    /// S5a-3): the API killed the turn and the stub's error string is not a report. Outranks
    /// every other verdict — retryable classes defer; terminal classes fail. The error text is
    /// never stored as Result.
    /// </param>
    /// <param name="Boundary">
    /// The TurnEnd this outcome was extracted from (CARD-0248). Sequence is the settle-anyway
    /// identity; CreatedAt is the store time (never the record's backdated Timestamp) so the
    /// delivery gate can require the boundary to post-date the nudge's enqueue. Null on the
    /// static Nothing / Deferred values, which never reach ClassifyReportAsync.
    /// </param>
    /// <param name="PreReplyBoundary">
    /// The newest boundary belongs to a turn that predates the caller's reply; not a verdict,
    /// wait for the answer turn (CARD-0348).
    /// </param>
    private readonly record struct TurnOutcome(
        string? Report,
        bool UncorrelatedReport,
        bool DeferredForFinalMessage = false,
        bool FinalMessageMissing = false,
        int NarrationDiscardedChars = 0,
        int AbandonedSubagents = 0,
        ApiErrorStubFacts? ApiErrorStub = null,
        InterruptedFacts? Interrupted = null,
        BoundaryFacts? Boundary = null,
        bool PreReplyBoundary = false)
    {
        public bool DeferredForWorkspaceAdmission { get; init; }

        public static readonly TurnOutcome Nothing = new(null, false);
        public static readonly TurnOutcome Deferred = new(null, false, DeferredForFinalMessage: true);
    }

    /// <summary>
    /// A <c>TurnEnd</c> that is an idle boundary but never a report (CARD-0159) — currently only
    /// Grok's measured <c>stop_reason=cancelled</c>.
    /// </summary>
    private readonly record struct InterruptedFacts(long Sequence, string? Uuid, string? StopReason);

    /// <summary>
    /// What the stub itself carried (S1's three fields plus its error string) — everything the
    /// fail arm needs to classify and to name the death, straight off the turn-ending row.
    /// </summary>
    private readonly record struct ApiErrorStubFacts(
        string? ErrorClass, int? ErrorStatus, string? ErrorText, long Sequence, string? Uuid, BoundaryFacts? ExpiredBoundary);

    // CARD-2802. A correction can start a marked turn after acceptance but before the answer
    // is typed. Serialize the transcript decision and retirement with the queue's next flush.
    private async Task<BoundaryFacts?> ReadBoundaryAsync(
        IServiceProvider services, IAgentTaskReplyStore db, AgentTask task, Guid sessionId,
        TranscriptEntry end, AnswerExpiry expiry, CancellationToken ct)
    {
        var gate = task.RepliedAtSequence.HasValue
            ? services.GetRequiredService<SessionMessageQueueService>().GetLock(sessionId) : null;
        if (gate is not null) await gate.WaitAsync(ct);
        try
        {
            var span = await LoadPromptsInSpanAsync(db, sessionId, task.DispatchedAt, ct);
            var boundary = new BoundaryFacts(end.Sequence, end.CreatedAt, span);
            if (task.RepliedAtSequence is not long watermark) return boundary;

            var answer = await db.LatestBlockedReplyTrackedAsync(task.Id, sessionId,
                AgentTaskInputService.ConversationKeyPrefix(task.Id), ct);
            if (answer is null) return boundary with { AnswerUnconfirmed = true };

            var floor = Math.Max(watermark, answer.LastDeliveryBaselineSequence ?? watermark);
            var receipt = span.TurnPrompts.FirstOrDefault(p => p.Sequence > floor
                && PromptSubmissionMatch.IsCompleteIn(answer.Body, p.Text));
            if (receipt is not null && receipt.Sequence >= end.Sequence) return null;

            var now = UtcNow();
            if (receipt is not null)
            {
                if (SettleInput(answer, seen: true, now)) await db.SaveAsync(ct);
                return boundary;
            }
            if (answer.Status == QueuedMessageStatus.Canceled) return boundary with { AnswerUnconfirmed = true };

            // A sweep can replay the previous report during a later turn. Only idle time
            // after that report and the latest server start can exhaust delivery grace.
            var start = end.CreatedAt;
            if (services.GetService<ServerBootClock>() is { } boot && boot.StartedAtUtc > start)
                start = boot.StartedAtUtc;
            if (now - start < TimeSpan.FromMinutes(_settings.DeliveryFailTimeoutMinutes)
                || span.TurnPrompts.Any(p => p.Sequence > end.Sequence)
                || await db.IsWorkingAsync(sessionId, ct))
                return null;

            expiry.Answer = answer;
            expiry.Hold = new RefinementHold(() => gate!.Release());
            return boundary with { AnswerUnconfirmed = true, Expiry = expiry };
        }
        finally { if (expiry.Hold is null) gate?.Release(); }
    }

    /// <summary>
    /// The turn's assistant text, but only if the turn was the one we asked for — its prompt must
    /// carry this task's marker AND the response that ended the turn must have written its own text.
    /// </summary>
    private async Task<TurnOutcome> ExtractMarkedTurnAsync(
        IServiceProvider services, IAgentTaskReplyStore db, Guid sessionId, AgentTask task, AnswerExpiry expiry,
        CancellationToken ct, long? boundaryCeiling = null)
    {
        var taskId = task.Id;
        var selection = await TaskReportTurnSelector.SelectAsync(db.ReportTurns, sessionId, task, ct, boundaryCeiling);
        if (selection.Skipped.Count > 0 || selection.Kind != TaskReportSelectionKind.None)
        {
            _logger.LogDebug(
                "Task {TaskId} attribution kind {Kind} boundary {BoundarySequence} owning prompt {PromptSequence} skipped {Skipped}",
                taskId,
                selection.Kind,
                selection.BoundarySequence,
                selection.EffectiveOwnerSequence,
                string.Join(",", selection.Skipped.Select(s => s.Sequence.ToString() + ":" + s.Reason)));
        }

        switch (selection.Kind)
        {
            case TaskReportSelectionKind.None:
                return TurnOutcome.Nothing;
            case TaskReportSelectionKind.PreReply:
                return new TurnOutcome(null, false, PreReplyBoundary: true);
            case TaskReportSelectionKind.Interrupted:
            {
                var interrupted = await db.FindInterruptBoundaryAsync(sessionId, selection.BoundarySequence, ct);
                return new TurnOutcome(
                    null, false, Interrupted: new InterruptedFacts(interrupted.Sequence, interrupted.Uuid, interrupted.StopReason));
            }
            case TaskReportSelectionKind.Uncorrelated:
            {
                var barrierRows = await LoadTurnTextsAsync(
                    db, sessionId, selection.RawPromptSequence!.Value, selection.NextRawPromptSequence, ct);
                var barrierJoined = Join(barrierRows
                    .Where(t => !TranscriptKinds.IsApiErrorStub(TranscriptKinds.AssistantText, t.IsApiError))
                    .Select(t => t.Text));
                return new TurnOutcome(null, barrierJoined.Length > 0);
            }
        }

        if (selection.BoundarySequence is not long boundarySequence
            || selection.RawPromptSequence is not long rawPromptSequence
            || selection.EffectiveOwnerSequence is not long promptSequence)
            return TurnOutcome.Nothing;

        // The ROW, not just its sequence: settling correctly needs the turn-ending response's
        // identity (ApiCallId) and when we actually stored it (CreatedAt).
        var end = await db.FindTurnEndTrackedAsync(sessionId, boundarySequence, ct);

        // A selected task boundary that is cancelled is not permission to fall back.
        if (!TranscriptKinds.IsReportBoundary(end.Kind, end.StopReason))
            return new TurnOutcome(
                null, false, Interrupted: new InterruptedFacts(end.Sequence, end.Uuid, end.StopReason));

        if (await ReadBoundaryAsync(services, db, task, sessionId, end, expiry, ct) is not { } boundary)
            return new TurnOutcome(null, false, PreReplyBoundary: true);
        // Identity text may arrive after housekeeping, up to the next real prompt.
        // Joined fallback stops at the next raw prompt, including a reminder, so the
        // acknowledgement cannot satisfy a missing final message.
        var nextPrompt = selection.NextRealPromptSequence;
        var rows = await LoadTurnTextsAsync(db, sessionId, rawPromptSequence, selection.NextRawPromptSequence, ct);
        var sameWindow = promptSequence == rawPromptSequence
            && selection.NextRealPromptSequence == selection.NextRawPromptSequence;
        var identityRows = sameWindow
            ? rows
            : await LoadTurnTextsAsync(db, sessionId, promptSequence, selection.NextRealPromptSequence, ct);

        // An API-error stub's error string is never report material, whatever else happens below —
        // not the final message, not the joined fallback, not an "uncorrelated report" a human gets
        // blamed for (CARD-0071 S3). Structural, never text-matched: an agent legitimately writing
        // ABOUT these errors must not trip it.
        var texts = rows
            .Where(t => !TranscriptKinds.IsApiErrorStub(TranscriptKinds.AssistantText, t.IsApiError))
            .ToList();
        var identityTexts = identityRows
            .Where(t => !TranscriptKinds.IsApiErrorStub(TranscriptKinds.AssistantText, t.IsApiError))
            .ToList();
        var joined = Join(texts.Select(t => t.Text));

        // CARD-0071 S3, checked the moment the turn is known to be OURS and before any other
        // verdict: a turn whose ending is an API-error stub is DEAD — the API killed it after
        // Claude Code's own retry was exhausted, no more records are coming, and its error text is
        // not a report. Deciding here (rather than in OnTurnEndAsync) keeps the whole shape of the
        // turn in one place; deferring for subagents or the final-message grace would wait on a
        // response that structurally cannot arrive.
        if (TranscriptKinds.IsApiErrorStub(end.Kind, end.IsApiError))
        {
            var stubText = Join(rows
                .Where(t => TranscriptKinds.IsApiErrorStub(TranscriptKinds.AssistantText, t.IsApiError))
                .Select(t => t.Text));
            // Codex stamps the diagnostic on the TurnEnd itself (no synthetic AssistantText stub).
            if (stubText.Length == 0 && !string.IsNullOrWhiteSpace(end.Text))
                stubText = end.Text.Trim();
            return new TurnOutcome(
                null, false,
                ApiErrorStub: new ApiErrorStubFacts(
                    end.ApiErrorClass, end.ApiErrorStatus,
                    stubText.Length > 0 ? stubText : null,
                    end.Sequence, end.Uuid, boundary.Expiry is null ? null : boundary));
        }

        // CARD-0046 slice 4. The turn is ours and it ended — but a turn that handed its work to
        // BACKGROUND subagents has not done the work, it has announced it. Checked before the
        // final-message gate below because the answer is the same whichever record the boundary
        // came from: this turn is not the report, so there is nothing to wait for and nothing to
        // fail on.
        // <= 0 is the documented escape hatch: no wait at all, i.e. exactly pre-slice-4 behaviour,
        // so a regression can be proved to come from here.
        var subagents = _settings.SubagentGraceMinutes <= 0
            ? new SubagentWait(0, null)
            : await ResolveSubagentWaitAsync(db, sessionId, promptSequence, nextPrompt, boundary.Span, ct);
        var abandonedSubagents = 0;
        if (subagents.Unanswered > 0)
        {
            if (subagents.LastEntryAt is DateTime lastAt
                && UtcNow() - lastAt < TimeSpan.FromMinutes(_settings.SubagentGraceMinutes))
            {
                // Each notification arrives as a USER record and ends a turn of its own, which
                // re-triggers us; the LAST one settles with the folded verdict (ac09cffd seq 34).
                _logger.LogDebug(
                    "Session {SessionId} ended a turn for task {ShortId} with {Count} background "
                    + "subagent(s) still unreported; deferring settlement",
                    sessionId, DelegationReportFormatter.Short(taskId), subagents.Unanswered);
                return TurnOutcome.Nothing;
            }

            // Past the grace: a background subagent can die without ever notifying, and nothing
            // else would ever come back for this task. Settle on what there is, and say so.
            abandonedSubagents = subagents.Unanswered;
        }

        // CARD-0046. The turn is ours; is this response FINISHED speaking? One API response is
        // written as several JSONL records — a signature-only thinking record, then the text record
        // — and every one carries the response's stop_reason, so the boundary that reaches us first
        // is a bare TurnEnd with the report still milliseconds away. Settling here hands the caller
        // the mid-turn narration and discards the verdict (six delegates, 2026-08-13/14).
        var finalMessage = FinalMessageOf(end, identityTexts);

        switch (ResolveFinalMessageState(end, finalMessage))
        {
            case FinalMessageState.Landed:
                break;

            case FinalMessageState.Pending:
                // The text record's own arrival re-triggers us (AgentSessionRuntime :219 → :350),
                // and AgentTaskDispatcher.SettleDeferredReportsAsync sweeps the grace.
                return TurnOutcome.Deferred;

            case FinalMessageState.NeverArrived:
                // Past the grace: a response that ends the turn with no text at all is real (1 in
                // 180 measured — a lone thinking record followed by "API Error: Connection lost
                // mid-response"). Settle on what there is rather than strand the task, and say so.
                return joined.Length == 0
                    ? new TurnOutcome(
                        null, false, FinalMessageMissing: true,
                        Boundary: boundary)
                    : new TurnOutcome(
                        joined, false, FinalMessageMissing: true, AbandonedSubagents: abandonedSubagents,
                        Boundary: boundary);
        }

        // THE REPORT IS THE FINAL MESSAGE, not a join of everything the delegate happened to say
        // (CARD-0046 slice 2). Joining the whole turn made the caller's report open with "I'll start
        // by reading the spec." and the head+tail excerpt excerpt the preamble; LooksLikeAQuestion
        // inspected the wrong last line for the same reason.
        //
        // The trade-off, taken deliberately: a delegate that front-loads its findings mid-turn and
        // ends with "done" loses that mid-turn text from Result — it stays in TranscriptEntries, and
        // the discarded length is named in the Completed event so the loss is never silent.
        if (finalMessage is not null)
        {
            var narration = Join(texts.Where(t => t.ApiCallId != end.ApiCallId).Select(t => t.Text));
            return new TurnOutcome(
                finalMessage, false,
                NarrationDiscardedChars: narration.Length,
                AbandonedSubagents: abandonedSubagents,
                Boundary: boundary);
        }

        return joined.Length == 0
            ? TurnOutcome.Nothing
            : new TurnOutcome(
                joined, false, AbandonedSubagents: abandonedSubagents,
                Boundary: boundary);
    }

    /// <summary>
    /// What a turn handed to background subagents, and whether they have come back. Claude Code's
    /// built-in <c>Agent</c> tool can be spawned ASYNCHRONOUSLY: the ToolResult is
    /// "<c>Async agent launched successfully</c>" within milliseconds, the delegate writes an
    /// announcement, and the turn ends for real — the work has not started. Task 26421cf2 was
    /// settled and priced on that announcement, and wrote its actual 6 195-character verdict four
    /// minutes later into a task that no longer existed (CARD-0046 §1.4).
    ///
    /// <para>Paired by ID, never by count: each <c>&lt;task-notification&gt;</c> names the
    /// <c>toolu_…</c> id of the launch it answers, so four launches and three notifications is an
    /// unambiguous "one still running" even if something else spawns an agent in the same span.
    /// A SYNCHRONOUS Agent call returns the subagent's answer as its ToolResult and carries no
    /// marker, so it is not counted — its work is already in the turn.</para>
    ///
    /// <para>Phrase drift degrades safely: if Claude Code reworded the marker, nothing would be
    /// counted as launched and settlement falls back to exactly today's behaviour (settle on the
    /// announcement turn) rather than hanging. Same exposure as the local-command shapes.</para>
    /// </summary>
    private static async Task<SubagentWait> ResolveSubagentWaitAsync(
        IAgentTaskReplyStore db, Guid sessionId, long promptSequence, long? cap, TranscriptPromptSpan.Result span,
        CancellationToken ct)
    {
        // The ToolResult text is joined in SQL and never transferred — a tool result can be a whole
        // file, and there can be hundreds of them in one span.
        var launched = await db.ListAsyncAgentLaunchIdsAsync(sessionId, promptSequence, cap, ct);
        if (launched.Count == 0)
            return new SubagentWait(0, null);

        // The notifications were loaded with the span's prompts — they ARE prompts, just not ones
        // that open a turn. They sit past `cap` by construction (each one starts a new turn), so
        // the cap deliberately does not apply to them.
        var notified = span.Notifications
            .Where(n => n.Sequence > promptSequence)
            .Select(n => TranscriptKinds.TryReadNotifiedToolUseId(n.Text))
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);

        var unanswered = launched.Count(id => !notified.Contains(id));
        if (unanswered == 0)
            return new SubagentWait(0, null);

        // The grace runs from the last thing that happened on this session, not from the turn end:
        // a notification arriving resets it, which is the whole point — three of four reporting is
        // evidence the fourth is still coming.
        var lastEntryAt = await db.MaxTranscriptCreatedAfterAsync(sessionId, promptSequence, ct);
        return new SubagentWait(unanswered, lastEntryAt);
    }

    /// <param name="Unanswered">Background subagents launched in the span with no notification yet.</param>
    /// <param name="LastEntryAt">
    /// When this session last wrote anything after the turn's prompt — the grace clock. Null only
    /// when nothing is unanswered, since there is then nothing to time.
    /// </param>
    private readonly record struct SubagentWait(int Unanswered, DateTime? LastEntryAt);

    /// <summary>One assistant-text row of the turn, carrying the API response it was part of.</summary>
    private readonly record struct TurnText(string? Text, string? ApiCallId, bool? IsApiError);

    /// <summary>
    /// The prompts a turn of THIS task could have answered. Owned by
    /// <see cref="TranscriptPromptSpan"/> so settlement and the delivery watchdog cannot disagree
    /// on the four-way housekeeping filter (CARD-0077) or on whether a drained
    /// <c>queued_command</c> counts (CARD-0135).
    /// </summary>
    private static Task<TranscriptPromptSpan.Result> LoadPromptsInSpanAsync(
        IAgentTaskReplyStore db, Guid sessionId, DateTime? dispatchedAt, CancellationToken ct) =>
        TranscriptPromptSpan.LoadAsync(db.PromptSpans, db.UnitOfWork, sessionId, dispatchedAt, ct);

    private static async Task<List<TurnText>> LoadTurnTextsAsync(
        IAgentTaskReplyStore db, Guid sessionId, long afterSequence, long? beforeSequence, CancellationToken ct)
    {
        var rows = await db.LoadAssistantTextsAsync(sessionId, afterSequence, beforeSequence, ct);
        return rows.Select(t => new TurnText(t.Text, t.ApiCallId, t.IsApiError)).ToList();
    }

    private static string Join(IEnumerable<string?> texts) =>
        string.Join("\n\n", texts.Where(t => !string.IsNullOrWhiteSpace(t))).Trim();

    /// <summary>
    /// The text of the response that ENDED the turn — the delegate's actual final message — or null
    /// when there is no response identity to key on and the whole-turn join is all there is.
    ///
    /// <para>One response can carry several text blocks, so this is a join too; it is bounded to one
    /// <c>message.id</c> rather than to a stretch of the transcript, and sequence order is the order
    /// the blocks were written in.</para>
    /// </summary>
    private string? FinalMessageOf(TranscriptEntry end, IReadOnlyList<TurnText> texts)
    {
        // The documented escape hatch is total: at <= 0 settlement behaves exactly as it did before
        // CARD-0046, report included, so it can prove or clear a regression from this whole change.
        if (_settings.FinalMessageGraceSeconds <= 0)
            return null;
        if (end.ApiCallId is not string apiCallId)
            return null;

        var text = Join(texts.Where(t => t.ApiCallId == apiCallId).Select(t => t.Text));
        return text.Length == 0 ? null : text;
    }

    private enum FinalMessageState
    {
        /// <summary>The turn-ending response's own text is persisted (or there is no id to check).</summary>
        Landed = 0,

        /// <summary>Not yet, and still inside the grace window.</summary>
        Pending = 1,

        /// <summary>The grace expired; this response is never going to write text.</summary>
        NeverArrived = 2,
    }

    /// <summary>
    /// Whether the response that ended the turn has written its own text, decided by IDENTITY: the
    /// thinking record and the text record of one API response share a <c>message.id</c>, stored as
    /// <see cref="TranscriptEntry.ApiCallId"/>. Exact where a debounce would be a guess.
    ///
    /// <para>Two deliberate escapes. A TurnEnd with NO ApiCallId is the legacy/synthetic path (a
    /// SessionRestartBoundary, an older row, a fake that emits no message.id) — there is nothing to
    /// wait for and it behaves exactly as it always did. And the grace is measured from
    /// <see cref="TranscriptEntry.CreatedAt"/>, never the record's own <c>Timestamp</c>: the
    /// thinking record's timestamp is BACKDATED to when its block finished, by 1-30 s against a
    /// measured persist gap of 0.01-1.17 s, so a Timestamp-based window would expire before the
    /// text it is waiting for could possibly arrive.</para>
    ///
    /// <para>Reads the turn's OWN rows (<paramref name="finalMessage"/>) rather than querying the
    /// session again, so the text this waits for and the text it then reports are by construction
    /// the same rows.</para>
    /// </summary>
    private FinalMessageState ResolveFinalMessageState(TranscriptEntry end, string? finalMessage)
    {
        if (finalMessage is not null)
            return FinalMessageState.Landed;
        // Nothing to wait for: the escape hatch, or a boundary with no response identity on it.
        if (_settings.FinalMessageGraceSeconds <= 0 || end.ApiCallId is null)
            return FinalMessageState.Landed;

        var waited = UtcNow() - end.CreatedAt;
        return waited < TimeSpan.FromSeconds(_settings.FinalMessageGraceSeconds)
            ? FinalMessageState.Pending
            : FinalMessageState.NeverArrived;
    }

    /// <summary>
    /// Where the full detail lives when a report is too big to forward. The delegate was told to
    /// write one; if it did and the path exists, use it. Otherwise the server writes it, so the
    /// head+tail excerpt always has something real to point at.
    /// </summary>
    private async Task<string?> ResolveReportFileAsync(
        IServiceProvider services, AgentTask task, string report, CancellationToken ct)
    {
        // Canonical storage wins when available. If unavailable, the independent legacy
        // transport backstop still runs, including target reports in non-Git workspaces.
        if (AgentReportPolicy.ShouldStore(task, _settings))
        {
            var store = services.GetService<IAgentReportStore>();
            if (store is not null)
            {
                try
                {
                    var stored = await store.StoreAsync(task, ct);
                    if (stored.Path is { Length: <= 1000 } path) return path;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Canonical report unavailable for task {TaskId}; retaining task result", task.Id);
                }
            }
        }
        if (task.DesktopWorkspaceKind == DesktopWorkspaceKind.RefOnly) return null;
        return await ResolveSpillFileAsync(task, report, ct);
    }

    private async Task<string?> ResolveSpillFileAsync(AgentTask task, string report, CancellationToken ct)
    {
        if (report.Length <= ReplyInlineMaxChars)
            return null;
        if (task.DesktopWorkspaceKind == DesktopWorkspaceKind.RefOnly) return null;

        var relative = Path.Combine(".antiphon", $"task-{DelegationReportFormatter.Short(task.Id)}.md");
        var absolute = Path.Combine(task.WorkingDirectory, relative);
        if (absolute.Length > 1000) return null;
        try
        {
            if (File.Exists(absolute))
                return absolute;

            Directory.CreateDirectory(Path.GetDirectoryName(absolute)!);
            await File.WriteAllTextAsync(absolute, report, ct);
            _logger.LogInformation(
                "Task {ShortId} reported {Chars:N0} chars without spilling; wrote {Path} as the backstop",
                DelegationReportFormatter.Short(task.Id), report.Length, absolute);
            return absolute;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A read-only or vanished workspace must not lose the result — it is on the task row.
            _logger.LogWarning(ex, "Could not write the spill file for task {ShortId}",
                DelegationReportFormatter.Short(task.Id));
            return null;
        }
    }

    /// <summary>
    /// The report is immutable at settlement, so this is a one-time pointer extraction rather than
    /// a second, drifting index of the workspace. Disk wins: a merged plan remains readable after
    /// its transient worktree branch has gone. Only a branch-only hit retains its ref.
    /// CARD-0146: when <paramref name="preferredPath"/> (the block's <c>artifact:</c>) resolves,
    /// it wins over the regex's first match — a cited doc must not beat the named deliverable.
    /// </summary>
    /// <summary>
    /// CARD-0230: an enrichment of the report, not a requirement of it — a harness/host missing
    /// <see cref="IGitWorkspace"/> (or any other failure here) must never abort settlement
    /// before <c>SaveChangesAsync</c>, the same contract <see cref="RecordScopeDriftAsync"/> already
    /// holds itself to for the same reason.
    /// </summary>
    /// <summary>
    /// CARD-1082 D-4/D-7. The observed tip when Pending ancestry was read and the object is local.
    /// Anything else returns null so the caller keeps today's unconfirmed absence.
    /// </summary>
    private static async Task<string?> PendingLocalTipAsync(
        IServiceProvider services, AgentTask task, RemoteSettlementSyncResult prepared, CancellationToken ct)
    {
        if (prepared.State != RemoteSettlementSyncState.Pending
            || prepared.SourceDescends != true
            || !GitObjectId.IsFull(prepared.RemoteSha))
            return null;
        ITaskProgressGit? git;
        try
        {
            git = services.GetService<ITaskProgressGit>();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
        if (git is null)
            return null;
        var repo = task.RepoPath ?? task.WorkingDirectory;
        if (string.IsNullOrWhiteSpace(repo))
            return null;
        var parsed = await git.RevParseCommitAsync(repo, prepared.RemoteSha, ct);
        if (task.DesktopWorkspaceKind == DesktopWorkspaceKind.RefOnly)
        {
            var pin = prepared.ObservationRef;
            if (pin is null || !pin.StartsWith("refs/antiphon/progress/" + task.Id.ToString("N") + "/", StringComparison.Ordinal))
                pin = RemoteWorkspaceService.SettlementPin(task.Id);
            var pinned = await git.RevParseCommitAsync(repo, pin, ct);
            if (!pinned.Succeeded || pinned.Sha != prepared.RemoteSha) return null;
        }
        return parsed.Succeeded ? prepared.RemoteSha : null;
    }

    private async Task<(string? Path, string? Ref)> ResolveDeliverableAsync(
        IServiceProvider services, AgentTask task, string report, string? preferredPath, CancellationToken ct,
        RemoteSettlementSyncResult? prepared = null)
    {
        try
        {
            // CARD-0657 D-4. A runner task's deliverable is read from the prepared commit S only: not
            // from the main checkout, and not from any branch after a sync that confirmed nothing.
            string? sourceSha = null;
            if (prepared is not null && prepared.State != RemoteSettlementSyncState.NotApplicable)
            {
                if (!prepared.Confirmed)
                {
                    sourceSha = await PendingLocalTipAsync(services, task, prepared, ct);
                    if (sourceSha is null)
                        return (null, null);
                }
                else
                    sourceSha = prepared.DesktopAfterSha;
            }

            var git = services.GetRequiredService<IGitWorkspace>();
            if (task.DesktopWorkspaceKind == DesktopWorkspaceKind.RefOnly)
            {
                var workspaceDb = services.GetRequiredService<IAgentTaskReplyStore>();
                var resolver = new TaskWorkspaceContextResolver(
                    workspaceDb.WorkspaceContexts, workspaceDb.UnitOfWork, workspaceDb.RowLocks);
                var source = await RefOnlyCommittedSource.ResolveAsync(resolver, git, task, ct);
                if (source is null) return (null, null);
                sourceSha = source.Sha;
            }
            if (!string.IsNullOrWhiteSpace(preferredPath)
                && await TryResolveDeliverablePathAsync(git, task, preferredPath, sourceSha, ct) is { } preferred)
            {
                return preferred;
            }

            foreach (Match match in PipelineHandoff.DeliverablePathPattern.Matches(report))
            {
                var relative = match.Groups["path"].Value;
                if (string.IsNullOrWhiteSpace(relative))
                    continue;
                if (await TryResolveDeliverablePathAsync(git, task, relative, sourceSha, ct) is { } resolved)
                    return resolved;
            }

            return (null, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                ex, "Could not resolve a deliverable pointer for task {ShortId}.",
                DelegationReportFormatter.Short(task.Id));
            return (null, null);
        }
    }

    private static async Task<(string Path, string? Ref)?> TryResolveDeliverablePathAsync(
        IGitWorkspace git, AgentTask task, string relative, string? sourceSha, CancellationToken ct)
    {
        if (sourceSha is not null)
        {
            var sourceRepository = task.RepoPath ?? task.WorkingDirectory;
            if (task.DesktopWorkspaceKind == DesktopWorkspaceKind.RefOnly)
            {
                var normalized = DeliverableBundleService.NormalizeRelative(relative);
                if (normalized is null) return null;
                relative = normalized;
                if (await git.GetCommittedModeAsync(sourceRepository, relative, sourceSha, ct) is not ("100644" or "100755")) return null;
            }
            return await git.GetContentAtAsync(sourceRepository, relative, sourceSha, ct) is not null
                ? (relative, sourceSha)
                : null;
        }

        foreach (var root in new[] { task.WorkingDirectory, task.RepoPath }
                     .Where(root => !string.IsNullOrWhiteSpace(root))
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (File.Exists(Path.Combine(root!, relative.Replace('/', Path.DirectorySeparatorChar))))
                return (relative, null);
        }

        if (task.Workspace == WorkspaceMode.Worktree && !string.IsNullOrWhiteSpace(task.WorktreeBranch))
        {
            var repository = task.RepoPath ?? task.WorkingDirectory;
            if (await git.GetContentAtAsync(repository, relative, task.WorktreeBranch, ct) is not null)
                return (relative, task.WorktreeBranch);
        }

        return null;
    }

    /// <summary>
    /// CARD-0337: enrichment, same never-abort contract as <see cref="ResolveDeliverableAsync"/>.
    /// A missing <see cref="DeliverableBundleService"/> (test harness) is a no-op.
    /// </summary>
    private async Task TryBuildDeliverableBundleAsync(
        IServiceProvider services, IAgentTaskReplyStore db, AgentTask task, string report, CancellationToken ct)
    {
        try
        {
            var bundles = services.GetService<DeliverableBundleService>();
            if (bundles is null)
                return;
            await bundles.TryBuildAsync(task, report, db.DeliverableBundles, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                ex, "Could not build a deliverable bundle for task {ShortId}.",
                DelegationReportFormatter.Short(task.Id));
        }
    }

    /// <summary>
    /// CARD-2583 D-3/D-4: a land resolver child's <c>done</c> while its owner waits on a NeedsResolution request is
    /// Failed when the fetched target lacks R and the owner branch is still R. Null keeps Succeeded (fail open).
    /// </summary>
    private static async Task<string?> UnpublishedLandChildReasonAsync(
        IServiceProvider services, IAgentTaskReplyStore db, AgentTask task, CancellationToken ct)
    {
        if (!AgentTaskService.IsLandResolverChild(task)
            || await db.FindBlockedWorktreeTaskTrackedAsync(task.ParentTaskId!.Value, ct) is not { } owner
            || owner.CurrentLandRequestId is not Guid requestId
            || await db.ReadLandRequestAsync(requestId, ct)
                is not { IsPending: true, State: LandRequestState.NeedsResolution } request)
            return null;
        var containment = await MergeHelperContainment.ReadAsync(services.GetService<ILandingGit>(),
            services.GetService<IRepositoryMutationLease>(), owner, request, ct);
        return MergeHelperContainment.Unpublished(containment, task, owner, request) is { } reason
            ? ColumnText.Cut(reason, 3600)
            : null;
    }

    /// <summary>
    /// CARD-0286 / CARD-0499: an ordinary Code Worktree report succeeds only
    /// when attributed post-dispatch progress exists. Fail open when evidence is indeterminate.
    /// Shared workspaces and non-Code roles are out of scope.
    /// </summary>
    private async Task<(AgentTaskStatus Status, AgentTaskReportEvidence Evidence, string Body, string? FailureReason)?>
        TryClassifyCompletedWithoutProgressAsync(
            IServiceProvider services, AgentTask task, string body, RemoteSettlementSyncResult? prepared,
            CancellationToken ct)
    {
        if (task.Role != AgentTaskRole.Code
            || task.Workspace != WorkspaceMode.Worktree
            || task.DispatchedAt is not DateTime
            || string.IsNullOrWhiteSpace(task.WorktreePath))
        {
            // CARD-0657 D-4: a non-Code runner task stores its sync facts without Code's
            // requirement to author a commit; the assessment never changes its status here.
            await RecordRemoteEvidenceAsync(services, task, body, prepared, ct);
            // CARD-2140 Review 90496e19 N-1: a direct slot's checkout is runner-owned; there is nothing here to probe.
            if (task.Role != AgentTaskRole.Code && task.Workspace == WorkspaceMode.Worktree
                && !WindowsSlotCheckout.IsDirectSlot(task)
                && prepared is null && task.DispatchedAt is not null
                && !string.IsNullOrWhiteSpace(task.WorktreePath))
            {
                // A local non-Code worktree also needs a persisted observation. Without it,
                // an unchanged checkout has no fact when a missing commit is a warning.
                try
                {
                    var probe = services.GetService<TaskCompletionProgressService>();
                    if (probe is not null)
                    {
                        var observed = await probe.EvaluateAsync(task, body, null, ct);
                        RecordProgress(task, observed.Evidence);
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Local worktree progress probe failed for task {ShortId}",
                        DelegationReportFormatter.Short(task.Id));
                }
            }
            return null;
        }

        TaskCompletionProgressService? completion;
        try
        {
            completion = services.GetService<TaskCompletionProgressService>();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                ex, "Worktree progress probe unavailable for task {ShortId}; failing open",
                DelegationReportFormatter.Short(task.Id));
            return null;
        }

        if (completion is null)
            return null;

        TaskCompletionProgressService.Evaluation evaluated;
        try
        {
            evaluated = await completion.EvaluateAsync(task, body, prepared, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex, "Worktree progress probe failed for task {ShortId} at {Path}; failing open",
                DelegationReportFormatter.Short(task.Id), task.WorktreePath);
            var unavailable = new CompletionProgressEvidence(
                1, CompletionProgressAssessment.Indeterminate, "primary_status_unavailable");
            RecordProgress(task, unavailable);
            return null;
        }

        RecordProgress(task, evaluated.Evidence);
        if (evaluated.IsProgress || evaluated.IsIndeterminate)
            return null;

        var named = string.Join(" and ", new[]
        {
            task.WorktreePath,
            evaluated.Evidence.Sources?.FirstOrDefault(s => s.Origin is ProgressOrigin.RepairSource or ProgressOrigin.RepairSourceRemote)
                ?.RegisteredPath,
            TaskProgressJson.TryReadBaseline(task.ProgressBaselineJson)?.RepairSource?.FullRef,
        }.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct());
        var reason = TaskCompletionProgressService.FailureSentence(task, named);
        if (evaluated.Reason is "unclaimed_or_unmatched_commit" or "claimed_commit_not_novel"
            or "claimed_commit_unreachable" or "no_movement")
            reason += " " + evaluated.Reason + ".";
        else if (evaluated.Evidence.RemoteSync is not null && evaluated.Reason is { } runnerReason)
        {
            var mirror = evaluated.Evidence.RemoteSync;
            reason += $" No new pushed commit was observed on {mirror.FullRef}: {runnerReason}.";
            if (mirror.MirrorSha is not null || mirror.MirrorInspection is not null)
                reason += $" Runner mirror {task.RemoteWorktreePath} on '{task.RunnerId}' is at "
                    + $"{mirror.MirrorSha ?? "unknown"}, {mirror.MirrorRelation ?? "unknown"}, "
                    + $"dirty={mirror.MirrorDirty?.ToString().ToLowerInvariant() ?? "unknown"}; "
                    + $"inspection={mirror.MirrorInspection ?? "ok"}.";
        }
        task.FailureCode = AgentTaskFailureCode.CompletedWithoutProgress;
        return (AgentTaskStatus.Failed, AgentTaskReportEvidence.Marked, body, reason);
    }

    /// <summary>
    /// CARD-0159 S2 / CARD-0248 / CARD-0329: a closing verdict line settles immediately; an
    /// unmarked live session is nudged once; a second unmarked end after the delivered nudge
    /// (or a dead session, or a Check role) settles with the evidence class recorded. Returns
    /// null when the task was nudged and must NOT settle — including when the same boundary
    /// re-enters, the nudge has not been typed, a later boundary predates enqueue, or a
    /// text-less post-nudge boundary is still inside the response window.
    /// </summary>
    private async Task<(AgentTaskStatus Status, AgentTaskReportEvidence Evidence, string Body, string? FailureReason)?>
        ClassifyReportAsync(
            IServiceProvider services, IAgentTaskReplyStore db, AgentTask task, string body, string verdict,
            TurnOutcome turn, DateTime now, RemotePreparation remote, CancellationToken ct)
    {
        // CARD-0302: a Check reading is the deliverable. Classify the role before the generic
        // blocked/question arms so LOOKS STUCK + a `blocked` token (or a trailing `?`) cannot
        // mark the interpreter's own row Blocked. Do not parse LOOKS STUCK as English.
        if (task.Role == AgentTaskRole.Check)
            return ClassifyCheckReport(body, verdict);
        if (task.Role == AgentTaskRole.Distill)
            return ClassifyDistillReport(body, verdict);
        if (task.Role == AgentTaskRole.Diagnose)
            return ClassifyDiagnoseReport(body, verdict);

        // CARD-1472 D-3: a bare closing line on a task whose row already holds a substantive report
        // is not a new report. `done` asks once for the complete report through the existing bounded
        // nudge and, once that ask was answered with a bare token again (or the session is dead),
        // Blocks with the retained report; `blocked` and `failed` keep their verdict. The retained
        // body rides as the settled body, so SettleAsync changes no retained field. No English is
        // parsed and no earlier verdict is copied across attempts.
        if (IsTokenOnlyAfterRetainedReport(task, verdict, body))
        {
            var retained = task.Result!;
            if (verdict == "done")
            {
                var liveSession = task.AgentSessionId is Guid live && await IsSessionLiveAsync(db, live, ct);
                if (liveSession)
                {
                    if (task.ReportNudgedAt is null)
                    {
                        await NudgeForClosingLineAsync(services, db, task, turn, now, ct, retainedChars: retained.Length);
                        return null;
                    }
                    if (await NudgeStillOutstandingAsync(db, task, turn, now, ct))
                        return null;
                }
                return (AgentTaskStatus.Blocked, AgentTaskReportEvidence.Marked, retained, null);
            }
            if (verdict == "failed")
                return (AgentTaskStatus.Failed, AgentTaskReportEvidence.Marked, retained, "Delegate reported failed.");
            return (AgentTaskStatus.Blocked, AgentTaskReportEvidence.Marked, retained, null);
        }

        if (verdict == "done")
        {
            // CARD-0657 D-1: a correlated successful candidate prepares its runner checkout ONCE,
            // before the commit matcher and every file reader below it.
            // TryReadReportVerdict already removed the closing token. Earlier tokens are body text.
            var repair = task.Role == AgentTaskRole.Review && task.Stage == OrchestrationStage.Review
                && ReviewEvidence.TryParseStoredBody(body).Found
                ? await db.LatestActiveReviewAsync(task.Id, ct)
                : null;
            remote.Result = await PrepareRemoteAsync(services, task, ct, reviewEvidenceRepair:
                repair is { Source: StageOutcomeSource.Delegate, ReviewedSourceSha: null });
            if (StillWaitingForSync(task, remote.Result))
                return null;
            if (task.MayPushMaster != true
                && await TryClassifyCompletedWithoutProgressAsync(services, task, body, remote.Result, ct) is { } noProgress)
                return noProgress;
            if (await UnpublishedLandChildReasonAsync(services, db, task, ct) is { } unpublished)
            {
                remote.UnpublishedLandChild = true;
                return (AgentTaskStatus.Failed, AgentTaskReportEvidence.Marked, body, unpublished);
            }
            return (AgentTaskStatus.Succeeded, AgentTaskReportEvidence.Marked, body, null);
        }
        if (verdict == "blocked")
            return (AgentTaskStatus.Blocked, AgentTaskReportEvidence.Marked, body, null);
        if (verdict == "failed")
        {
            var reason = FirstLine(body);
            return (AgentTaskStatus.Failed, AgentTaskReportEvidence.Marked, body,
                string.IsNullOrWhiteSpace(reason) ? "Delegate reported failed." : reason);
        }

        if (LooksLikeAQuestion(body))
        {
            // CARD-1503: the question still Blocks, but on an attempt a Reply reopened it cannot
            // replace the retained marked report. Block with the retained report (the CARD-1486 S2
            // tuple); SettleAsync records the question on the Block and names it to the caller.
            if (RetainedReportStands(task))
                return (AgentTaskStatus.Blocked, AgentTaskReportEvidence.Marked, task.Result!, null);
            return (AgentTaskStatus.Blocked, AgentTaskReportEvidence.QuestionHeuristic, body, null);
        }

        var sessionLive = task.AgentSessionId is Guid sid && await IsSessionLiveAsync(db, sid, ct);
        if (sessionLive)
        {
            if (task.ReportNudgedAt is null)
            {
                await NudgeForClosingLineAsync(services, db, task, turn, now, ct);
                return null;
            }

            // CARD-0248: "asked once and it ended ANOTHER turn unmarked" — enforced literally.
            if (await NudgeStillOutstandingAsync(db, task, turn, now, ct))
                return null;
        }

        // CARD-1486 S2 (D-3): on an attempt a Reply reopened, an unmarked turn after the ask is not a
        // new report when the row holds a marked one. Block with the retained report instead of
        // publishing the acknowledgement as Succeeded; SettleAsync then changes no retained field.
        if (RetainedReportStands(task))
            return (AgentTaskStatus.Blocked, AgentTaskReportEvidence.Marked, task.Result!, null);

        var evidence = turn.FinalMessageMissing
            ? AgentTaskReportEvidence.FinalMessageMissing
            : AgentTaskReportEvidence.UnmarkedAfterNudge;

        // CARD-0657 D-1: the unmarked-success fallback is a successful candidate too, and a runner
        // task gets exactly the progress policy an explicit `done` gets: an unpushed claim or no
        // pushed movement fails as no-progress instead of settling Succeeded on a confirmed S.
        remote.Result = await PrepareRemoteAsync(services, task, ct);
        if (StillWaitingForSync(task, remote.Result))
            return null;
        if (task.MayPushMaster != true && remote.Result is { State: not RemoteSettlementSyncState.NotApplicable }
            && await TryClassifyCompletedWithoutProgressAsync(services, task, body, remote.Result, ct) is { } unmarkedNoProgress)
            return (unmarkedNoProgress.Status, evidence, unmarkedNoProgress.Body, unmarkedNoProgress.FailureReason);
        return (AgentTaskStatus.Succeeded, evidence, body, null);
    }

    /// <summary>
    /// CARD-0302: Check-role status is "did the interpreter finish a reading", never "what did it
    /// think of the delegate." <c>failed</c> is the interpreter saying it could not produce one.
    /// A <c>blocked</c> token is the wrong vocabulary (Exempt, not Marked) so surfaces that print
    /// <c>report=</c> do not claim a successful use of the generic contract.
    /// </summary>
    private static (AgentTaskStatus Status, AgentTaskReportEvidence Evidence, string Body, string? FailureReason)
        ClassifyCheckReport(string body, string verdict)
    {
        if (verdict == "failed")
        {
            var reason = FirstLine(body);
            return (AgentTaskStatus.Failed, AgentTaskReportEvidence.Marked, body,
                string.IsNullOrWhiteSpace(reason) ? "Delegate reported failed." : reason);
        }

        if (verdict == "done")
            return (AgentTaskStatus.Succeeded, AgentTaskReportEvidence.Marked, body, null);

        return (AgentTaskStatus.Succeeded, AgentTaskReportEvidence.Exempt, body, null);
    }

    /// <summary>
    /// CARD-0330: Distill-role status is "did the seat finish a distillation", never "what the
    /// source report said." Mirrors <see cref="ClassifyCheckReport"/>: <c>done</c> Succeeded/Marked,
    /// <c>failed</c> or empty Failed, anything else Succeeded/Exempt. A trailing <c>?</c> never
    /// Blocks — a Distill row asking the operator a question would stall the note that already
    /// queued.
    /// </summary>
    private static (AgentTaskStatus Status, AgentTaskReportEvidence Evidence, string Body, string? FailureReason)
        ClassifyDistillReport(string body, string verdict)
    {
        if (verdict == "failed" || string.IsNullOrWhiteSpace(body))
        {
            var reason = FirstLine(body);
            return (AgentTaskStatus.Failed, AgentTaskReportEvidence.Marked, body,
                string.IsNullOrWhiteSpace(reason) ? "Delegate reported failed." : reason);
        }

        if (verdict == "done")
            return (AgentTaskStatus.Succeeded, AgentTaskReportEvidence.Marked, body, null);

        return (AgentTaskStatus.Succeeded, AgentTaskReportEvidence.Exempt, body, null);
    }

    /// <summary>
    /// CARD-0352: Diagnose-role status is "did the seat finish an answer", never "what did it
    /// think of the work." Mirrors <see cref="ClassifyCheckReport"/>: <c>done</c> Succeeded/Marked,
    /// <c>failed</c> Failed, anything else Succeeded/Exempt. A trailing <c>?</c> never Blocks.
    /// </summary>
    private static (AgentTaskStatus Status, AgentTaskReportEvidence Evidence, string Body, string? FailureReason)
        ClassifyDiagnoseReport(string body, string verdict)
    {
        if (verdict == "failed")
        {
            var reason = FirstLine(body);
            return (AgentTaskStatus.Failed, AgentTaskReportEvidence.Marked, body,
                string.IsNullOrWhiteSpace(reason) ? "Delegate reported failed." : reason);
        }

        if (verdict == "done")
            return (AgentTaskStatus.Succeeded, AgentTaskReportEvidence.Marked, body, null);

        return (AgentTaskStatus.Succeeded, AgentTaskReportEvidence.Exempt, body, null);
    }

    /// <summary>
    /// Enqueue time and delivery-confirmation time of the recorded nudge row (CARD-0248 /
    /// CARD-0329). <see cref="NudgeFacts.CreatedAt"/> is the stable enqueue-order marker used
    /// by the postdate gate; <see cref="NudgeFacts.SentAt"/> is proof the ask was typed and
    /// the text-less response-window clock. Null when the id was never recorded or the row
    /// is gone — do not infer a nudge from body text or session ordering.
    /// </summary>
    private readonly record struct NudgeFacts(DateTime CreatedAt, DateTime? SentAt);

    private static async Task<NudgeFacts?> LoadNudgeFactsAsync(
        IAgentTaskReplyStore db, AgentTask task, CancellationToken ct)
    {
        if (task.ReportNudgeMessageId is not Guid messageId)
            return null;
        var row = await db.ReadNudgeTimesAsync(messageId, ct);
        if (row is null)
            return null;
        return new NudgeFacts(row.Value.CreatedAt, row.Value.SentAt);
    }

    /// <summary>
    /// CARD-1486 S1 (D-1). A Reply reopens the turn. A recorded closing-line ask that was never typed
    /// (no message id, a missing row, or a row that ended without <c>SentAt</c>, as CARD-1474's
    /// retirement or the waiting Block leaves it) can never be answered, so it would hold every later
    /// boundary as outstanding. Clearing it re-arms the one ask for the reopened turn. An ask that
    /// was typed, or a row not Canceled that can still be typed, keeps the one-ask bound.
    /// </summary>
    private async Task RearmNeverTypedClosingNudgeAsync(IAgentTaskReplyStore db, AgentTask task, CancellationToken ct)
    {
        // Nothing recorded, or a legacy ask (both CARD-0248 columns null) that already settles anyway.
        if (task.ReportNudgedAt is null || (task.ReportNudgedSequence is null && task.ReportNudgeMessageId is null))
            return;
        if (task.ReportNudgeMessageId is Guid messageId)
        {
            var row = await db.ReadQueueStatusAsync(messageId, ct);
            if (row is not null && (row.Value.SentAt is not null || row.Value.Status != QueuedMessageStatus.Canceled))
                return;
        }

        _logger.LogInformation(
            "Task {ShortId}: reply re-arms the never-typed closing-line ask {MessageId}",
            DelegationReportFormatter.Short(task.Id), task.ReportNudgeMessageId);
        task.ReportNudgedAt = null;
        task.ReportNudgedSequence = null;
        task.ReportNudgeMessageId = null;
    }

    private static string FirstLine(string text)
    {
        foreach (var line in text.ReplaceLineEndings("\n").Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length > 0)
                return trimmed;
        }
        return string.Empty;
    }

    private async Task<string> SessionLivenessAsync(IAgentTaskReplyStore db, Guid sessionId, CancellationToken ct)
    {
        if (!await IsSessionLiveAsync(db, sessionId, ct))
            return "ended";
        return await db.IsWorkingAsync(sessionId, ct) ? "live-working" : "live-idle";
    }

    private Task<bool> IsSessionLiveAsync(IAgentTaskReplyStore db, Guid sessionId, CancellationToken ct) =>
        db.SessionIsLiveAsync(sessionId, ct);

    /// <summary>
    /// CARD-1472/1486. True for a valid closing line whose body is empty or only this task's
    /// harness closing lines on a task whose row already holds a report: no retained field is replaced.
    /// </summary>
    internal static bool IsTokenOnlyAfterRetainedReport(AgentTask task, string verdict, string body) =>
        verdict.Length > 0 && DelegationReportFormatter.IsClosingLinesOnly(task.Id, body)
        && !string.IsNullOrWhiteSpace(task.Result);

    /// <summary>
    /// CARD-1486 D-4: <paramref name="text"/> is this task's closing line and nothing more, on a task
    /// whose row holds a report (<see cref="IsTokenOnlyAfterRetainedReport"/>).
    /// </summary>
    private static bool AddsNothingToRetainedReport(AgentTask task, string? text) =>
        DelegationReportFormatter.TryReadReportVerdict(task.Id, text, out var verdict, out var body)
        && IsTokenOnlyAfterRetainedReport(task, verdict, body);

    private static string RetainedReportStandsDetail(string verdict, int retainedChars) =>
        $"Turn ended with only the closing report line (verdict: {verdict}) and no report body; "
        + $"the retained report ({retainedChars:N0} characters) stands and was not replaced.";

    /// <summary>
    /// CARD-1486 D-3. A Reply reopened this attempt (Requeue clears <c>RepliedAtSequence</c>, so it
    /// is attempt-scoped) and the row holds a marked report. An unmarked turn then cannot replace it.
    /// </summary>
    internal static bool RetainedReportStands(AgentTask task) =>
        task.RepliedAtSequence is not null
        && task.ReportEvidence == AgentTaskReportEvidence.Marked
        && !string.IsNullOrWhiteSpace(task.Result);

    private static string UnmarkedAfterAskRetainedDetail(long? boundarySequence, int unmarkedChars, int retainedChars) =>
        $"Turn {(boundarySequence is long sequence ? $"#{sequence}" : "with no boundary identity")} ended unmarked "
        + $"({unmarkedChars:N0} characters) after the one closing-line ask; the retained report (marked, "
        + $"{retainedChars:N0} characters) stands and was not replaced. Read that turn in the transcript.";

    /// <summary>
    /// CARD-1503 (review A-1/A-3): counts the question, not the turn, and names it in the bounded
    /// one-line <c>asks:</c> form, since this line also reaches the caller as a warning.
    /// </summary>
    private static string UnmarkedQuestionRetainedDetail(long? boundarySequence, string turnBody, int retainedChars)
    {
        BlockedQuestion.TryExtract(turnBody, out var question, out _);
        return $"Turn {(boundarySequence is long sequence ? $"#{sequence}" : "with no boundary identity")} ended unmarked "
            + $"with a question ({question.Length:N0} characters) after the Reply; the retained report (marked, "
            + $"{retainedChars:N0} characters) stands and was not replaced. "
            + BlockedQuestion.AskedPrefix + BlockedNote.ExtractAsks(turnBody);
    }

    /// <summary>
    /// CARD-1503 (review D-1). A question asked after a Reply Blocks with the retained report, whose
    /// note the caller already holds. The contract is one caller note per settlement (CARD-0320 as
    /// amended by CARD-2074): its note identity is the report plus this settlement's Blocked event, so
    /// a replay of the same settlement is still one note, and the next genuine completion of the same
    /// report keeps its plain digest. Keyed (durable) notes are already one per settlement event and keep
    /// the plain digest the park and distillation identity checks read.
    /// </summary>
    private sealed record RetainedQuestionBlock(Guid SettlementEventId, string Question)
    {
        public string NoteDigest(string report) => CompletionNoteStamp.RetainedQuestionDigest(report, SettlementEventId);
    }

    /// <summary>
    /// CARD-0248 gates after the one closing-line ask, shared by the unmarked arm and the
    /// CARD-1472 token-only arm: true while the ask is undelivered, this boundary is the nudged
    /// one or predates the enqueue, or a text-less boundary is still inside the response window.
    /// Legacy carve-out: pre-CARD-0248 nudges with both new columns null skip these gates so
    /// in-flight nudges at deploy cannot strand. Decays to dead code later.
    /// </summary>
    private async Task<bool> NudgeStillOutstandingAsync(
        IAgentTaskReplyStore db, AgentTask task, TurnOutcome turn, DateTime now, CancellationToken ct)
    {
        var isLegacyNudge = task.ReportNudgedSequence is null && task.ReportNudgeMessageId is null;
        if (isLegacyNudge)
            return false;
        if (turn.Boundary is not { } boundary)
        {
            _logger.LogWarning(
                "Task {ShortId}: settle-anyway reached with no boundary identity — staying Working",
                DelegationReportFormatter.Short(task.Id));
            return true;
        }

        if (await LoadNudgeFactsAsync(db, task, ct) is not { SentAt: DateTime deliveredAt } nudge)
            return true; // the ask has not been delivered
        if (boundary.Sequence <= task.ReportNudgedSequence
            || boundary.CreatedAt <= nudge.CreatedAt)
            return true; // same boundary, or one that predates enqueue
        if (turn.FinalMessageMissing
            && now < deliveredAt + TimeSpan.FromSeconds(_settings.ReportNudgeResponseSeconds))
            return true; // text-less boundary: give the answer time to land
        return false;
    }

    /// <param name="retainedChars">CARD-1472: set when the turn carried only the closing line on a
    /// task with a retained report; the ask then names the retained report and demands the complete
    /// one, under the same one-ask bound.</param>
    private async Task NudgeForClosingLineAsync(
        IServiceProvider services, IAgentTaskReplyStore db, AgentTask task, TurnOutcome turn, DateTime now,
        CancellationToken ct, int? retainedChars = null)
    {
        if (task.AgentSessionId is not Guid sessionId)
            return;

        var shortId = DelegationReportFormatter.Short(task.Id);
        var done = DelegationReportFormatter.ReportToken(task.Id, "done");
        var body = retainedChars is int kept
            ? $"{DelegationReportFormatter.TaskMarker(task.Id)} Your turn ended with only the closing report line and no report. "
              + $"The report you sent before the reply ({kept:N0} characters) is retained, but a bare token cannot settle this task. "
              + "Send the COMPLETE final report now (outcome, files, counts, the `--- next stage ---` block), "
              + $"ending with `{done}` (or `blocked` / `failed`). If nothing changed, resend that report in full."
            : $"{DelegationReportFormatter.TaskMarker(task.Id)} Your turn ended without the closing report line. "
              + $"If the work is finished, send the report now, ending with `{done}` (or `blocked` / `failed`). "
              + "If it is not finished, continue.";

        turn.Boundary?.Expiry?.Dispose(); // The nudge enqueues on this same recipient.
        task.ReportNudgedAt = now;
        // Record the boundary first, before enqueue: if enqueue throws, the recorded nudge still
        // prevents a 5 s re-nudge storm. ReportNudgeMessageId stays null in that case, which
        // settle-anyway reads as "never delivered" (CARD-0248).
        if (turn.Boundary is { } boundary)
            task.ReportNudgedSequence = boundary.Sequence;
        task.ConcurrencyToken = Guid.NewGuid();
        db.AddEvent(NewEvent(
            task.Id, AgentTaskEventType.Warning,
            retainedChars is int retained
                ? $"Turn ended with only the closing report line; the retained report ({retained:N0} characters) stands — "
                  + $"asked once for the complete report ending with `[antiphon-report:{shortId} done|blocked|failed]`. "
                  + "The task stays Working."
                : "Turn ended without the closing report line — asked once for `[antiphon-report:"
                  + $"{shortId} done|blocked|failed]`. The task stays Working.",
            now));
        await db.SaveAsync(ct);

        var queue = services.GetRequiredService<SessionMessageQueueService>();
        Guid? createdId = null;
        try
        {
            await queue.EnqueueAsync(
                sessionId, body, MessageSendMode.WhenIdle, ct, QueuedMessageOrigin.Delegation,
                onCreated: id => createdId = id);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // CARD-0336: onCreated can fire before a later GetQueue/Publish throw. The row is
            // real; settle-anyway needs its id.
            _logger.LogWarning(
                ex, "Task {ShortId}: closing-line nudge enqueue failed after recording the ask", shortId);
        }

        try
        {
            // Isolated save so a caller's still-dirty tracker cannot swallow the id
            // (CARD-0319 leftover, CARD-0336).
            await StampNudgeRowAsync(db, task, createdId, now, turn.Boundary?.Sequence, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                ex, "Task {ShortId}: could not stamp ReportNudgeMessageId after the closing-line enqueue", shortId);
        }

        _logger.LogInformation(
            "Task {ShortId}: nudged once for the closing report line", shortId);

        await EnqueueParentWaitingNoteAsync(services, task, shortId, ct, tokenOnly: retainedChars is not null);
    }

    private Task StampNudgeRowAsync(
        IAgentTaskReplyStore callerDb, AgentTask task, Guid? createdId, DateTime now, long? boundarySequence,
        CancellationToken ct) =>
        callerDb.StampNudgeIsolatedAsync(task, createdId, now, boundarySequence, ct);

    /// <summary>
    /// CARD-0294 S3: the parent hears the wait at the first child-nudge (T+0), not only when
    /// the sweep Blocks five minutes later. Distinct ConversationKey so a wait-signal cannot
    /// batch into a sibling's completion note.
    /// </summary>
    private async Task EnqueueParentWaitingNoteAsync(
        IServiceProvider services, AgentTask task, string shortId, CancellationToken ct, bool tokenOnly = false)
    {
        if (task.ReplyTo != AgentTaskReplyTo.Session || task.ParentSessionId is not Guid parentSession)
            return;

        var done = DelegationReportFormatter.ReportToken(task.Id, "done");
        var body = tokenOnly
            ? $"[task {shortId} waiting] Child answered the reply with only the closing report line; its earlier report "
              + $"is retained; asked once for the complete report ending with `{done}` (or `blocked` / `failed`). "
              + "Reply after it Blocks, or Refine now."
            : $"[task {shortId} waiting] Child ended a turn without the closing report line; asked once for "
              + $"`{done}` (or `blocked` / `failed`). Session is idle. Reply after it Blocks, or Refine now.";
        if (!string.IsNullOrWhiteSpace(task.StandingAuthority))
            body += "\n" + BlockedNote.WaitingNoteAuthorityLine(task);
        try
        {
            var queue = services.GetRequiredService<SessionMessageQueueService>();
            await queue.EnqueueAsync(
                parentSession, body, MessageSendMode.WhenIdle, ct,
                QueuedMessageOrigin.Delegation, $"task-wait:{task.Id:N}",
                task.Id);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                ex, "Could not deliver task {ShortId} waiting note to parent session {SessionId}",
                shortId, parentSession);
        }
    }

    /// <summary>
    /// CARD-1474: a settled report makes the one closing-line ask, and the parent's waiting note
    /// for it, obsolete. Only rows bound to this task's recorded identity are touched, and only
    /// while still Pending and never typed, through the queue's under-lock re-check, so a write
    /// the flush has already claimed keeps its single owner. The nudge id and its Warning event
    /// stay on the record. Best-effort: a failure here never undoes the settlement.
    /// </summary>
    private async Task RetireObsoleteClosingNudgeAsync(
        IServiceProvider services, IAgentTaskReplyStore db, AgentTask task, CancellationToken ct)
    {
        if (services.GetService<SessionMessageQueueService>() is not { } queue)
            return;
        var shortId = DelegationReportFormatter.Short(task.Id);
        try
        {
            if (task.ReportNudgeMessageId is Guid nudgeId && task.AgentSessionId is Guid sessionId
                && await queue.CancelPendingIfUntypedAsync(sessionId, nudgeId, ct))
            {
                _logger.LogInformation(
                    "Task {ShortId}: settled report retired the never-typed closing-line nudge {MessageId}",
                    shortId, nudgeId);
            }

            if (task.ReplyTo != AgentTaskReplyTo.Session || task.ParentSessionId is not Guid parentSession)
                return;
            var waitKey = $"task-wait:{task.Id:N}";
            var waitNotes = await db.ListPendingWaitNotesAsync(parentSession, waitKey, task.Id, ct);
            foreach (var noteId in waitNotes)
            {
                if (await queue.CancelPendingIfUntypedAsync(parentSession, noteId, ct))
                {
                    _logger.LogInformation(
                        "Task {ShortId}: settled report retired the parent's waiting note {MessageId}",
                        shortId, noteId);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Task {ShortId}: could not retire the obsolete closing-line nudge", shortId);
        }
    }

    /// <summary>
    /// CARD-0294 S1: the one closing-line nudge was issued and the session stayed idle on that
    /// same unmarked boundary past <see cref="DelegationSettings.UnmarkedWaitingMinutes"/>.
    /// Blocks; does not Succeed. Does not go through <see cref="OnTurnEndAsync"/> — that
    /// method's same-boundary gate would no-op or, on a later boundary, settle-anyway.
    /// </summary>
    public async Task BlockUnmarkedWaitingAsync(Guid sessionId, CancellationToken ct)
    {
        if (_settings.UnmarkedWaitingMinutes <= 0)
            return;

        await using var scope = _scopeFactory.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<IAgentTaskReplyStore>();

        var task = await db.FindOpenTaskForSessionTrackedAsync(sessionId, ct);
        if (task is null || AgentTaskRoles.IsSpecialist(task.Role))
            return;
        if (task.ReportNudgedAt is not DateTime nudgedAt)
            return;

        var now = UtcNow();
        if (now - nudgedAt < TimeSpan.FromMinutes(_settings.UnmarkedWaitingMinutes))
            return;
        if (await db.IsWorkingAsync(sessionId, ct))
            return;

        // CARD-1486 S3 (D-4): only this attempt's answers stop the deadline. The report a Reply
        // reopened predates RepliedAtSequence, and a turn that adds nothing to a retained report
        // (the CARD-1472 token-only predicate) is not an answer to the ask either.
        var tokenTexts = await db.ListReportTokenTextsAsync(sessionId, task.RepliedAtSequence, ct);
        if (tokenTexts.Any(text => DelegationReportFormatter.TryFindReportToken(task.Id, text, out _)
                && !AddsNothingToRetainedReport(task, text)))
            return;

        using var expiry = new AnswerExpiry();
        var turn = await ExtractMarkedTurnAsync(services, db, sessionId, task, expiry, ct);
        if (turn.Interrupted is not null
            || turn.ApiErrorStub is not null
            || turn.DeferredForFinalMessage
            || turn.UncorrelatedReport
            || turn.PreReplyBoundary)
            return;
        if (turn.Report is null && turn.Boundary is null)
            return;
        if (task.ReportNudgedSequence is long nudgedSeq
            && turn.Boundary is { } boundary
            && boundary.Sequence != nudgedSeq)
            return;

        // CARD-1486 S3 (D-4): the waiting turn cannot replace a report that stands. The Block keeps
        // the retained Result and evidence class. It is a new settlement, so the caller gets exactly
        // one note for it, carrying the retained report: one note per settlement (CARD-0320 drops
        // only a same-settlement re-enqueue; CARD-2074).
        var keepRetained = RetainedReportStands(task) || AddsNothingToRetainedReport(task, turn.Report);
        var body = keepRetained ? task.Result! : turn.Report ?? string.Empty;
        var shortId = DelegationReportFormatter.Short(task.Id);
        task.Status = AgentTaskStatus.Blocked;
        if (!keepRetained)
        {
            task.ReportEvidence = AgentTaskReportEvidence.UnmarkedWaiting;
            task.Result = body;
        }
        task.CompletedAt = now;
        task.ConcurrencyToken = Guid.NewGuid();
        var settlementEvent = NewEvent(
            task.Id, AgentTaskEventType.Blocked,
            keepRetained
                ? "Turn ended without a new report after the one closing-line ask and the session stayed idle; "
                  + $"the retained report ({body.Length:N0} characters) stands and was not replaced. Waiting on a human."
                : "Turn ended without `[antiphon-report:…]`; asked once and the session stayed idle. Waiting on a human.",
            now);
        db.AddEvent(settlementEvent);
        if (!keepRetained)
            task.CompletionProgressEvidenceJson = TaskProgressJson.RecordReportSettlement(task.CompletionProgressEvidenceJson,
                new(task.Attempt, settlementEvent.Id, null, null, AgentTaskReportEvidence.UnmarkedWaiting));
        using (await SettleRefinementsAsync(services, db, task, turn.Boundary, now, ct))
            await db.SaveAsync(ct);

        if (task.ReportNudgeMessageId is Guid nudgeId)
        {
            try
            {
                var queue = services.GetRequiredService<SessionMessageQueueService>();
                await queue.CancelAsync(sessionId, nudgeId, ct);
            }
            catch (Exception ex) when (ex is NotFoundException or ConflictException)
            {
                _logger.LogDebug(
                    ex, "Task {ShortId}: closing-line nudge {MessageId} was already gone at Block",
                    shortId, nudgeId);
            }
        }

        var (gitHeader, _) = await TryDescribeGitAsync(services, db, task, body, now, ct);
        await db.SaveAsync(ct);

        _logger.LogInformation(
            "Task {ShortId} blocked after {Minutes}m idle past the closing-line nudge (retained report kept: {KeptRetained})",
            shortId, _settings.UnmarkedWaitingMinutes, keepRetained);

        await DeliverToParentAsync(task, body, ct, git: gitHeader);
        await PublishAsync(task, ct);
    }

    private static string DescribeReported(
        int chars, TurnOutcome turn, AgentTaskReportEvidence evidence, string? markedVerdict)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append("Delegate reported ").Append(chars.ToString("N0")).Append(" characters");
        if (turn.NarrationDiscardedChars > 0)
        {
            sb.Append(" (final message; ")
              .Append(turn.NarrationDiscardedChars.ToString("N0"))
              .Append(" characters of mid-turn narration not included)");
        }

        if (evidence == AgentTaskReportEvidence.Marked && markedVerdict is { Length: > 0 })
            sb.Append(" (verdict: ").Append(markedVerdict).Append(").");
        else if (evidence == AgentTaskReportEvidence.UnmarkedAfterNudge)
            sb.Append(" (no closing line; settled after one nudge).");
        else
            sb.Append('.');
        return sb.ToString();
    }

    private static string? ReportEvidenceHeader(AgentTaskReportEvidence evidence) => evidence switch
    {
        AgentTaskReportEvidence.Marked => "marked",
        AgentTaskReportEvidence.UnmarkedAfterNudge
            or AgentTaskReportEvidence.QuestionHeuristic
            or AgentTaskReportEvidence.FinalMessageMissing
            or AgentTaskReportEvidence.UnmarkedWaiting => "unmarked",
        AgentTaskReportEvidence.Exempt => "exempt",
        _ => null,
    };

    private sealed record CommitOnSettleNote(string Header, string? Warning, bool Durable = false);

    private async Task<CommitOnSettleNote?> TryCommitOnSettleAsync(
        IServiceProvider services, IAgentTaskReplyStore db, AgentTask task, string report, DateTime now,
        CancellationToken ct)
    {
        if (!CommitOnSettleEligibility.IsEligible(task))
            return null;

        var repo = task.RepoPath!;
        var git = services.GetService<IGitWorkspace>();
        var gated = services.GetService<GatedCommitService>();
        if (git is null || gated is null)
            return null;

        // Recover past mutation before inspecting the current checkout. A failed inspection
        // after a failed settlement save cannot turn a completed commit into "landed"/refused.
        var settlement = DelegationNoteDigest.Compute(
            $"{task.Id:D}|{task.AgentSessionId:D}|{task.DispatchedAt:O}|{report}");
        var recoveryEvents = await db.ListCommitRecoveryEventsAsync(task.Id, ct);
        // CARD-0547 D-1: one rule decides; an abandoned obligation is invisible to a later settle.
        var recoveryStarted = CommitRecoveryObligations.Unresolved(recoveryEvents, task.Id)
            .Any(p => p.Settlement == settlement);
        var nothingToCommit = recoveryEvents.Any(e => e.Type == AgentTaskEventType.CommitRecoveryStarted
            && e.Detail == settlement && recoveryEvents.Any(resolved =>
                resolved.Type == AgentTaskEventType.CommitRecoveryNotNeeded
                && resolved.Detail == $"{e.Id:D} {GatedCommitOutcome.NothingToCommit}"));
        var existing = await git.FindSettlementCommitsAsync(repo, task.Id, settlement, ct);
        var repository = await git.InspectRepositoryAsync(repo, ct);
        // Only a task with no prior mutation obligation can be classified as non-Git.
        // Failed history has no items too; losing .git cannot erase a durable attempt.
        if (!recoveryStarted && repository == RepositoryInspection.NotWorktree
            && existing.Items.Count == 0)
            return null;
        // CARD-0527 D-2: the durable obligation (or a commit already found for this settlement) is
        // the only evidence that a commit may exist. Without it, no inspection failure holds the
        // task: holding re-hands the boundary once a sweep, forever, and no commit can be lost.
        var holds = recoveryStarted || existing.Items.Count > 0;
        // A successful empty reachable-history search is not proof that an attempted
        // mutation did nothing. Only a durable, explicitly known no-commit result clears it.
        if (!existing.Succeeded || existing.Items.Count > 1 || recoveryStarted && existing.Items.Count == 0)
        {
            if (holds)
                throw new ServiceUnavailableException("Settlement recovery requires one exact identity; inspect git history.",
                    "settlement_recovery_unavailable");
            // A resolved no-commit obligation IS the durable, explicitly known result the comment
            // above demands, so it falls through to the ordinary no-commit note as if the search
            // had succeeded empty. Everything else degrades to an honest uncommitted note.
            if (!nothingToCommit)
                return await CommitSkippedNoteAsync(db, git, task, repo, "history search", existing.Error, now, ct);
        }

        if (repository != RepositoryInspection.Worktree)
        {
            if (holds)
                throw new ServiceUnavailableException("Settlement repository inspection is unavailable.",
                    "settlement_recovery_unavailable");
            return await CommitSkippedNoteAsync(db, git, task, repo, "repository inspection", null, now, ct);
        }

        var dirty = await git.TryGetChangesAsync(repo, ct);
        if (!dirty.Succeeded)
        {
            if (holds)
                throw new ServiceUnavailableException("The settlement commit exists; residual status is not yet available.",
                    "settlement_recovery_unavailable");
            return new("commit refused: status inspection unavailable", "Git status could not be inspected; no commit attempted.");
        }
        var dirtyPaths = SettlementDirtyPaths(dirty.Items);

        if (existing.Items.Count == 1)
        {
            var sha = existing.Items[0];
            var inspection = await gated.InspectCommittedFilesAsync(repo, sha, recoveryStarted, ct);
            if (!inspection.Succeeded || inspection.Items.Count == 0)
                throw new ServiceUnavailableException("The settlement commit exists; its paths are not yet available.",
                    "settlement_recovery_unavailable");
            var existingFiles = inspection.Items;
            RecordCommitted(db, task, sha[..7], existingFiles, now);
            var remaining = dirtyPaths.Length == 0 ? null
                : $"{dirtyPaths.Length} dirty path(s) remain after recovered settlement, left as found: {string.Join(", ", dirtyPaths)}. Inspect before committing.";
            return new($"committed:{sha[..7]} ({existingFiles.Count} files)"
                + (remaining is null ? "" : $"; {dirtyPaths.Length} dirty path(s) left as found"), remaining);
        }

        if (nothingToCommit)
            return NoCommitNeededNote(dirtyPaths);

        bool? projectValue = null;
        if (task.ProjectId is Guid pid)
        {
            projectValue = await db.ReadProjectCommitOnSettleAsync(pid, ct);
        }

        var effective = CommitOnSettlePolicyResolver.Resolve(
            task.CommitOnSettle, projectValue, _settings.CommitOnSettle);

        if (effective == CommitOnSettleEffective.Off)
        {
            if (dirtyPaths.Length == 0)
                return null;
            if (task.CommitOnSettle == CommitOnSettlePolicy.Never)
            {
                return new CommitOnSettleNote(
                    $"uncommitted:{dirtyPaths.Length} (no-commit)",
                    $"{dirtyPaths.Length} file(s) left uncommitted as requested (--no-commit).");
            }

            var offWarning =
                $"The report names {dirtyPaths.Length} file(s) that are still uncommitted in the shared checkout "
                + "— the work has not landed. Commit before building on it.";
            db.AddEvent(NewEvent(
                task.Id, AgentTaskEventType.Warning,
                $"Report names {dirtyPaths.Length} file(s) still uncommitted in the shared checkout: "
                + string.Join(", ", dirtyPaths.Take(20)) + ".",
                now));
            return new CommitOnSettleNote(
                $"uncommitted:{dirtyPaths.Length} (commit-on-settle off)", offWarning);
        }

        if (dirtyPaths.Length == 0)
            return null;

        if (effective == CommitOnSettleEffective.AgentOnly)
        {
            return await SpawnCommitChildAsync(
                services, db, task, dirtyPaths, "agent-policy", now, ct)
                ?? CapNote(dirtyPaths.Length);
        }

        var files = services.GetService<AgentFilesService>();
        var edited = files is null || task.AgentSessionId is not Guid sessionId
            ? Array.Empty<string>()
            : await files.GetEditedPathsAsync(sessionId, repo, task.DispatchedAt, ct);
        var reported = ExtractReportedRepositoryPaths(report, repo);
        var footprint = dirtyPaths
            .Where(p => edited.Contains(p, StringComparer.OrdinalIgnoreCase)
                || reported.Contains(p, StringComparer.OrdinalIgnoreCase))
            .ToArray();

        if (footprint.Length == 0)
        {
            return await SpawnCommitChildAsync(
                services, db, task, dirtyPaths, "unattributable", now, ct)
                ?? CapNote(dirtyPaths.Length);
        }

        var subject = ClampSubject($"task {DelegationReportFormatter.Short(task.Id)}: {task.Title}");
        var firstLine = report.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault() ?? "";
        if (firstLine.Length > 500)
            firstLine = firstLine[..500];
        var message = subject + "\n\n" + firstLine;
        if (task.CardId is Guid cardId)
        {
            var identifier = await db.ReadCardIdentifierAsync(cardId, ct);
            if (!string.IsNullOrWhiteSpace(identifier))
                message += $"\n\nCard: {identifier}";
        }

        var trailers = new (string Key, string Value)[]
        {
            ("antiphon", "true"),
            ("antiphon-task", task.Id.ToString("D")),
            ("antiphon-commit", "gated"),
            ("antiphon-settlement", settlement),
        };

        var recoveryAttempt = NewEvent(task.Id, AgentTaskEventType.CommitRecoveryStarted, settlement, now);
        if (!recoveryStarted)
        {
            // An independent context saves ONLY the recovery obligation. The outer context
            // already tracks settlement; saving it here would publish completion before Git.
            await using var recoveryScope = services.CreateAsyncScope();
            var recoveryDb = recoveryScope.ServiceProvider.GetRequiredService<IAgentTaskReplyStore>();
            recoveryDb.AddEvent(recoveryAttempt);
            await recoveryDb.SaveAsync(ct);
        }

        var result = await gated.CommitAsync(repo, footprint, message, trailers, ct);
        if (result.Outcome is GatedCommitOutcome.NothingToCommit or GatedCommitOutcome.IgnoreRulesChanged
            or GatedCommitOutcome.IgnoredPathStaged or GatedCommitOutcome.RepositoryBusy)
        {
            // Persist this evidence independently too: a failed terminal save must not
            // leave a known no-op looking like an interrupted mutation on the next sweep.
            await using var recoveryScope = services.CreateAsyncScope();
            var recoveryDb = recoveryScope.ServiceProvider.GetRequiredService<IAgentTaskReplyStore>();
            recoveryDb.AddEvent(NewEvent(task.Id, AgentTaskEventType.CommitRecoveryNotNeeded,
                $"{recoveryAttempt.Id:D} {result.Outcome}", now));
            await recoveryDb.SaveAsync(ct);
        }
        else if (result.Outcome == GatedCommitOutcome.CommitFailed)
        {
            // CARD-0547 D-2: CommitFailed can come back from a torn-down git process, so it
            // resolves the obligation only after the history search proves no commit exists.
            // A found commit or a failed search leaves it open for the re-hand to recover.
            var absent = await git.FindSettlementCommitsAsync(repo, task.Id, settlement, ct);
            if (absent.Succeeded && absent.Items.Count == 0)
            {
                await using var recoveryScope = services.CreateAsyncScope();
                var recoveryDb = recoveryScope.ServiceProvider.GetRequiredService<IAgentTaskReplyStore>();
                recoveryDb.AddEvent(NewEvent(task.Id, AgentTaskEventType.CommitRecoveryNotNeeded,
                    $"{recoveryAttempt.Id:D} {result.Outcome}", now));
                await recoveryDb.SaveAsync(ct);
            }
        }
        if (result.Outcome == GatedCommitOutcome.NothingToCommit)
        {
            var remaining = await git.TryGetChangesAsync(repo, ct);
            if (!remaining.Succeeded)
            {
                if (holds)
                    throw new ServiceUnavailableException("No commit was needed; residual status is not yet available.",
                        "settlement_recovery_unavailable");
                // CARD-0527 D-2: the gate already recorded CommitRecoveryNotNeeded, so there is no
                // obligation to recover; not Durable, because nothing was committed.
                return new("no commit needed (status inspection unavailable)",
                    "The gate found nothing to commit for the task's footprint; residual dirty paths could not be inspected.");
            }
            var remainingPaths = SettlementDirtyPaths(remaining.Items);
            return NoCommitNeededNote(remainingPaths);
        }
        if (result.Outcome == GatedCommitOutcome.Committed && result.Sha is { } shaCommitted)
        {
            var sha7 = shaCommitted.Length >= 7 ? shaCommitted[..7] : shaCommitted;
            RecordCommitted(db, task, sha7, result.Files, now);
            var leftover = dirtyPaths.Count(p => !footprint.Contains(p, StringComparer.Ordinal));
            var header = leftover > 0
                ? $"committed:{sha7} ({result.Files.Count} files); {leftover} other dirty path(s) left as found"
                : $"committed:{sha7} ({result.Files.Count} files)";
            return new CommitOnSettleNote(header, null);
        }

        var reason = result.Outcome switch
        {
            GatedCommitOutcome.IgnoreRulesChanged => "ignore-rules-changed",
            GatedCommitOutcome.IgnoredPathStaged => "ignored-path-staged",
            GatedCommitOutcome.RepositoryBusy => "repository-busy",
            GatedCommitOutcome.CommitFailed => "commit-failed",
            _ => "unattributable",
        };
        db.AddEvent(NewEvent(
            task.Id, AgentTaskEventType.Warning,
            $"{result.Outcome}: {string.Join(", ", result.Refusals.Select(r => r.Path))}"
            + (string.IsNullOrWhiteSpace(result.Stderr) ? "" : " " + result.Stderr),
            now));

        var child = await SpawnCommitChildAsync(services, db, task, dirtyPaths, reason, now, ct, result.Stderr);
        if (child is not null)
            return child;

        var refused = result.Outcome == GatedCommitOutcome.IgnoreRulesChanged
            ? $"commit refused: ignore rules changed ({string.Join(", ", result.Refusals.Select(r => r.Path))})"
            : $"commit refused: {reason}";
        var warning = result.Refusals.Count > 0
            ? string.Join(", ", result.Refusals.Select(r => r.Path))
            : result.Stderr;
        return new CommitOnSettleNote(refused, warning);
    }

    /// <summary>
    /// CARD-0527 D-2: an obligation-free settlement whose git inspection failed. No commit can be
    /// lost here, so the task settles once with an honest note instead of re-handing the boundary
    /// forever. No commit is attempted and no Commit-role child is spawned: git has just failed in
    /// this checkout and the child would run the same git under the same load.
    /// </summary>
    private async Task<CommitOnSettleNote?> CommitSkippedNoteAsync(
        IAgentTaskReplyStore db, IGitWorkspace git, AgentTask task, string repo,
        string what, string? error, DateTime now, CancellationToken ct)
    {
        var dirty = await git.TryGetChangesAsync(repo, ct);
        if (!dirty.Succeeded)
            return new("commit refused: status inspection unavailable", "Git status could not be inspected; no commit attempted.");
        var dirtyPaths = SettlementDirtyPaths(dirty.Items);
        // Nothing attributable is dirty: the hook would have done nothing even when git worked.
        if (dirtyPaths.Length == 0) return null;

        var because = string.IsNullOrWhiteSpace(error) ? $"{what} unavailable" : $"{what} unavailable ({error!.Trim()})";
        // Same prefix as the commit-on-settle Off arm so the per-day log metric keeps counting.
        db.AddEvent(NewEvent(
            task.Id, AgentTaskEventType.Warning,
            $"Report names {dirtyPaths.Length} file(s) still uncommitted in the shared checkout: "
            + string.Join(", ", dirtyPaths.Take(20)) + $". Commit-on-settle skipped: {because}.",
            now));
        _logger.LogWarning(
            "Commit-on-settle skipped for task {TaskId} in {Repo}: {What} unavailable ({Error}); {Count} file(s) left uncommitted.",
            task.Id, repo, what, error ?? "no detail", dirtyPaths.Length);
        return new CommitOnSettleNote(
            $"uncommitted:{dirtyPaths.Length} ({what} unavailable)",
            $"The report names {dirtyPaths.Length} file(s) that are still uncommitted in the shared checkout "
            + $"\u2014 the work has not landed. Commit-on-settle was skipped because the {because}; no commit was "
            + "attempted. Commit before building on it.");
    }

    private static CommitOnSettleNote NoCommitNeededNote(string[] remainingPaths) =>
        remainingPaths.Length == 0 ? new("landed", null, Durable: true)
            : new($"uncommitted:{remainingPaths.Length} (selected changes reverted)",
                $"No selected changes remain to commit. Other dirty paths left as found: {string.Join(", ", remainingPaths)}.", Durable: true);

    private static string[] SettlementDirtyPaths(IReadOnlyList<GitChange> changes) => changes
        .SelectMany(c => c.OldPath is null ? new[] { c.Path } : new[] { c.Path, c.OldPath })
        .Select(p => p.Replace('\\', '/'))
        .Where(p => !p.Equals(".antiphon", StringComparison.OrdinalIgnoreCase)
            && !p.StartsWith(".antiphon/", StringComparison.OrdinalIgnoreCase))
        .Distinct(StringComparer.Ordinal).ToArray();

    private static void RecordCommitted(
        IAgentTaskReplyStore db, AgentTask task, string sha7, IReadOnlyList<string> files, DateTime now)
    {
        if (db.HasTrackedCommittedEvent(task.Id))
            return;
        db.AddEvent(NewEvent(
            task.Id, AgentTaskEventType.Committed, CommittedDetail(sha7, files), now));
    }

    // CARD-1710: a settlement commit can carry any number of files; the list is the bounded summary.
    internal static string CommittedDetail(string sha7, IReadOnlyList<string> files) =>
        $"{sha7} {AgentTaskLandingProtocol.ConflictFileSummary(files)}";

    private async Task<CommitOnSettleNote?> SpawnCommitChildAsync(
        IServiceProvider services, IAgentTaskReplyStore db, AgentTask task, IReadOnlyList<string> dirtyPaths,
        string reason, DateTime now, CancellationToken ct, string? stderr = null)
    {
        var tasks = services.GetService<AgentTaskService>();
        if (tasks is null)
            return null;

        var git = services.GetRequiredService<IGitWorkspace>();
        var head = await git.HeadShaAsync(task.RepoPath!, ct);
        var child = await tasks.CreateCommitTaskAsync(task, reason, dirtyPaths, head, stderr, ct);
        if (child is null)
            return null;
        return new CommitOnSettleNote(
            $"uncommitted:{dirtyPaths.Count} → commit task {DelegationReportFormatter.Short(child.Id)}",
            null);
    }

    private static CommitOnSettleNote CapNote(int dirty) =>
        new(
            $"uncommitted:{dirty} (commit task not spawned: run at task cap)",
            $"The report names {dirty} file(s) that are still uncommitted in the shared checkout "
            + "— the work has not landed. Commit before building on it.");

    private static string ClampSubject(string value) =>
        value.Length <= 72 ? value : value[..71] + "…";

    private async Task<string?> AuditCommitChildAsync(
        IServiceProvider services, IAgentTaskReplyStore db, AgentTask task, DateTime now, CancellationToken ct)
    {
        if (task.CommitBaselineSha is null || string.IsNullOrWhiteSpace(task.RepoPath))
            return null;
        var git = services.GetService<IGitWorkspace>();
        if (git is null)
            return null;

        var lines = new List<string>();
        var history = await git.TryListShasBetweenAsync(task.RepoPath, task.CommitBaselineSha, "HEAD", ct);
        if (!history.Succeeded)
        {
            var unavailable = "commit audit unavailable: " + history.Error;
            db.AddEvent(NewEvent(task.Id, AgentTaskEventType.Warning, unavailable, now));
            lines.Add(unavailable);
        }
        foreach (var sha in history.Items)
        {
            var sha7 = sha.Length >= 7 ? sha[..7] : sha;
            var paths = await git.TryDiffTreePathsAsync(task.RepoPath, sha, ct);
            var ignored = paths.Succeeded
                ? await git.CheckIgnoredAsync(task.RepoPath, paths.Items, ct)
                : new GitStrictList<GitIgnoreMatch>(false, [], paths.ExitCode, paths.Error);
            if (!ignored.Succeeded)
            {
                var unavailable = $"commit {sha7} audit unavailable: {ignored.Error}";
                db.AddEvent(NewEvent(task.Id, AgentTaskEventType.Warning, unavailable, now));
                lines.Add(unavailable);
            }
            if (ignored.Items.Count > 0)
            {
                var names = string.Join(", ", ignored.Items.Select(m => m.Path));
                var revert = $"REVERT commit {sha7}: it contains ignored path(s) {names}";
                db.AddEvent(NewEvent(task.Id, AgentTaskEventType.Warning, revert, now));
                db.AddIncident(new AgentIncident
                {
                    Id = Guid.NewGuid(),
                    AgentId = task.AgentId,
                    SessionId = task.AgentSessionId,
                    Kind = AgentIncidentKind.DelegateCommitAudit,
                    Severity = AlertSeverity.Warning,
                    Message = revert,
                    CreatedAt = now,
                });
                lines.Add(revert);
            }

            // Git's trailer parser decides, so every configured separator spelling is accepted
            // and body prose mentioning the trailer is not.
            var trailers = await git.ReadTrailersAsync(task.RepoPath, sha, ct);
            if (!trailers.Succeeded)
            {
                var unavailable = $"commit {sha7} audit unavailable: {trailers.Error?.Trim()}";
                db.AddEvent(NewEvent(task.Id, AgentTaskEventType.Warning, unavailable, now));
                lines.Add(unavailable);
            }
            else if (!GitTrailers.HasExactTrailer(trailers.Items, "antiphon-commit", "gated"))
            {
                var outside = $"commit {sha7} was made outside the gate";
                db.AddEvent(NewEvent(task.Id, AgentTaskEventType.Warning, outside, now));
                lines.Add(outside);
            }
        }

        UpstreamSnapshot? baseline = null;
        try { baseline = JsonSerializer.Deserialize<UpstreamSnapshot>(task.CommitUpstreamBaselineJson ?? "null"); }
        catch (JsonException) { }
        var upstream = await git.InspectUpstreamAsync(task.RepoPath, ct);
        string? upstreamWarning = baseline?.Succeeded != true || !upstream.Succeeded
            ? "upstream audit unavailable: a valid independent baseline and current inspection are required"
            : baseline.Ref != upstream.Ref
                ? $"upstream configuration changed: {baseline.Ref ?? "none"} -> {upstream.Ref ?? "none"}; child action is unproven"
                : baseline.Sha != upstream.Sha
                    ? $"upstream moved: {upstream.Ref} now {upstream.Sha?[..7]}; child action is unproven"
                    : null;
        if (upstreamWarning is not null)
        {
            db.AddEvent(NewEvent(task.Id, AgentTaskEventType.Warning, upstreamWarning, now));
            lines.Add(upstreamWarning);
        }

        return lines.Count == 0 ? null : string.Join("\n", lines);
    }

    private async Task<(string? Header, string? Warning)> TryDescribeGitAsync(
        IServiceProvider services, IAgentTaskReplyStore db, AgentTask task, string report, DateTime now,
        CancellationToken ct, RemoteSettlementSyncResult? prepared = null)
    {
        try
        {
            var git = services.GetService<IGitWorkspace>();
            if (git is null)
                return (null, null);

            if (task.Workspace is WorkspaceMode.Shared or WorkspaceMode.ReadOnly)
            {
                var repository = task.RepoPath ?? task.WorkingDirectory;
                if (string.IsNullOrWhiteSpace(repository) || !Directory.Exists(repository))
                    return ("unattributable", null);

                var reportedPaths = ExtractReportedRepositoryPaths(report, repository);
                if (reportedPaths.Count == 0)
                    return ("unattributable", null);

                var dirtyPaths = await git.GetDirtyPathsAsync(repository, reportedPaths, ct);
                if (dirtyPaths is null)
                    return ("unattributable", null);
                if (dirtyPaths.Count == 0)
                    return ("landed", null);

                // CARD-1710: a reported directory can name any number of dirty paths.
                var detail = $"Report names {dirtyPaths.Count} file(s) still uncommitted in the shared checkout: "
                    + AgentTaskLandingProtocol.ConflictFileSummary(dirtyPaths) + ".";
                var sharedWarning =
                    $"The report names {dirtyPaths.Count} file(s) that are still uncommitted in the shared checkout "
                    + "— the work has not landed. Commit before building on it.";
                db.AddEvent(NewEvent(task.Id, AgentTaskEventType.Warning, detail, now));
                return ($"uncommitted:{dirtyPaths.Count}", sharedWarning);
            }

            var directory = task.DesktopWorkspaceKind == DesktopWorkspaceKind.RefOnly ? task.RepoPath
                : task.WorktreePath is { Length: > 0 } wt && Directory.Exists(wt)
                ? wt
                : task.RepoPath ?? task.WorkingDirectory;
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
                return (DelegationGitFacts.ResolveBase(task) is null ? "base unknown" : null, null);

            var gitBase = DelegationGitFacts.ResolveBase(task);
            if (string.IsNullOrWhiteSpace(gitBase))
                return ("base unknown", null);

            // CARD-0657 D-4. A runner task counts B..S of the prepared commit, never whatever HEAD
            // (or master) happens to name after a sync that did not confirm the checkout.
            var rangeEnd = "HEAD";
            if (task.DesktopWorkspaceKind == DesktopWorkspaceKind.RefOnly)
            {
                var source = await RefOnlyCommittedSource.ResolveAsync(new TaskWorkspaceContextResolver(db.WorkspaceContexts, db.UnitOfWork, db.RowLocks), git, task, ct);
                if (source is null) return ("base unknown", null);
                gitBase = source.BaselineSha;
                rangeEnd = source.Sha;
            }
            else if (prepared is not null && prepared.State != RemoteSettlementSyncState.NotApplicable)
            {
                if (await PendingLocalTipAsync(services, task, prepared, ct) is { } pendingTip)
                    rangeEnd = pendingTip;
                else if (!prepared.Confirmed)
                    return ("base unknown", null);
                else
                    rangeEnd = prepared.DesktopAfterSha!;
            }

            var (commits, files) = await git.CountRangeAsync(directory, gitBase, rangeEnd, ct);
            if (commits is null)
                return ("base unknown", null);

            var header = DelegationGitFacts.FormatHeader(commits.Value, files ?? 0);
            string? warning = null;
            if (task.Status == AgentTaskStatus.Succeeded
                && task.Workspace == WorkspaceMode.Worktree
                && DelegationGitFacts.IsCodeProducing(task.Role)
                && commits.Value == 0
                && !DelegationGitFacts.MentionsNoChanges(report))
            {
                var branch = task.WorktreeBranch ?? "the task branch";
                warning =
                    $"This Worktree task in a code role produced no commits on `{branch}`. Verify before merging.";
                db.AddEvent(NewEvent(task.Id, AgentTaskEventType.Warning, warning, now));
            }

            return (header, warning);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                ex, "Could not gather git facts for task {ShortId}",
                DelegationReportFormatter.Short(task.Id));
            return (null, null);
        }
    }

    private static readonly Regex ReportedBacktickPathPattern = new(
        "`(?<path>[^`\\r\\n]+)`", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex ReportedWindowsPathPattern = new(
        "(?<![A-Za-z0-9])(?<path>[A-Za-z]:[\\\\/][^\\s`\\\"'<>|]+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // Leading slash, slash-separated body, and an extension. The lookbehind rejects a letter,
    // digit, '_', '.', ':', or '/' so a URL (https://host/a.md) and a glued token do not match.
    private static readonly Regex ReportedPosixAbsolutePathPattern = new(
        "(?<![A-Za-z0-9_.:/])(?<path>/(?:[^\\s`\\\"'<>|/]+/)*[^\\s`\\\"'<>|/]+\\.[A-Za-z0-9]+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex ReportedRelativePathPattern = new(
        "(?<![A-Za-z0-9_.-])(?<path>(?:[A-Za-z0-9_.-]+/)+[A-Za-z0-9_.-]+\\.[A-Za-z0-9]+)(?![A-Za-z0-9_.-])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// Paths the delegate named in its own report, normalized to repo-relative forward-slash form.
    /// This is intentionally a small mechanical extractor, not an attempt to interpret prose: the
    /// settlement check only asks git whether these claimed paths are dirty, never reads a diff.
    /// </summary>
    internal static IReadOnlyList<string> ExtractReportedRepositoryPaths(string report, string repoPath)
    {
        if (string.IsNullOrWhiteSpace(report) || string.IsNullOrWhiteSpace(repoPath))
            return [];

        var paths = new List<string>(20);
        // Windows keeps the drive-letter list. Path.GetFullPath maps a leading slash onto the
        // current drive there, which would accept a report path the drive-letter pattern does not.
        var patterns = OperatingSystem.IsWindows()
            ? new[]
            {
                ReportedBacktickPathPattern,
                ReportedWindowsPathPattern,
                ReportedRelativePathPattern,
            }
            : new[]
            {
                ReportedBacktickPathPattern,
                ReportedWindowsPathPattern,
                ReportedPosixAbsolutePathPattern,
                ReportedRelativePathPattern,
            };
        foreach (var pattern in patterns)
        {
            foreach (Match match in pattern.Matches(report))
            {
                if (paths.Count == 20)
                    return paths;

                var candidate = match.Groups["path"].Value.Trim()
                    .Trim('`', '\"', '\'')
                    .TrimEnd('.', ',', ';', ':', '!', '?', ')', ']', '}');
                if (!LooksLikePath(candidate) || !TryMakeRepoRelative(candidate, repoPath, out var relative))
                    continue;
                if (!paths.Contains(relative, StringComparer.OrdinalIgnoreCase))
                    paths.Add(relative);
            }
        }

        return paths;
    }

    private static bool LooksLikePath(string candidate) =>
        candidate.Contains('/') || candidate.Contains('\\') || Path.HasExtension(candidate);

    private static bool TryMakeRepoRelative(string candidate, string repoPath, out string relative)
    {
        relative = string.Empty;
        try
        {
            var root = Path.GetFullPath(repoPath);
            var full = Path.IsPathRooted(candidate)
                ? Path.GetFullPath(candidate)
                : Path.GetFullPath(candidate, root);
            var fromRoot = Path.GetRelativePath(root, full);
            if (Path.IsPathRooted(fromRoot)
                || fromRoot.Equals("..", StringComparison.Ordinal)
                || fromRoot.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                || fromRoot.StartsWith($"..{Path.AltDirectorySeparatorChar}", StringComparison.Ordinal))
            {
                return false;
            }

            relative = fromRoot.Replace('\\', '/');
            return relative.Length > 0 && relative != ".";
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>
    /// A delegate that ends its turn asking something needs an ANSWER, not a retry. Deliberately
    /// conservative: only a question mark in the last couple of lines counts, so a report that
    /// merely mentions a question mid-text still reads as finished.
    /// </summary>
    internal static bool LooksLikeAQuestion(string report) =>
        BlockedQuestion.TryExtract(report, out _, out _);

    private async Task PublishAsync(AgentTask task, CancellationToken ct) =>
        await _eventBus.PublishToAllAsync(
            "AgentTaskChanged", new { taskId = task.Id, rootId = task.RootTaskId }, ct);

    /// <summary>
    /// CARD-0272 S2. One Delegate row when <see cref="AgentTask.Stage"/> is set. Missing finding
    /// line is Unreported, never a guess. Worktree rows gain <c>commits=n</c> corroboration and
    /// stay Unreported if the line was absent.
    /// </summary>
    private sealed record ReviewSettlementIdentity(Guid Token, AgentTaskStatus Status, string? Result,
        Guid? SessionId, Guid? FollowUpId, Guid? CardId, string? Repository, string? Branch,
        int? Profile, VerificationRound? Round, AgentTaskRole Role, OrchestrationStage? Stage, WorkspaceMode Workspace)
    {
        public static ReviewSettlementIdentity Capture(AgentTask task) => new(task.ConcurrencyToken,
            task.Status, task.Result, task.AgentSessionId, task.FollowUpOfTaskId, task.CardId,
            task.RepoPath, task.WorktreeBranch, task.VerificationProfileVersion, task.VerificationRound,
            task.Role, task.Stage, task.Workspace);
    }

    private sealed record ReviewSettlementRepair(Guid PredecessorId, StageOutcomeSource Source, string? SourceSha,
        ReviewSettlementIdentity Identity,
        Guid? SubjectId, string? SubjectRepository, string? SubjectBranch, string? SubjectBaseline);
    private sealed record StageRecording(string? Warning, ReviewSettlementRepair? Repair);

    private static async Task<bool> ReviewRepairStillCurrentAsync(
        IAgentTaskReplyStore db, Guid taskId, ReviewSettlementRepair repair, CancellationToken ct)
    {
        // All external preparation is finished. This lock is shared with S3's recovery/override
        // writers; re-read persisted facts rather than EF's already-mutated tracked task.
        await db.LockTaskForUpdateAsync(taskId, ct);
        var current = await db.FindTaskUntrackedSingleAsync(taskId, ct);
        if (ReviewSettlementIdentity.Capture(current) != repair.Identity) return false;
        var rows = await db.ListActiveOutcomesForTaskAsync(taskId, ct);
        var predecessor = StageOutcomeService.ActiveReview(rows, taskId);
        if (predecessor?.Id != repair.PredecessorId || predecessor.Source != repair.Source
            || predecessor.ReviewedSourceSha != repair.SourceSha) return false;
        if (repair.SubjectId is not { } subjectId) return true;
        var subject = await db.FindTaskUntrackedSingleOrDefaultAsync(subjectId, ct);
        return subject is not null && subject.Workspace == WorkspaceMode.Worktree
            && subject.RepoPath == repair.SubjectRepository && subject.WorktreeBranch == repair.SubjectBranch
            && subject.ProgressBaselineJson == repair.SubjectBaseline
            && ReviewSubjectAuthority.Authorizes(current, subject);
    }

    private async Task<StageRecording?> RecordDelegateStageOutcomeAsync(
        IServiceProvider services, IAgentTaskReplyStore db, AgentTask task, string report,
        ReviewEvidence.Result reviewEvidence, DateTime now,
        RemoteSettlementSyncResult? sync, AgentTaskEvent settlementEvent, ReviewSettlementIdentity identity,
        CancellationToken ct)
    {
        if (task.Stage is not { } stage)
            return null;

        var rows = await db.ListStageOutcomesTrackedAsync(task.Id, stage, ct);
        var activeRows = rows.Count == 0 ? rows
            : await db.ListActiveStageOutcomesAsync(task.Id, stage, ct);
        var previous = activeRows.OrderByDescending(o => o.RecordedAt).ThenByDescending(o => o.Id).FirstOrDefault();
        var repairing = rows.Count != 0 && task.Role == AgentTaskRole.Review
            && stage == OrchestrationStage.Review && task.Status == AgentTaskStatus.Succeeded
            && previous is { Source: StageOutcomeSource.Delegate, ReviewedSourceSha: null };
        if (rows.Count != 0 && !repairing)
            return task.Role == AgentTaskRole.Review && stage == OrchestrationStage.Review && previous is not null
                ? new(null, new(previous.Id, previous.Source, previous.ReviewedSourceSha, identity, null, null, null, null))
                : null;

        var consistencyWarnings = new List<string>();

        var outcome = StageOutcomeKind.Unreported;
        var detail = string.Empty;
        if (DelegationReportFormatter.TryReadFindingLine(task.Id, report, out var parsed, out var parsedDetail))
        {
            outcome = parsed;
            detail = parsedDetail;
        }

        try
        {
            if (task.Workspace == WorkspaceMode.Worktree)
            {
                var commits = await TryCountWorktreeCommitsAsync(services, task, ct);
                if (commits is int n)
                    detail = string.IsNullOrEmpty(detail) ? $"commits={n}" : $"{detail} commits={n}";
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not count worktree commits for task {ShortId}.",
                DelegationReportFormatter.Short(task.Id));
        }

        var duration = 0;
        if (task.CompletedAt is DateTime completed && task.DispatchedAt is DateTime dispatched)
            duration = (int)Math.Clamp(Math.Round((completed - dispatched).TotalSeconds), 0, int.MaxValue);

        var binder = services.GetService<ReviewEvidenceBindingService>()
            ?? new ReviewEvidenceBindingService(db.Snapshots, services.GetService<ITaskProgressGit>());
        var binding = repairing
            ? await binder.PrepareRepairAsync(task, outcome, report, false, sync, null, ct)
            : await binder.PrepareFirstSettlementAsync(task, outcome, reviewEvidence, ct);
        var profiled = task.VerificationProfileVersion is not null && task.VerificationRound is not null;
        foreach (var warning in binding.Warnings)
            db.AddEvent(NewEvent(task.Id, AgentTaskEventType.Warning, warning, now));
        consistencyWarnings.AddRange(binding.ConsistencyWarnings);

        ReviewSettlementRepair? repair = null;
        if (repairing)
        {
            repair = new(previous!.Id, previous.Source, previous.ReviewedSourceSha, identity, binding.Bound ? binding.SubjectTaskId : null,
                binding.ReviewedRepositoryPath, binding.SubjectBranch, binding.SubjectBaseline);
            consistencyWarnings.AddRange(binding.Warnings);
            if (!binding.Bound)
            {
                task.NextStage = PipelineHandoffKind.Decide;
                task.NextHandoff = ReviewRepairRefusalPrefix
                    + (binding.Warnings.FirstOrDefault() ?? "final report has no usable approval coordinates");
            }
            // A failed source witness cannot replace the historical row. Missing/invalid report
            // evidence can append an unbound finding, revoking an earlier Clean finding.
            if (binding.WitnessRefused)
                return new(string.Join("\n\n", consistencyWarnings), repair);
        }

        var row = new StageOutcome
        {
            Id = Guid.NewGuid(),
            Stage = stage,
            Outcome = outcome,
            Source = StageOutcomeSource.Delegate,
            SubjectTaskId = binding.SubjectTaskId,
            StageTaskId = task.Id,
            CardId = task.CardId,
            CostUsd = task.CostUsd,
            TokensIn = task.TokensIn,
            TokensOut = task.TokensOut,
            DurationSeconds = duration,
            Detail = AgentTaskLandService.Clip(detail),
            RecordedAt = now,
            ReviewedSourceSha = binding.ReviewedSourceSha,
            ReviewedSourceClean = binding.ReviewedSourceClean,
            ReviewedSourceRef = binding.ReviewedSourceRef,
            ReviewedRepositoryPath = binding.ReviewedRepositoryPath,
            VerificationProfileVersion = profiled ? task.VerificationProfileVersion : null,
            CommissionedRound = profiled ? task.VerificationRound : null,
            OrdinaryScopeCompleted = binding.Scope,
            SupersedesId = repairing ? previous!.Id : null,
            Ref = repairing && binding.Bound
                ? new ReviewRebindProvenance("settlement", binding.ReportSha256!, settlementEvent.Id,
                    binding.ObservedAt!.Value, binding.ConfirmedReviewSha, binding.ObservedSubjectSha!, null).Serialize()
                : null,
        };
        db.AddStageOutcome(row);
        if (repairing)
            db.AddEvent(NewEvent(task.Id, AgentTaskEventType.FindingRecorded,
                $"Review continuation superseded {previous!.Id:D} with {row.Id:D}; "
                + $"reportSha256={ReviewEvidenceBindingService.ReportDigest(report)}; "
                + $"sourceEventId={settlementEvent.Id:D}; confirmedReviewSha={binding.ConfirmedReviewSha}; "
                + $"observedSubjectSha={binding.ObservedSubjectSha}", now));
        foreach (var warning in consistencyWarnings)
            db.AddEvent(NewEvent(task.Id, AgentTaskEventType.Warning, warning, now));
        // CARD-2526 D-7: the coded subject-gate refusal (already one Warning event above) also reaches the caller's
        // note, so an unbound Clean Review says why and how to commission one that binds. No second event.
        var callerLines = consistencyWarnings.ToList();
        if (!repairing && binding.Warnings.FirstOrDefault(ReviewEvidenceBindingService.IsSubjectGateWarning) is { } gate)
            callerLines.Add(gate);
        return new(callerLines.Count == 0 ? null : string.Join("\n\n", callerLines), repair);
    }

    private static async Task<int?> TryCountWorktreeCommitsAsync(
        IServiceProvider services, AgentTask task, CancellationToken ct)
    {
        var git = services.GetService<IGitWorkspace>();
        if (git is null)
            return null;

        if (task.DesktopWorkspaceKind == DesktopWorkspaceKind.RefOnly)
        {
            var db = services.GetRequiredService<IAgentTaskReplyStore>();
            var source = await RefOnlyCommittedSource.ResolveAsync(new TaskWorkspaceContextResolver(db.WorkspaceContexts, db.UnitOfWork, db.RowLocks), git, task, ct);
            if (source is null) return null;
            // Commits only: the changed-file count would cost a git diff nobody reads.
            return await git.CountCommitsAsync(source.Workspace.GitWorkingDirectory, source.BaselineSha, source.Sha, ct);
        }

        var directory = task.WorktreePath is { Length: > 0 } wt && Directory.Exists(wt)
            ? wt
            : null;
        if (directory is null)
            return null;

        var gitBase = DelegationGitFacts.ResolveBase(task);
        if (string.IsNullOrWhiteSpace(gitBase))
            return null;

        return await git.CountCommitsAsync(directory, gitBase, "HEAD", ct);
    }

    internal static AgentTaskEvent NewEvent(Guid taskId, AgentTaskEventType type, string detail, DateTime at) =>
        new()
        {
            Id = Guid.NewGuid(),
            AgentTaskId = taskId,
            Type = type,
            // CARD-1710: never half a surrogate pair, which fails Npgsql's strict UTF-8 write.
            Detail = ColumnText.Cut(detail, 4000),
            At = at,
        };

    /// <summary>Admits the task's workspace use; returns the reservation (null when admission is not wired).</summary>
    private static async Task<WorkspaceReservationSnapshot?> AdmitWorkspaceAsync(
        IServiceProvider services, AgentTask task, CancellationToken ct, WorkspaceAdmissionWaitPolicy admissionWait)
    {
        var admission = services.GetService<WorkspaceUseAdmission>();
        if (admission is null) return null;
        var path = task.WorktreePath ?? task.WorkingDirectory;
        if (string.IsNullOrWhiteSpace(path)) return null;
        var admitted = await admission.RequireConsumerAsync(new WorkspaceReservationCommand(
            WorkspaceReservationKey.ForTask(task.WorktreePath, task.WorkingDirectory, task.WorktreeBranch, task.RepoPath),
            WorkspaceReservationKind.Launch, task.Id), ct, admissionWait);
        try
        {
            await admission.InvalidateReleaseAsync(task.Id, ct);
        }
        catch
        {
            await admission.ReleaseAsync(admitted, CancellationToken.None);
            throw;
        }

        return admitted;
    }

    /// <summary>
    /// CARD-0664 D-5: release a reservation whose admitting operation threw before its own save.
    /// Not bound to the caller's token, so a canceled request still gives its row back.
    /// </summary>
    private static Task ReleaseAdmittedAsync(IServiceProvider services, WorkspaceReservationSnapshot? admitted) =>
        services.GetService<WorkspaceUseAdmission>()?.ReleaseAsync(admitted, CancellationToken.None) ?? Task.CompletedTask;

    private static async Task HoldUnreservedParkAsync(
        IServiceProvider services, IAgentTaskReplyStore db, AgentTask task, CancellationToken ct)
    {
        var parks = await db.ListUnreservedParksAsync(task.Id, task.Attempt, ct);
        if (parks.Count == 0) return;
        // PersistState refuses a context that already tracks the reply. The hold commits on its own.
        await using var hold = services.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope();
        var parking = hold.ServiceProvider.GetRequiredService<BlockedTaskParkingService>();
        var clock = hold.ServiceProvider.GetRequiredService<TimeProvider>();
        var parkingOptions = hold.ServiceProvider.GetRequiredService<IOptions<BlockedTaskParkingOptions>>().Value;
        var backoff = BlockedTaskParkingService.HeldBackoff(parkingOptions, clock, "park_reply_before_reserve");
        foreach (var park in parks)
            await parking.PersistStateAsync(park.Id, park.Revision, park.State, AgentTaskParkState.Held,
                "park_reply_before_reserve", ct, backoff);
    }

    private DateTime UtcNow() => _timeProvider.GetUtcNow().UtcDateTime;
}
