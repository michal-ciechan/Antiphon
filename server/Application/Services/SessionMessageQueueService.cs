using System.Collections.Concurrent;
using System.Diagnostics;
using Antiphon.Agents.Pty;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>Late-confirmation evidence produced while processing one turn-end boundary.</summary>
public sealed record SessionQueueTurnEndResult(
    IReadOnlySet<Guid> LateConfirmedMessageIds,
    IReadOnlySet<Guid> LateConfirmedChannelMessageIds)
{
    public bool Deferred { get; init; }
}

/// <summary>
/// The ask_user_question an overlay reply may answer: session, tool-call sequence (its place
/// in the turn), and tool-call id. Re-checked in the insert transaction.
/// </summary>
public readonly record struct ExpectedOpenQuestion(Guid SessionId, long Sequence, string ToolUseId);

/// <summary>
/// The expected question was no longer the open one, so the overlay insert did not commit.
/// The caller restores the accepted-answer guard. This is not an HTTP error by itself.
/// </summary>
internal sealed class OverlayQuestionClosedException : Exception
{
    public OverlayQuestionClosedException()
        : base("The open question closed before the overlay reply was inserted.")
    {
    }
}

/// <summary>
/// Manages messages queued to a live agent session. "Send now" delivers immediately; "wait until idle"
/// holds the message until the agent reaches a turn-end (<c>stop_reason: end_turn</c>), then delivers the
/// oldest pending message — one per turn. When a turn ends with an empty queue the session is considered
/// completely finished and a <c>SessionFinished</c> signal is broadcast (badge + notification).
///
/// Singleton: it owns per-session flush locks and is invoked from the (singleton) <see cref="AgentSessionRuntime"/>
/// transcript observer. DB access is via a scope per operation, mirroring the runtime's own pattern.
/// </summary>
public sealed partial class SessionMessageQueueService
{
    // The Herdr boundary (docs/herdr-sessions.md): this queue is a singleton, so it uses the
    // stateless policy members only (the unreachable classification of CARD-0186 S3).
    private static readonly IHerdrLane Herdr = HerdrLane.PolicyOnly;

    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _locks = new();
    private readonly ConcurrentDictionary<Task, byte> _lateConfirmDispatches = new();
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly AgentSessionRuntime _runtime;
    private readonly IEventBus _eventBus;
    private readonly TimeProvider _timeProvider;
    private readonly IOptions<SupervisionSettings> _supervision;
    private DeliveryVerificationSettings _verification => _supervision.Value.DeliveryVerification;
    private ApiErrorRecoverySettings _apiErrorRecovery => _supervision.Value.ApiErrorRecovery;
    private readonly Settings.ChannelBridgeSettings _bridgeSettings;
    private readonly IOptions<DelegationSettings> _delegationOptions;
    private DelegationSettings _delegationSettings => _delegationOptions.Value;
    private readonly PtyDeliveryProfile? _ptyProfile;
    private readonly RemoteSpillCourier? _remoteSpills;
    private readonly SessionDeliveryProfile? _sessionProfile;
    private readonly ILogger<SessionMessageQueueService> _logger;
    private readonly CapacityRecoveryService? _capacityRecovery;
    private readonly CompletionNoteFlushQueue? _completionNotes;
    private readonly SessionStateStore? _states;
    private readonly LandDeliveryBoundary? _boundary;
    private readonly ISessionRunnerDirectory? _runners;
    private readonly IAgentKindIntegrations _kindIntegrations;

    /// <summary>
    /// Test seam. Runs after the unlocked open-question read and before the
    /// session-row re-read that decides the insert.
    /// Production leaves it null. The delegate may commit a question closure
    /// through transcript ingestion on another connection.
    /// </summary>
    internal Func<ISessionMessageQueueStore, Guid, CancellationToken, Task>? OverlayQuestionInsertBoundary { get; set; }

    private readonly DateTime _startedAt;

    public SessionMessageQueueService(
        IServiceScopeFactory scopeFactory,
        AgentSessionRuntime runtime,
        IEventBus eventBus,
        TimeProvider timeProvider,
        ILogger<SessionMessageQueueService> logger,
        IOptions<SupervisionSettings>? supervisionSettings = null,
        IOptions<Settings.ChannelBridgeSettings>? bridgeSettings = null,
        IOptions<DelegationSettings>? delegationSettings = null,
        PtyDeliveryProfile? ptyProfile = null,
        SessionDeliveryProfile? sessionProfile = null,
        CapacityRecoveryService? capacityRecovery = null,
        // CARD-0604 G-21. Absent, a remote spill still never writes a desktop file; it simply
        // types the whole body instead, which is the safe direction.
        RemoteSpillCourier? remoteSpills = null,
        CompletionNoteFlushQueue? completionNotes = null,
        SessionStateStore? states = null,
        LandDeliveryBoundary? boundary = null,
        ISessionRunnerDirectory? runners = null,
        // Group F (docs/agent-kinds.md "Codex boundary"): kind-specific delivery evidence. A
        // singleton registry; absent, the stateless default registry answers the same.
        IAgentKindIntegrations? kindIntegrations = null)
    {
        _kindIntegrations = kindIntegrations ?? AgentKindIntegrations.Default;
        _runners = runners;
        _boundary = boundary;
        _states = states;
        _remoteSpills = remoteSpills;
        _ptyProfile = ptyProfile;
        _sessionProfile = sessionProfile;
        _scopeFactory = scopeFactory;
        _runtime = runtime;
        _eventBus = eventBus;
        _timeProvider = timeProvider;
        _startedAt = UtcNow();
        _supervision = supervisionSettings ?? Microsoft.Extensions.Options.Options.Create(new SupervisionSettings());
        _bridgeSettings = bridgeSettings?.Value ?? new Settings.ChannelBridgeSettings();
        _delegationOptions = delegationSettings ?? Microsoft.Extensions.Options.Options.Create(new DelegationSettings());
        _logger = logger;
        _capacityRecovery = capacityRecovery;
        _completionNotes = completionNotes;
    }

    internal void CompletionSettled(AgentTask task)
    {
        if (task.SourceLandingOperationId is not null && task.Result is not null
            && task.ParentSessionId is not null && task.ReplyTo == AgentTaskReplyTo.Session
            && task.Status is AgentTaskStatus.Succeeded or AgentTaskStatus.Failed or AgentTaskStatus.Canceled)
            _completionNotes?.Recovery.Check(task.Id);
    }

    internal void SupervisionChanged(Guid taskId) => _completionNotes?.Recovery.Check(taskId);

    internal Task<SessionQueueDto> EnqueueSupervisionNoticeAsync(TaskSupervisionNotice notice,
        Action<Guid> onCreated, CancellationToken ct, TimeSpan? lockWait = null) =>
        EnqueueCoreAsync(notice.RecipientSessionId!.Value, notice.Body, MessageSendMode.WhenIdle,
            origin: QueuedMessageOrigin.Supervision, conversationKey: $"task-supervision:{notice.Id:N}",
            sourceTaskId: notice.TaskId, contentDigest: notice.Digest, onCreated: onCreated,
            sourceTaskSupervisionNoticeId: notice.Id, lockWait: lockWait, ct: ct);

    internal void CompletionDeliveryFailed() => _completionNotes?.Recovery.RequestSweep();

    internal void CompletionHoldReleased(Guid sessionId) =>
        _completionNotes?.Recovery.ScheduleFlush(sessionId, DateTime.MinValue);

    /// <summary>
    /// Process-wide pty ceilings (CARD-0037) — no-profile / test fallback. Delivery paths that
    /// know a session id resolve via <see cref="CeilingsForSessionAsync"/> (CARD-0161).
    /// </summary>
    private PtyDeliveryCeilings Ceilings =>
        _ptyProfile?.Ceilings
        ?? _delegationSettings.CeilingsFor(PtyBackend.InboxConhost, "no pty profile — assuming the default backend");

    /// <summary>CARD-0161: per-session ceilings. Falls back to process-wide when no session profile.</summary>
    private async Task<PtyDeliveryCeilings> CeilingsForSessionAsync(
        ISessionMessageQueueStore store, Guid sessionId, CancellationToken ct)
    {
        if (_sessionProfile is null)
            return Ceilings;
        return await _sessionProfile.ForSessionAsync(store.DeliveryProfiles, sessionId, ct);
    }

    private static void ValidateMentionIdentity(SessionQueuedMessage existing, Guid sessionId, string? digest)
    {
        if (existing.AgentSessionId != sessionId || existing.Origin != QueuedMessageOrigin.Mention
            || existing.ContentDigest != digest)
            throw new ConflictException("Mention occurrence identity has a different destination or body.");
    }

    private string NowModeFileStem() =>
        $"now-{_timeProvider.GetUtcNow().UtcDateTime:yyyyMMddHHmmss}";

    /// <summary>
    /// CARD-0025: if <paramref name="body"/> is over the single-write envelope, write it to
    /// <c>{cwd}/.antiphon/inbox/{fileStem}.md</c> and return the pointer to type. Under the
    /// ceiling, or if the file cannot be written (empty cwd, IO error), the original is
    /// returned so <see cref="DeliverAsync"/>'s tripwire still fires.
    /// </summary>
    /// <summary>
    /// CARD-0647. Stage a brief the dispatcher already fitted for a runner session. The Input
    /// frame that types the pointer writes the body inside <paramref name="runnerCwd"/>.
    /// </summary>
    internal void StageRemoteSpill(Guid sessionId, string runnerCwd, PhoneHomeInputSpill spill)
    {
        if (_remoteSpills is null || string.IsNullOrWhiteSpace(runnerCwd) || string.IsNullOrWhiteSpace(spill.RelativePath))
            return;
        _remoteSpills.Stage(sessionId, runnerCwd, spill);
    }

    internal bool TryStageTaskInputSpill(Guid sessionId, string runnerCwd, PhoneHomeInputSpill spill)
    {
        if (_remoteSpills is null || string.IsNullOrWhiteSpace(runnerCwd)
            || string.IsNullOrWhiteSpace(spill.RelativePath))
            return false;
        _remoteSpills.Stage(sessionId, runnerCwd, spill);
        return true;
    }

    private RemoteSpillCourier.StagedSpill? BindStagedSpill(Guid sessionId, SessionQueuedMessage row)
    {
        if (_remoteSpills is null || !_remoteSpills.TryPeek(sessionId, row.Body, out var staged))
            return null;
        var relative = TypedBodySpill.InboxRelativePath(row.Id.ToString("D"));
        row.Body = row.Body.Replace(staged.Spill.RelativePath, relative, StringComparison.Ordinal);
        row.RemoteSpillBody = staged.Spill.Body;
        row.RemoteSpillRelativePath = relative;
        return staged;
    }

    private void BindGeneratedSpill(Guid sessionId, SessionQueuedMessage row, string wire)
    {
        if (_remoteSpills is null || !_remoteSpills.TryPeek(sessionId, wire, out var staged))
            return;
        var relative = TypedBodySpill.InboxRelativePath(row.Id.ToString("D"));
        if (!string.Equals(staged.Spill.RelativePath, relative, StringComparison.Ordinal))
            return;
        row.RemoteSpillBody = staged.Spill.Body;
        row.RemoteSpillRelativePath = relative;
        // The one-line channel reference has to stay peekable: the flush witness reads the
        // staged batch after turn end. A multi-line pointer still acks, so a leftover stage
        // cannot be resent after the row releases its bytes.
        if (!string.Equals(wire, TypedBodySpill.ClaudeChannelReference(row.Id), StringComparison.Ordinal))
            _remoteSpills.Ack(sessionId, staged);
    }

    private static void HoldGeneratedSpillBytes(SessionQueuedMessage row, string source, string wire)
    {
        if (source == wire || !IsOwnedSpillPointer(wire, row.Id)
            || !wire.Contains(TypedBodySpill.PointerHeadline, StringComparison.Ordinal))
            return;
        // The file contains the whole composed batch, not just its head member. Keep those
        // exact bytes before replacing Body for every origin, including local SendNow spills.
        row.RemoteSpillBody = source;
        row.RemoteSpillRelativePath = TypedBodySpill.InboxRelativePath(row.Id.ToString("D"));
    }

    /// <summary>
    /// A spill pointer with no stored bytes is recovered from the source text when that text is
    /// still here, or from the frozen Completion batch when the pointer names one. Otherwise the
    /// row is canceled. False means the pointer must not be typed.
    /// </summary>
    private async Task<bool> HoldSpillBodyForDeliveryAsync(
        ISessionMessageQueueStore store, Guid sessionId, SessionQueuedMessage row, string wire, CancellationToken ct)
    {
        if (row.RemoteSpillBody is { } held && IsOwnedSpillPointer(held, row.Id)
            && held.Contains(TypedBodySpill.PointerHeadline, StringComparison.Ordinal))
        {
            var reason = $"{ISessionMessageQueueStore.RecursiveInboxFile} (session {sessionId:D}, message {row.Id:D})";
            _logger.LogError("{Reason}", reason);
            await store.ChargeDurableWithholdAsync(sessionId, reason, UtcNow(), ct, [row.Id]);
            return false;
        }
        if (!string.IsNullOrEmpty(row.RemoteSpillBody) || !IsOwnedSpillPointer(wire, row.Id))
            return true;
        if (await RemoteSpillCourier.HasCompleteMatchingUserPromptAsync(store.Spills, sessionId, wire, ct))
            return true;

        var frozen = await RemoteSpillCourier.TryComposeFrozenSpillAsync(store.Spills, row, ct);
        if (frozen.Kind == FrozenSpillCompose.Composed)
        {
            await PersistHeldSpillAsync(store, sessionId, row, frozen.Body!, ct);
            return true;
        }

        if (frozen.Kind == FrozenSpillCompose.Incomplete)
        {
            await RemoteSpillCourier.CancelUndeliverableAsync(store.Spills, store.UnitOfWork, row, frozen.MemberIds, ct);
            return false;
        }

        string? staged = null;
        if (_remoteSpills is not null && _remoteSpills.TryPeek(sessionId, wire, out var peek))
            staged = peek.Spill.Body;
        var repair = RemoteSpillCourier.Inspect(row, staged);
        if (repair.Kind == SpillBodyRepairKind.Recovered)
        {
            await PersistHeldSpillAsync(store, sessionId, row, repair.Body!, ct);
            return true;
        }

        if (repair.Kind != SpillBodyRepairKind.Undeliverable)
            return true;
        await RemoteSpillCourier.CancelUndeliverableAsync(store.Spills, store.UnitOfWork, row, [], ct);
        return false;
    }

    /// <summary>Replace only a first-attempt, event-owned input after a proven pre-input refusal.</summary>
    private async Task<bool> TryCommitTaskInputFallbackAsync(
        ISessionMessageQueueStore store, Guid sessionId, SessionQueuedMessage row, CancellationToken ct)
    {
        if (row.Origin != QueuedMessageOrigin.Delegation || row.SourceTaskId is not null
            || row.DeliveryAttempts != 1 || row.DeliveryVerdict is not null
            || row.RemoteSpillBody is null || row.RemoteSpillRelativePath is null
            || !row.Body.Contains(row.RemoteSpillRelativePath, StringComparison.Ordinal)
            || !AgentTaskInputService.TryParseConversationKey(
                row.ConversationKey, out var taskId, out var eventId))
            return false;

        var inputEvent = await store.FindTaskInputEventAsync(eventId, taskId, sessionId, ct);
        var task = await store.FindTaskOnSessionUntrackedAsync(taskId, sessionId, ct);
        var session = await store.FindSessionWithRunnerUntrackedAsync(sessionId, ct);
        if (inputEvent is null || task is null || session is null)
            return false;

        var reported = await RunnerBoundDelivery.ReportedBackendAsync(_runners, session.RunnerId, ct);
        var limits = RunnerBoundDelivery.ForRunner(_delegationSettings, reported)
            .ForAgentKind(session.AgentKind);
        var pointer = DelegationReportFormatter.BuildTaskInputPointer(task, eventId, null,
            inputEvent.InputBody!.Length, session.AgentKind, limits.SingleWriteMaxBytes,
            reply: inputEvent.Type == AgentTaskEventType.Replied);
        var warningKey = $"input {eventId:D} queue {row.Id:D}";
        await using var transaction = await store.BeginOrJoinAsync(ct);
        if (!await store.TaskWarningContainsAsync(taskId, warningKey, ct))
        {
            store.Add(new AgentTaskEvent
            {
                Id = Guid.NewGuid(), AgentTaskId = taskId, AgentSessionId = sessionId,
                Type = AgentTaskEventType.Warning, At = UtcNow(),
                Detail = $"spill_write_failed_before_input: {warningKey}; exact input: {AgentTaskInputService.Route(taskId, eventId)}",
            });
        }
        // Keep the durable bytes through the normal complete-prompt receipt, but remove the
        // file pointer from the wire so FindDurableAsync sends no spill on the next attempt.
        var oldWire = row.Body;
        row.Body = pointer;
        row.RemoteSpillRelativePath = null;
        row.Status = QueuedMessageStatus.Pending;
        row.SentAt = null;
        row.DeliveryAttempts = 0;
        row.LastDeliveryStartedAt = null;
        row.LastDeliveryGeneration = null;
        row.LastDeliveryBaselineSequence = null;
        ClearAttemptVerdict(row);
        await store.SaveAsync(ct);
        await transaction.CommitAsync(ct);
        if (_remoteSpills is not null && _remoteSpills.TryPeek(sessionId, oldWire, out var staged))
            _remoteSpills.Ack(sessionId, staged);
        return true;
    }

    private async Task PersistHeldSpillAsync(
        ISessionMessageQueueStore store, Guid sessionId, SessionQueuedMessage row, string body, CancellationToken ct)
    {
        var relative = row.RemoteSpillRelativePath
            ?? TypedBodySpill.InboxRelativePath(row.Id.ToString("D"));
        row.RemoteSpillBody = body;
        row.RemoteSpillRelativePath = relative;
        if (_remoteSpills is null)
            return;
        var cwd = await store.FindRunnerCwdAsync(sessionId, ct);
        if (string.IsNullOrWhiteSpace(cwd))
            return;
        _remoteSpills.Stage(sessionId, cwd, new PhoneHomeInputSpill(relative, body, row.Id));
    }

    // A synchronous open, compare or rename cannot be canceled, so the session's lock waits only so long for the disk.
    // The write itself goes on and finishes: it is the only one in its folder, so it cannot replace a newer file, and
    // the next pass finds its file. A write that was thrown away would stop a message on every disk that is slow.
    internal TimeSpan InboxWriteWait { get; set; } = TimeSpan.FromSeconds(5);

    private sealed class InboxWrite
    {
        public TaskCompletionSource Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile bool Late;
    }

    private readonly ConcurrentDictionary<string, InboxWrite> _writingInbox = new(StringComparer.Ordinal);

    private async Task<bool> WriteInboxAsync(string path, string text, Guid sessionId, Guid messageId, CancellationToken ct)
    {
        var folder = Path.GetDirectoryName(path)!;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var mine = new InboxWrite();
        InboxWrite current;
        // Sessions share folders. Only a write that is late already says something about the disk.
        while ((current = _writingInbox.GetOrAdd(folder, mine)) != mine)
            if (current.Late || !await EndsInTimeAsync(current.Ended.Task)) return Late();
        return await EndsInTimeAsync(Task.Run(WriteAsync, CancellationToken.None)) || Late();

        async Task<bool> EndsInTimeAsync(Task work)
        {
            var left = InboxWriteWait - System.Diagnostics.Stopwatch.GetElapsedTime(started);
            try
            {
                await work.WaitAsync(left > TimeSpan.Zero ? left : TimeSpan.Zero, ct);
                return true;
            }
            catch (TimeoutException)
            {
                return false;
            }
        }

        // Nothing else may wake an idle session, so the end of the write does.
        bool Late()
        {
            if (current == mine) mine.Late = true; // A write of another session has its own time.
            _ = current.Ended.Task.ContinueWith(
                _ => _completionNotes?.Recovery.ScheduleFlush(sessionId, DateTime.MinValue), TaskScheduler.Default);
            _logger.LogWarning("Inbox write deadline reached for session {SessionId}, message {MessageId}", sessionId, messageId);
            return false;
        }

        async Task WriteAsync()
        {
            try
            {
                if (OwnedSpillPointer.Compare(path, text) == OwnedSpillPointer.FileContent.Same) return;
                if (_boundary is not null)
                    await _boundary.ReachedAsync("inbox-before-write", sessionId, messageId, CancellationToken.None);
                Directory.CreateDirectory(folder);
                var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    await File.WriteAllTextAsync(temporary, text, CancellationToken.None);
                    File.Move(temporary, path, overwrite: true);
                }
                catch
                {
                    File.Delete(temporary);
                    throw;
                }
                if (_boundary is not null)
                    await _boundary.ReachedAsync("inbox-after-write", sessionId, messageId, CancellationToken.None);
            }
            catch (Exception ex) when (mine.Late)
            {
                _logger.LogWarning(ex, "The late inbox write for message {MessageId} failed; the next pass writes again", messageId);
            }
            finally
            {
                _writingInbox.TryRemove(folder, out _);
                mine.Ended.SetResult();
                if (_boundary is not null)
                    await _boundary.ReachedAsync("inbox-write-ended", sessionId, messageId, CancellationToken.None);
            }
        }
    }

    private sealed class InboxWriteTimeout(string? queued = null)
        : ConflictException(ISessionMessageQueueStore.InboxFileUnwritable + queued);

    /// <summary>
    /// CARD-2880: a row that already was a pointer can come from another conversation, whose folder (or runner) has the
    /// file. Before it is typed on this machine, the held text must be in this session's folder. The runner writes the
    /// file of a remote session itself. False means the text cannot be put there: the pointer must not be typed.
    /// </summary>
    private async Task<bool> EnsureLocalSpillFilesAsync(
        ISessionMessageQueueStore store, Guid sessionId, IReadOnlyList<SessionQueuedMessage> run, string wire, CancellationToken ct)
    {
        var held = run.Where(m => !string.IsNullOrEmpty(m.RemoteSpillBody)
            && IsOwnedSpillPointer(wire, m.Id)).ToList();
        if (held.Count == 0) return true;
        var (cwd, runnerCwd, _) = await LoadSpillPlacementAsync(sessionId, store, ct);
        if (!string.IsNullOrWhiteSpace(runnerCwd)) return true;
        foreach (var row in held)
        {
            if (string.IsNullOrWhiteSpace(cwd))
            {
                _logger.LogWarning("Session {SessionId} has no working folder for a spill file; message {MessageId} is not typed", sessionId, row.Id);
                return false;
            }
            var path = TypedBodySpill.InboxAbsolutePath(cwd, row.Id.ToString("D"));
            try
            {
                if (!await WriteInboxAsync(path, row.RemoteSpillBody!, sessionId, row.Id, ct)) return false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Could not write the spill file at {Path}; message {MessageId} is not typed", path, row.Id);
                return false;
            }
        }
        return true;
    }

    private static bool IsOwnedSpillPointer(string? body, Guid messageId) =>
        !string.IsNullOrEmpty(body)
        && body.Contains(TypedBodySpill.InboxRelativePath(messageId.ToString("D")), StringComparison.Ordinal);

    private async Task<(string? Cwd, string? RunnerCwd, AgentKind Kind)> LoadSpillPlacementAsync(
        Guid sessionId, ISessionMessageQueueStore? store, CancellationToken ct)
    {
        if (store is null)
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            return await ReadPlacementAsync(scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>());
        }

        return await ReadPlacementAsync(store);

        async Task<(string? Cwd, string? RunnerCwd, AgentKind Kind)> ReadPlacementAsync(ISessionMessageQueueStore work)
        {
            var session = await work.FindSessionSpillContextAsync(sessionId, ct);
            return (session?.Cwd, session?.RunnerCwd, session?.AgentKind ?? AgentKind.ClaudeCode);
        }
    }

    /// <summary>
    /// Write or stage the composed batch and return the one-line reference. A missing cwd,
    /// a blocked write, a missing courier, or a file stem that is not a queue id throws
    /// and types nothing.
    /// </summary>
    private async Task<string> CollapseClaudeChannelAsync(
        Guid sessionId, string body, string fileStem, string? cwd, string? runnerCwd, CancellationToken ct)
    {
        if (!Guid.TryParse(fileStem, out var headId))
            throw new TypedBodySpill.ClaudeChannelSpillRefusedException(
                "Claude channel paste collapse needs a queue-id file stem.");

        var line = TypedBodySpill.ClaudeChannelReference(headId);
        var relative = TypedBodySpill.InboxRelativePath(headId.ToString("D"));
        if (!string.IsNullOrWhiteSpace(runnerCwd))
        {
            if (_remoteSpills is null)
                throw new TypedBodySpill.ClaudeChannelSpillRefusedException(
                    "Claude channel paste collapse has no phone-home courier.");
            _remoteSpills.Stage(sessionId, runnerCwd, new PhoneHomeInputSpill(relative, body));
            return line;
        }

        if (string.IsNullOrWhiteSpace(cwd))
            throw new TypedBodySpill.ClaudeChannelSpillRefusedException(
                "Claude channel paste collapse has no session cwd.");

        var absolute = TypedBodySpill.InboxAbsolutePath(cwd, headId.ToString("D"));
        try
        {
            if (!await WriteInboxAsync(absolute, body, sessionId, headId, ct)) throw new InboxWriteTimeout();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new TypedBodySpill.ClaudeChannelSpillRefusedException(
                "Claude channel paste collapse could not write the inbox file.", ex);
        }

        return line;
    }

    private async Task<string> FitQueuedAsync(ISessionMessageQueueStore store, SessionQueuedMessage owner,
        string body, string? envelope, PtyDeliveryCeilings? ceilings, string? marker, CancellationToken ct)
    {
        try
        {
            return await SpillQueueBodyAsync(owner.AgentSessionId, body, owner.Id.ToString("D"), envelope, store, ct,
                ceilings, owner.SpecialistInputPolicyJson, marker);
        }
        catch (InboxWriteTimeout)
        {
            await store.ChargeDurableWithholdAsync(owner.AgentSessionId, ISessionMessageQueueStore.InboxFileUnwritable,
                UtcNow(), ct, [owner.Id]);
            throw new InboxWriteTimeout(" yet. The message stays in the queue and goes out when it is. Do not send it again.");
        }
    }

    internal async Task<string> SpillQueueBodyAsync(
        Guid sessionId,
        string body,
        string fileStem,
        string? channelEnvelope,
        ISessionMessageQueueStore? store,
        CancellationToken ct,
        PtyDeliveryCeilings? ceilings = null, string? specialistInputPolicyJson = null,
        string? channelMarker = null)
    {
        ceilings ??= store is not null
            ? await CeilingsForSessionAsync(store, sessionId, ct)
            : Ceilings;
        if (SpecialistInputPolicy.Read(specialistInputPolicyJson) is { } inputPolicy)
        {
            if (store is null)
                throw new SpecialistInputUnsupportedException("Specialist input requires a durable queue owner.");
            var inputSession = await store.RequireSessionUntrackedAsync(sessionId, ct);
            inputPolicy.RequireSession(inputSession);
            return inputPolicy.Fit(body, inputSession.AgentKind, ceilings.Backend);
        }
        // CARD-2133. Count length and newlines on the marked composed string, and do it
        // before the byte return. An 801-unit Claude channel line is under the inbox ceiling.
        string? cwd = null;
        string? runnerCwd = null;
        var kind = AgentKind.ClaudeCode;
        var placementLoaded = false;
        if (TypedBodySpill.CarriesChannelMarker(body, channelMarker))
        {
            (cwd, runnerCwd, kind) = await LoadSpillPlacementAsync(sessionId, store, ct);
            placementLoaded = true;
            // An existing pointer already names its file. Collapsing it again would
            // replace the held bytes. Over the ceiling it falls through to the refusal.
            if (kind == AgentKind.ClaudeCode
                && TypedBodySpill.ClaudeChannelCollapses(body)
                && !ChannelPromptCorrelation.IsSpillPointer(body))
                return await CollapseClaudeChannelAsync(sessionId, body, fileStem, cwd, runnerCwd, ct);
        }

        if (System.Text.Encoding.UTF8.GetByteCount(body) <= ceilings.SingleWriteMaxBytes)
            return body;
        if (ChannelPromptCorrelation.IsSpillPointer(body))
            throw new ValidationException(nameof(body),
                "The marked channel spill pointer exceeds this transport's single-write ceiling.");

        if (!placementLoaded)
            (cwd, runnerCwd, kind) = await LoadSpillPlacementAsync(sessionId, store, ct);

        var relative = TypedBodySpill.InboxRelativePath(fileStem);
        channelMarker ??= ChannelPromptCorrelation.OpeningMarker(body);

        // CARD-0604 G-21. A REMOTE session's file is written by the RUNNER, inside the session's
        // own cwd, and the body travels with the Input frame that types the pointer. The desktop
        // writes nothing: its Cwd is a Windows path the session cannot see, so a desktop write
        // would leave a file no one reads behind a prompt pointing at nothing.
        if (!string.IsNullOrWhiteSpace(runnerCwd))
            _remoteSpills?.Stage(sessionId, runnerCwd!, new PhoneHomeInputSpill(relative, body));
        else
        {
            if (string.IsNullOrWhiteSpace(cwd)) return body;
            var path = TypedBodySpill.InboxAbsolutePath(cwd, fileStem);
            Guid.TryParse(fileStem, out var messageId);
            try
            {
                if (!await WriteInboxAsync(path, body, sessionId, messageId, ct)) throw new InboxWriteTimeout();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // CARD-0025 keeps the inline fallback for an immediate filesystem refusal.
                _logger.LogWarning(ex, "Could not write the spill file at {Path}; typing the original body", path);
                return body;
            }
        }

        // The bounded writer above owns local I/O. Fit only renders the pointer.
        return TypedBodySpill.Fit(new TypedBodySpill.Request(
            Body: body, CeilingBytes: ceilings.SingleWriteMaxBytes, AbsoluteSpillPath: null,
            AgentKind: kind, EnvelopePrefix: channelEnvelope, ApiFallback: relative,
            Logger: _logger, ChannelMarker: channelMarker)).ToType;
    }

    /// <summary>
    /// Typing attempts a queued message gets before it parks for a human (CARD-0055). Floored at 1:
    /// a misconfigured 0 would park every message on creation, i.e. deliver nothing at all.
    /// </summary>
    private int MaxAttempts => Math.Max(1, _verification.MaxDeliveryAttempts);

    /// <summary>
    /// Queue a message ("wait until idle") or deliver it immediately ("send now").
    /// When a WhenIdle row is persisted, <paramref name="onCreated"/> receives its id
    /// (CARD-0248 — the closing-line nudge records this so settle-anyway can wait on SentAt).
    /// Mode.Now creates no row and does not invoke it.
    /// </summary>
    public Task<SessionQueueDto> EnqueueAsync(
        Guid sessionId, string body, MessageSendMode mode, CancellationToken ct,
        QueuedMessageOrigin origin = QueuedMessageOrigin.Ui, string? conversationKey = null,
        Guid? sourceTaskId = null, string? contentDigest = null, string? noteHeader = null,
        Guid? sourceScheduleId = null,
        Action<Guid>? onCreated = null,
        // CARD-0312 S2. WhenIdle on a live, idle session delivers INLINE, which is right for a
        // note somebody is waiting on and wrong for a body enqueued from inside a launch: the
        // delivery's own verification budget then runs on the launch's thread and holds the
        // launch-queue slot (measured — it timed out HerdrAlwaysOnChannelParityTests' launches).
        // false enqueues the row and leaves delivery to the machinery that already exists: the
        // turn-end flush, or FlushStrandedQueuesAsync within StrandedAgeSeconds on an always-on
        // session. Ignored by Mode.Now, which has no row at all.
        bool deliverIfIdle = true,
        DateTime? holdUntil = null,
        DateTime? executionDeadlineAt = null, Guid? executionTaskId = null,
        string? capacityRecoveryActionKey = null,
        Guid? capacityWaitId = null,
        Guid? sourceLandNotificationId = null,
        Func<Guid, CancellationToken, Task>? afterLandQueueInsert = null,
        Guid? sourceChannelInboundId = null,
        IReadOnlyList<Guid>? channelMemberInboundIds = null,
        Guid? reviewThreadId = null, string? runtimeActionKey = null,
        // CARD-1705. A WhenIdle enqueue normally waits for the session's queue lock however long
        // a delivery holds it. A scan over many callers passes a bound instead: if the lock is
        // still held when it expires, nothing is written and SessionQueueBusyException is thrown.
        TimeSpan? lockWait = null,
        // CARD-2694: the interrupted prompt a relaunch continue resumes (SessionQueuedMessage.ResumesPromptSequence).
        long? resumesPromptSequence = null,
        // CARD-2932: a message from a job; queued or typed only while this session is the task's current live one.
        JobMessageTarget? jobTarget = null)
        => EnqueueCoreAsync(sessionId, body, mode, origin, conversationKey, sourceTaskId,
            contentDigest, noteHeader, sourceScheduleId, onCreated, deliverIfIdle, holdUntil,
            executionDeadlineAt, executionTaskId, capacityRecoveryActionKey, capacityWaitId,
            sourceLandNotificationId, afterLandQueueInsert, sourceChannelInboundId: sourceChannelInboundId,
            channelMemberInboundIds: channelMemberInboundIds, reviewThreadId: reviewThreadId,
            runtimeActionKey: runtimeActionKey, lockWait: lockWait, resumesPromptSequence: resumesPromptSequence,
            jobTarget: jobTarget, ct: ct);

    /// <summary>
    /// CARD-2932: refuses (409 job_worker_changed) unless <paramref name="sessionId"/> is the task's current session, for the
    /// attempt the page shows, the task is not settled and the session has not stopped. A queued message checks it again
    /// with the task row locked in the insert's transaction; a typed message (send now, interrupt) checks it here, just
    /// before typing.
    /// </summary>
    public async Task RequireJobWorkerAsync(Guid sessionId, JobMessageTarget target, CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
        RequireJobWorker(sessionId, target, await store.ReadJobWorkerAsync(target.TaskId, forUpdate: false, ct));
    }

    internal static void RequireJobWorker(Guid sessionId, JobMessageTarget target, JobWorkerFacts? facts)
    {
        if (facts is null)
            throw new NotFoundException(nameof(AgentTask), target.TaskId);
        var current = facts.AgentSessionId == sessionId
            && (target.Attempt is not { } attempt || attempt == facts.Attempt)
            && !AgentTaskService.IsSettled(facts.Status)
            && facts.SessionStatus is not (null or SessionStatus.Stopping or SessionStatus.Stopped or SessionStatus.Failed)
            && facts.SessionEndedAt is null;
        if (!current)
            throw new ConflictException(
                "This job has a new worker, or its worker stopped, so nothing was sent. Read the job again.",
                "job_worker_changed");
    }

    /// <summary>
    /// The Reply producer holds the recipient gate. Save its task state and event in the
    /// same SaveChanges as the pending input, then use the ordinary WhenIdle delivery path.
    /// </summary>
    internal Task<SessionQueueDto> EnqueueBlockedReplyLockedAsync(
        ISessionMessageQueueStore replyContext, Guid sessionId, string body, string conversationKey, Action onCommitted, CancellationToken ct) =>
        EnqueueCoreAsync(sessionId, body, MessageSendMode.WhenIdle, QueuedMessageOrigin.Delegation,
            conversationKey, onCreated: _ => onCommitted(), blockedReplyContext: replyContext, ct: ct);

    internal async Task<Guid> EnqueueMentionAsync(Guid sessionId, string body, Guid occurrenceId, CancellationToken ct)
    {
        if (occurrenceId == Guid.Empty)
            throw new ValidationException(nameof(occurrenceId), "A mention occurrence must have an identity.");
        var normalized = (body ?? string.Empty).Trim().ReplaceLineEndings("\n");
        var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(normalized)));
        var accepted = false;
        try
        {
            await EnqueueCoreAsync(sessionId, normalized, MessageSendMode.WhenIdle,
                origin: QueuedMessageOrigin.Mention, contentDigest: digest, deliverIfIdle: false,
                onCreated: _ => accepted = true, mentionOccurrenceId: occurrenceId, ct: ct);
        }
        catch (Exception ex) when (accepted)
        {
            _logger.LogWarning(ex, "Mention {MessageId} was accepted; queue activity refresh failed", occurrenceId);
        }
        return occurrenceId;
    }

    private async Task<SessionQueueDto> EnqueueCoreAsync(
        Guid sessionId, string body, MessageSendMode mode,
        QueuedMessageOrigin origin = QueuedMessageOrigin.Ui, string? conversationKey = null,
        Guid? sourceTaskId = null, string? contentDigest = null, string? noteHeader = null,
        Guid? sourceScheduleId = null,
        Action<Guid>? onCreated = null,
        bool deliverIfIdle = true,
        DateTime? holdUntil = null,
        DateTime? executionDeadlineAt = null, Guid? executionTaskId = null,
        string? capacityRecoveryActionKey = null,
        Guid? capacityWaitId = null,
        Guid? sourceLandNotificationId = null,
        Func<Guid, CancellationToken, Task>? afterLandQueueInsert = null,
        Guid? mentionOccurrenceId = null, Guid? sourceChannelInboundId = null,
        IReadOnlyList<Guid>? channelMemberInboundIds = null,
        Guid? reviewThreadId = null, string? runtimeActionKey = null,
        Guid? sourceTaskSupervisionNoticeId = null,
        TimeSpan? lockWait = null,
        ISessionMessageQueueStore? blockedReplyContext = null,
        long? resumesPromptSequence = null,
        JobMessageTarget? jobTarget = null,
        CancellationToken ct = default)
    {
        var trimmed = (body ?? string.Empty).Trim();
        if (trimmed.Length == 0)
            throw new ValidationException(nameof(body), "Message must not be empty.");

        var session = await RequireSessionAsync(sessionId, ct);
        var kind = session.AgentKind;
        string? specialistInputPolicyJson = null;
        if (executionTaskId is { } inputTaskId)
        {
            await using var inputScope = _scopeFactory.CreateAsyncScope();
            var inputStore = inputScope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
            var inputTask = await inputStore.FindTaskUntrackedAsync(inputTaskId, ct);
            specialistInputPolicyJson = inputTask?.SpecialistInputPolicyJson;
            if (SpecialistInputPolicy.Read(specialistInputPolicyJson) is { } policy)
            {
                if (mode != MessageSendMode.WhenIdle || !AgentTaskRoles.CarriesFullInlineInput(inputTask!.Role)
                    || policy.TaskId != inputTaskId || origin != QueuedMessageOrigin.Delegation)
                    throw new SpecialistInputUnsupportedException("Specialist input requires its durable Check brief queue.");
                trimmed = await SpillQueueBodyAsync(sessionId, trimmed, "", null, inputStore, ct,
                    specialistInputPolicyJson: specialistInputPolicyJson);
            }
        }
        if (TryGetForbiddenReason(kind, trimmed, out var forbiddenReason))
            throw new ValidationException(nameof(body), forbiddenReason);

        if (mode == MessageSendMode.Now)
        {
            await RequireImmediateAdmissionAsync(session, ct);

            // CARD-0161: resolve ceilings + blocked defer for send-now (same as flush).
            await using (var preScope = _scopeFactory.CreateAsyncScope())
            {
                var preStore = preScope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
                var nowCeilings = await CeilingsForSessionAsync(preStore, sessionId, ct);
                if (nowCeilings.Backend == DeliveryBackend.HerdrPane
                    && await _runtime.TryGetLiveMetadataAsync(sessionId, ct) is { } nowMeta
                    && string.Equals(nowMeta.AgentStatus, "blocked", StringComparison.OrdinalIgnoreCase))
                {
                    throw new ConflictException(
                        $"Agent session '{sessionId}' is blocked in herdr (permission/approval UI); try again when idle.");
                }

                if (await _runtime.TryGetLiveMetadataAsync(sessionId, ct) is { } pendingMeta
                    && Herdr.IsPendingUnreachable(pendingMeta.Pending))
                {
                    throw new ConflictException(
                        $"Agent session '{sessionId}' cannot accept input because herdr is unreachable; try again when it is back.");
                }
            }

            // CARD-0137 S7: take the per-session lock the poll already holds, so a Mode.Now send
            // cannot interleave with a poll (or another Now) in one composer. DeliverAsync itself
            // must not take the lock — SendNowAsync and the turn-end flush already hold it.
            var nowLock = GetLock(sessionId);
            await nowLock.WaitAsync(ct);
            DeliveryOutcome outcome;
            var written = InputWriteTrace.BeginWrite();
            (string Body, TranscriptBaseline Baseline, bool Waits, bool Parks)? unfinished = null;
            try
            {
                if (!await CanWriteResumeInputAsync(sessionId, ct))
                    throw new ConflictException("Transcript receipt readiness is pending; input was deferred.");
                await RequireImmediateAdmissionAsync(await RequireSessionAsync(sessionId, ct), ct);
                if (jobTarget is { } typedTarget)
                    await RequireJobWorkerAsync(sessionId, typedTarget, ct);
                await EnsureRulesAllowOrdinaryInputAsync(sessionId, ct);
                await EnsureNoUnconfirmedExpectationBodyAsync(sessionId, ct);
                var answersQuestion = false;
                if (kind == AgentKind.Grok)
                {
                    await using var turnScope = _scopeFactory.CreateAsyncScope();
                    var turnStore = turnScope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
                    // An open question holds the turn, and this message is its answer.
                    answersQuestion = await AgentTaskReplyService.HasOpenQuestionToolAsync(turnStore.Replies, sessionId, ct);
                    if (!answersQuestion && await IsGrokInTurnAsync(turnStore, sessionId, ct))
                        throw new ConflictException(
                            $"Nothing was sent. {GrokInTurn}. Queue the message instead: it goes out at the end of the turn.");
                }
                var nowBody = await SpillQueueBodyAsync(
                    sessionId, trimmed, NowModeFileStem(),
                    origin == QueuedMessageOrigin.Channel
                        ? TypedBodySpill.TryReadChannelEnvelope(trimmed)
                        : null,
                    store: null, ct);
                // CARD-0164: capture the floor BEFORE typing so Mode:Now's post-verdict grace uses the
                // same baseline the confirm loop did (sequence when observable; wall-clock when not).
                var nowBaseline = _verification.TranscriptConfirmEnabled
                    ? await CaptureTranscriptBaselineAsync(sessionId, ct)
                    : default;
                DateTime? nowConfirmFrom = nowBaseline.Observable
                    ? null
                    : UtcNow() - TimeSpan.FromSeconds(
                        Math.Max(0, _verification.UnobservableBaselineConfirmClockToleranceSeconds));

                var capturedGeneration = await CaptureSessionGenerationAsync(sessionId, ct);
                if (IsCompactCommand(kind, nowBody))
                    unfinished = (nowBody, nowBaseline, false, false);
                outcome = await DeliverAsync(sessionId, nowBody, ct, nowBaseline);
                // CARD-2849: a "yes" cannot be found in the transcript later, and its Enter may have been pressed. A person decides.
                var noLaterProof = !PromptSubmissionMatch.RequiresTextMatch(nowBody) && !IsCompactCommand(kind, nowBody);
                if (outcome.SubmitWithheld || outcome.HeldByDraft || outcome.NoBox)
                {
                    // CARD-2821: a screen that nobody could read says nothing about the session. As a row, the
                    // attempt gets its record or its Enter later, and a terminal that takes none is found then.
                    // CARD-2822: nor does a person's text, and the row waits for its end.
                    // A /compact whose Enter was sent keeps its own rule (CARD-2809).
                    var waits = (outcome.HeldByDraft || outcome.NoBox)
                        && (outcome.Verdict == DeliveryVerdict.NoComposerEvidence || !IsCompactCommand(kind, nowBody));
                    var parks = waits && noLaterProof;
                    unfinished = (nowBody, nowBaseline, waits, parks);
                    throw new InputDeliveryUncertainException(sessionId,
                        !waits || parks ? null : outcome.NoBox ? NoBoxAnswer : HeldByDraftAnswer);
                }
                if (outcome.Verdict != DeliveryVerdict.NoTranscriptRecord)
                    unfinished = null;
                if (outcome.ScreenEnters is int enters)
                    await ReportScreenOnlyAsync(sessionId, enters, ct);
                if (outcome.Verdict == DeliveryVerdict.ForbiddenBody)
                {
                    await HandleForbiddenBodyAsync(sessionId, null, nowBody, outcome.RecordText, ct);
                    throw new ValidationException(
                        nameof(body),
                        outcome.RecordText ?? "This body is forbidden for this agent kind.");
                }
                if (outcome.Different)
                {
                    await HandleDifferentPromptAsync(sessionId, null, outcome, ct);
                    throw new ConflictException(
                        $"Message delivery failed because {Describe(outcome.Verdict)}. See the agent's incidents.");
                }
                if (outcome.UnavailabilityCode is not null) throw PhoneHomeInputUnavailable();
                if (outcome.Verdict == DeliveryVerdict.BackendUnreachable)
                {
                    throw new ConflictException(
                        $"Agent session '{sessionId}' cannot accept input because its terminal host is unreachable; try again when it is back.");
                }
                if (outcome.Verdict == DeliveryVerdict.ModalBlocked)
                {
                    return (await GetQueueAsync(sessionId, ct)) with
                    {
                        ModalBlocked = true,
                        ModalBlockedReason = outcome.RecordText ?? "Automated input is held by current dialog evidence",
                    };
                }

                if (outcome.Verdict != DeliveryVerdict.Delivered)
                {
                    // CARD-0164 B4: Mode:Now has no message row, so HandleDeliveryFailureAsync's
                    // grace (gated on messageIds) never ran. Pull-and-recheck for NoSubmitOutput /
                    // NoTranscriptRecord only — never NoComposerEvidence (Enter withheld).
                    if (outcome.Verdict is DeliveryVerdict.NoSubmitOutput
                        or DeliveryVerdict.NoTranscriptRecord)
                    {
                        var grace = await TryGraceConfirmModeNowAsync(
                            sessionId, nowBody, kind, nowBaseline, nowConfirmFrom, ct);
                        if (grace.Verdict == DeliveryVerdict.Delivered)
                        {
                            _logger.LogInformation(
                                "Mode:Now delivery to session {SessionId} grace-confirmed after a "
                                + "{Verdict} verdict — returning success with no incident",
                                sessionId, outcome.Verdict);
                            return (await GetQueueAsync(sessionId, ct)) with
                            {
                                LastDelivery = ToReceipt(grace),
                            };
                        }
                        if (grace.Different)
                        {
                            await HandleDifferentPromptAsync(sessionId, null, grace, ct);
                            throw new ConflictException(
                                $"Message delivery failed because {Describe(grace.Verdict)}. See the agent's incidents.");
                        }
                    }

                    // CARD-2849: somebody began to type during that wait. The session stays, so the message must stay too.
                    if (!IsCompactCommand(kind, nowBody)
                        && await ReadPersonsTextAsync(sessionId, kind, nowBody, ct) == PersonsText.Stands)
                    {
                        unfinished = (nowBody, nowBaseline, true, noLaterProof);
                        throw new InputDeliveryUncertainException(sessionId, noLaterProof ? null : HeldByDraftAnswer);
                    }
                    if (unfinished is not null && !await ClaudeBoxHoldsAsync(sessionId, nowBody, ct))
                        throw new InputDeliveryUncertainException(sessionId);
                    // CARD-2825: Grok took the message during a turn and writes no record of it before the end. If the text never
                    // appeared or still stands in the box, it is lost, and that is a failure like any other.
                    if (kind == AgentKind.Grok && outcome.Verdict == DeliveryVerdict.NoTranscriptRecord
                        && await _runtime.TryGetLiveSnapshotAsync(sessionId, ct) is { RenderedScreen: var after }
                        && GrokComposerScreen.IsBusy(after) && ComposerReadsEmpty(kind, after))
                        throw new InputDeliveryUncertainException(sessionId, answersQuestion
                            ? "The answer to the open question was sent, but the transcript does not show it yet"
                            : "Grok began a turn at the moment of the sending. "
                                + "The message most likely waits in Grok and goes out at the end of the turn");
                    unfinished = null;
                    await HandleDeliveryFailureAsync(sessionId, null, outcome.Verdict, ct, capturedGeneration, pointerConsumed: outcome.PointerConsumed);
                    throw new ConflictException(
                        "Message delivery could not be verified — the terminal did not accept it "
                        + $"({Describe(outcome.Verdict)}). See the agent's incidents.");
                }
            }
            catch (Exception ex) when (unfinished is not null && written.MayHaveLeft
                && InputDeliveryUncertainException.Is(ex))
            {
                // Also when the caller has gone or the connection broke during the wait: Claude compacts all the same.
                await KeepUnfinishedAsync(sessionId, unfinished.Value.Body, origin, unfinished.Value.Baseline,
                    unfinished.Value.Waits, unfinished.Value.Parks);
                throw;
            }
            finally
            {
                nowLock.Release();
            }
            return (await GetQueueAsync(sessionId, ct)) with { LastDelivery = ToReceipt(outcome) };
        }

        var sem = blockedReplyContext is null ? GetLock(sessionId) : null;
        if (sem is not null)
        {
            if (lockWait is { } bound)
            {
                if (!await sem.WaitAsync(bound, ct)) throw new SessionQueueBusyException(sessionId);
            }
            else await sem.WaitAsync(ct);
        }
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var store = blockedReplyContext ?? scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
            var now = UtcNow();

            if (sourceTaskSupervisionNoticeId is { } supervisionId)
            {
                var notice = await store.RequireSupervisionNoticeAsync(supervisionId, ct);
                if (notice.RecipientSessionId != sessionId || notice.Digest != contentDigest || notice.Body != trimmed)
                    throw new ConflictException("Supervision purpose has a different recipient or payload.");
                if (!await TaskSupervisionNoticeService.CanSendAsync(store.SupervisionNotices, notice, ct))
                {
                    await store.SaveAsync(ct);
                    return await GetQueueAsync(sessionId, ct);
                }
                var previous = await store.FindQueuedBySupervisionUntrackedAsync(supervisionId, ct);
                if (previous is not null)
                {
                    if (previous.AgentSessionId != sessionId || previous.ContentDigest != contentDigest)
                        throw new ConflictException("Supervision queue identity changed.");
                    onCreated?.Invoke(previous.Id);
                    return await GetQueueAsync(sessionId, ct);
                }
            }

            // A recovery can be claimed just before the quota refusal is adopted. This check
            // runs under the same per-session lock as insertion and inline delivery.
            if (origin == QueuedMessageOrigin.Supervision
                && await IsQuotaRetrySuppressedAsync(store, sessionId, trimmed, ct))
                return await GetQueueAsync(sessionId, ct);

            if (mentionOccurrenceId is Guid occurrenceId)
            {
                var existing = await store.FindQueuedByIdUntrackedAsync(occurrenceId, ct);
                if (existing is not null)
                {
                    ValidateMentionIdentity(existing, sessionId, contentDigest);
                    onCreated?.Invoke(existing.Id);
                    return await GetQueueAsync(sessionId, ct);
                }
            }

            if (sourceLandNotificationId is Guid notificationId)
            {
                var existing = await store.FindQueuedByLandNotificationUntrackedAsync(notificationId, ct);
                if (existing is not null)
                {
                    if (existing.AgentSessionId != sessionId || existing.ContentDigest != contentDigest)
                        throw new ConflictException("Land notification identity has a different destination or payload.");
                    onCreated?.Invoke(existing.Id);
                    if (scope.ServiceProvider.GetService<LandDeliveryBoundary>() is { } boundary)
                        await boundary.ReachedAsync("queue-existing-key", sourceTaskId ?? Guid.Empty, existing.Id, ct);
                    return await GetQueueAsync(sessionId, ct);
                }
                if (scope.ServiceProvider.GetService<LandDeliveryBoundary>() is { } absentBoundary)
                    await absentBoundary.ReachedAsync("queue-key-absent", sourceTaskId ?? Guid.Empty, notificationId, ct);
            }

            // CARD-0320: the per-session queue lock serialises two EnqueueAsync calls but used
            // to let both insert. One caller completion note per settlement: a note with the same
            // SourceTaskId+ContentDigest queued at or after the task's current CompletedAt is that
            // settlement's note, not a second turn. A later settlement (a new CompletedAt) owes its
            // own note even when the report is unchanged (CARD-1486 S3 D-4, CARD-2074). Other
            // Delegation notes keep the plain SourceTaskId+ContentDigest identity. The task stamp
            // survives queue retention.
            // An existing unstamped row is the partial-enqueue hole: repair the stamp here
            // rather than treating the queue row as proof the stamp already exists.
            if (origin == QueuedMessageOrigin.Delegation
                && sourceLandNotificationId is null
                && sourceTaskId is Guid sourced
                && !string.IsNullOrEmpty(contentDigest))
            {
                var completion = CompletionNoteStamp.IsCallerCompletionNote(origin, sourceLandNotificationId, sourced, conversationKey);
                var existingQueuedAt = await store.FindDelegationNoteQueuedAtAsync(
                    sessionId, sourced, contentDigest, completion, ct);
                if (existingQueuedAt is not null
                    || await store.DelegationStampCoversAsync(sessionId, sourced, contentDigest, completion, ct))
                {
                    if (existingQueuedAt is not null
                        && CompletionNoteStamp.IsCallerCompletionNote(
                            origin, sourceLandNotificationId, sourced, conversationKey))
                    {
                        await store.ApplyCompletionStampAsync(sourced, contentDigest, existingQueuedAt.Value, ct);
                    }

                    _logger.LogWarning(
                        "Skipping duplicate Delegation note for task {SourceTaskId} on session {SessionId} (CARD-0320)",
                        sourced, sessionId);
                    return await GetQueueAsync(sessionId, ct);
                }
            }

            if (!string.IsNullOrEmpty(capacityRecoveryActionKey))
            {
                var existingKeyed = await store.FindByCapacityKeyAsync(capacityRecoveryActionKey, ct);
                if (existingKeyed is not null)
                    return await GetQueueAsync(sessionId, ct);
            }

            if (runtimeActionKey is not null && await store.RuntimeActionKeyExistsAsync(sessionId, runtimeActionKey, ct))
                return await GetQueueAsync(sessionId, ct);

            if (sourceChannelInboundId is Guid inboundId)
            {
                var existingInbound = await store.FindQueuedByInboundUntrackedAsync(inboundId, ct);
                if (existingInbound is not null)
                {
                    onCreated?.Invoke(existingInbound.Id);
                    return await GetQueueAsync(existingInbound.AgentSessionId, ct);
                }
            }

            var nextSequence = await store.NextQueueSequenceAsync(sessionId, ct);

            var row = new SessionQueuedMessage
            {
                Id = mentionOccurrenceId ?? Guid.NewGuid(),
                SourceChannelInboundId = sourceChannelInboundId,
                AgentSessionId = sessionId,
                Body = trimmed,
                Status = QueuedMessageStatus.Pending,
                Sequence = nextSequence,
                CreatedAt = now,
                Origin = origin,
                ConversationKey = conversationKey,
                SourceTaskId = sourceTaskId,
                SourceLandNotificationId = sourceLandNotificationId,
                SourceTaskSupervisionNoticeId = sourceTaskSupervisionNoticeId,
                SourceScheduleId = sourceScheduleId,
                ContentDigest = contentDigest,
                NoteHeader = noteHeader,
                HoldUntil = holdUntil,
                ExecutionDeadlineAt = executionDeadlineAt,
                ExecutionTaskId = executionTaskId,
                SpecialistInputPolicyJson = specialistInputPolicyJson,
                CapacityRecoveryActionKey = capacityRecoveryActionKey,
                CapacityWaitId = capacityWaitId,
                ReviewThreadId = reviewThreadId,
                RuntimeActionKey = runtimeActionKey,
                ResumesPromptSequence = resumesPromptSequence,
            };
            // A producer can fit a remote brief before it knows the queue row Id. Bind the
            // pointer and bytes to that Id in the same insert; neither can then be replaced by
            // a later brief for this busy session.
            var stagedBrief = BindStagedSpill(sessionId, row);
            if (origin == QueuedMessageOrigin.Channel)
                row.Body = ChannelPromptCorrelation.Mark(row.Id, row.Body);
            store.Add(row);
            if (reviewThreadId is { } reviewTarget)
            {
                if (origin != QueuedMessageOrigin.Channel || conversationKey != $"review:{reviewTarget}")
                    throw new ValidationException(nameof(reviewThreadId), "Review dispatch requires its authorized channel identity.");
                var thread = await store.RequireReviewThreadAsync(reviewTarget, ct);
                thread.Status = ReviewThreadStatus.AwaitingAgent;
                thread.UpdatedAt = now;
                var generation = await store.RequireSessionStartedAtAsync(sessionId, ct);
                var frontier = await store.MaxTranscriptSequenceAsync(sessionId, ct) ?? 0;
                store.Add(new SessionRuntimeAction { Id = Guid.NewGuid(), AgentSessionId = sessionId,
                    AcceptedGeneration = generation, Sequence = frontier, TriggerKind = $"review:{row.Id:N}",
                    Phase = SessionRuntimeActionCoordinator.QueuePhase, CreatedAt = now, DueAt = now });
            }
            var stampCompletion = CompletionNoteStamp.IsCallerCompletionNote(
                origin, sourceLandNotificationId, sourceTaskId, conversationKey);
            await using var completionTx = stampCompletion || sourceChannelInboundId is not null || jobTarget is not null
                ? await store.BeginAsync(ct)
                : null;
            // CARD-2932: the task row stays locked until this insert commits, so a retry that clears or replaces the
            // session either committed first (and this refuses) or waits until the message is queued.
            if (jobTarget is { } queuedTarget)
                RequireJobWorker(sessionId, queuedTarget, await store.ReadJobWorkerAsync(queuedTarget.TaskId, forUpdate: true, ct));
            if (sourceChannelInboundId is Guid ownerInboundId)
            {
                if (origin != QueuedMessageOrigin.Channel || channelMemberInboundIds is not { Count: > 0 }
                    || channelMemberInboundIds[0] != ownerInboundId
                    || channelMemberInboundIds.Distinct().Count() != channelMemberInboundIds.Count)
                    throw new ValidationException(nameof(channelMemberInboundIds), "Invalid channel batch membership.");
                var members = await store.ListChannelInboundsAsync(channelMemberInboundIds, ct);
                if (members.Count != channelMemberInboundIds.Count
                    || members.Any(i => i.AgentId is null || i.QueueMessageId is not null || i.EnvelopeJson is null))
                    throw new ConflictException("Channel inbound membership changed during queue handoff.");
                foreach (var member in members)
                {
                    member.QueueMessageId = row.Id;
                    member.TransferredAt = now;
                }
            }
            if (sourceLandNotificationId is not null
                && scope.ServiceProvider.GetService<LandDeliveryBoundary>() is { } beforeCommit)
                await beforeCommit.ReachedAsync("queue-before-commit", sourceTaskId ?? Guid.Empty, sourceLandNotificationId.Value, ct);
            if (!await store.TrySaveUniqueAsync(ct))
            {
                store.Detach(row);
                if (sourceTaskSupervisionNoticeId is not null)
                {
                    var existing = await store.FindQueuedBySupervisionUntrackedAsync(sourceTaskSupervisionNoticeId.Value, ct)
                        ?? throw new InvalidOperationException("Sequence contains no elements.");
                    if (existing.AgentSessionId != sessionId || existing.ContentDigest != contentDigest)
                        throw new ConflictException("Supervision queue identity changed.");
                    onCreated?.Invoke(existing.Id);
                    return await GetQueueAsync(sessionId, ct);
                }

                if (mentionOccurrenceId is not null)
                {
                    var existing = await store.FindQueuedByIdUntrackedAsync(mentionOccurrenceId.Value, ct);
                    if (existing is null) store.RethrowUnique();
                    ValidateMentionIdentity(existing!, sessionId, contentDigest);
                    onCreated?.Invoke(existing!.Id);
                    return await GetQueueAsync(sessionId, ct);
                }

                if (sourceLandNotificationId is not null)
                {
                    var existing = await store.FindQueuedByLandNotificationUntrackedAsync(sourceLandNotificationId.Value, ct)
                        ?? throw new InvalidOperationException("Sequence contains no elements.");
                    if (existing.AgentSessionId != sessionId || existing.ContentDigest != contentDigest)
                        throw new ConflictException("Land notification identity has a different destination or payload.");
                    onCreated?.Invoke(existing.Id);
                    return await GetQueueAsync(sessionId, ct);
                }

                if (sourceChannelInboundId is not null)
                {
                    await completionTx!.RollbackAsync(ct);
                    store.DetachTracked<ChannelInbound>();
                    var existing = await store.FindQueuedByInboundUntrackedAsync(sourceChannelInboundId.Value, ct)
                        ?? throw new InvalidOperationException("Sequence contains no elements.");
                    onCreated?.Invoke(existing.Id);
                    return await GetQueueAsync(existing.AgentSessionId, ct);
                }

                store.RethrowUnique();
            }
            if (stagedBrief is not null)
                _remoteSpills?.Ack(sessionId, stagedBrief);

            if (stampCompletion && sourceTaskId is Guid completionTaskId)
                await store.ApplyCompletionStampAsync(completionTaskId, contentDigest, now, ct);

            if (completionTx is not null)
                await completionTx.CommitAsync(ct);

            if (origin == QueuedMessageOrigin.Delegation && sourceTaskId is Guid publishedTask && contentDigest is not null)
            {
                _completionNotes?.Recovery.Check(publishedTask);
                // CARD-1360 test seam. The queue-side scheduled flush is a hint, never delivery evidence.
                // Production registers the no-op boundary, so nothing is dropped there; a row whose hints
                // are lost is recovered by the fifteen-minute durable sweep in CompletionNoteWorkHostedService.
                if (_boundary?.DropWakeup("completion-schedule", row.Id) != true)
                    _completionNotes?.Recovery.ScheduleFlush(sessionId, holdUntil ?? DateTime.MinValue);
            }

            if (sourceTaskSupervisionNoticeId is not null)
                _completionNotes?.Recovery.ScheduleFlush(sessionId, DateTime.MinValue);

            onCreated?.Invoke(row.Id);
            if (sourceLandNotificationId is not null && afterLandQueueInsert is not null)
                await afterLandQueueInsert(row.Id, ct);

            // If the agent is already idle (waiting at the prompt), there is no upcoming turn-end to
            // flush on — deliver right away so the message isn't stranded. Non-Running sessions stay
            // Pending here; DeliverNextLockedAsync is the single automatic admission predicate
            // (CARD-0574 D-10). A supervision compact on a session that is stopping, stopped, or
            // failed is canceled instead of left Pending (CARD-2746). The launch path flushes the
            // queue itself the moment boot completes (FlushSessionAsync).
            var resumeReady = !deliverIfIdle || await CanWriteResumeInputAsync(store, sessionId, ct);
            var working = await ReadWorkingAsync(store, sessionId, ct);
            var stopping = session.Status is SessionStatus.Stopping or SessionStatus.Stopped or SessionStatus.Failed;
            if (deliverIfIdle
                && resumeReady
                && await _runtime.IsLiveOrUnknownAsync(session, ct)
                && !working
                && !stopping)
            {
                await DeliverNextLockedAsync(store, sessionId, ct);
            }
            else if (origin == QueuedMessageOrigin.Supervision
                && sourceTaskSupervisionNoticeId is null
                && (working || stopping))
            {
                // Cancel-not-strand (CARD-0082): a Pending /compact flushed at the *next turn end*
                // would compact a session that just became active. The same drop applies when the
                // session is already stopping (CARD-2746). A later sweep re-derives.
                row.Status = QueuedMessageStatus.Canceled;
                row.CanceledAt = UtcNow();
                await store.SaveAsync(ct);
                _logger.LogInformation(
                    "Canceled Supervision compact {MessageId} on session {SessionId}: {Reason}",
                    row.Id, sessionId, working ? "session is working" : "session is stopping");
            }
        }
        catch
        {
            if (origin == QueuedMessageOrigin.Delegation && sourceTaskId is not null)
                CompletionDeliveryFailed();
            throw;
        }
        finally
        {
            sem?.Release();
        }

        var dto = await GetQueueAsync(sessionId, ct);
        await PublishQueueChangedAsync(dto, ct);
        return dto;
    }

    /// <summary>
    /// CARD-0241: persist a Delegation (or other) queue row, then type immediately even while the
    /// session is working. Mode:Now stays row-less; this is the overlay-answer path so a later
    /// 409 can late-confirm against the stored baseline. Throws the same
    /// <see cref="ConflictException"/>s Mode:Now does when verification fails.
    /// When <paramref name="expectedOpenQuestion"/> is set, the question is pulled, then read
    /// once without a database lock. The session-row id lock is then held through
    /// a second read and the insert commit. That second read is the one that decides.
    /// <see cref="OverlayQuestionClosedException"/> means the row was not inserted.
    /// The in-memory queue gate and the session-state lease do not serialize transcript ingestion.
    /// </summary>
    public async Task<SessionQueueDto> EnqueueDeliveringNowAsync(
        Guid sessionId, string body, CancellationToken ct,
        QueuedMessageOrigin origin = QueuedMessageOrigin.Ui,
        ExpectedOpenQuestion? expectedOpenQuestion = null)
    {
        var trimmed = (body ?? string.Empty).Trim();
        if (trimmed.Length == 0)
            throw new ValidationException(nameof(body), "Message must not be empty.");

        var session = await RequireSessionAsync(sessionId, ct);
        var kind = session.AgentKind;
        if (TryGetForbiddenReason(kind, trimmed, out var forbiddenReason))
            throw new ValidationException(nameof(body), forbiddenReason);

        await RequireImmediateAdmissionAsync(session, ct);

        await using (var preScope = _scopeFactory.CreateAsyncScope())
        {
            var preStore = preScope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
            var nowCeilings = await CeilingsForSessionAsync(preStore, sessionId, ct);
            if (nowCeilings.Backend == DeliveryBackend.HerdrPane
                && await _runtime.TryGetLiveMetadataAsync(sessionId, ct) is { } nowMeta
                && string.Equals(nowMeta.AgentStatus, "blocked", StringComparison.OrdinalIgnoreCase))
            {
                throw new ConflictException(
                    $"Agent session '{sessionId}' is blocked in herdr (permission/approval UI); try again when idle.");
            }

            if (await _runtime.TryGetLiveMetadataAsync(sessionId, ct) is { } pendingMeta
                && Herdr.IsPendingUnreachable(pendingMeta.Pending))
            {
                throw new ConflictException(
                    $"Agent session '{sessionId}' cannot accept input because herdr is unreachable; try again when it is back.");
            }
        }

        var nowLock = GetLock(sessionId);
        await nowLock.WaitAsync(ct);
        DeliveryOutcome outcome;
        SessionQueuedMessage row;
        TranscriptBaseline nowBaseline;
        try
        {
            if (!await CanWriteResumeInputAsync(sessionId, ct))
                throw new ConflictException("Transcript receipt readiness is pending; input was deferred.");
            await RequireImmediateAdmissionAsync(await RequireSessionAsync(sessionId, ct), ct);
            await EnsureRulesAllowOrdinaryInputAsync(sessionId, ct, answer: expectedOpenQuestion is not null);
            await EnsureNoUnconfirmedExpectationBodyAsync(sessionId, ct);
            if (expectedOpenQuestion is not null)
            {
                // The caller's recheck already ran. This pull is the one between that recheck
                // and the insert transaction. Catch-up commits on its own context: ingestion
                // refuses an ambient transaction, and this pull must finish before the session
                // row lock below (it takes the session-state lease; the lock must not be held
                // across that lease).
                await _runtime.CatchUpTranscriptAsync(sessionId, ct);
            }

            await using var scope = _scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
            var now = UtcNow();
            var guardTx = expectedOpenQuestion is not null
                ? await store.BeginAsync(ct)
                : null;
            try
            {
                if (expectedOpenQuestion is { } expected)
                {
                    // Unlocked. A closure can still commit after this returns true.
                    if (!await AgentTaskReplyService.StillExpectedOpenQuestionAsync(
                            store.Replies, sessionId, expected, ct))
                        throw new OverlayQuestionClosedException();

                    if (OverlayQuestionInsertBoundary is not null)
                        await OverlayQuestionInsertBoundary(store, sessionId, ct);

                    // Same AgentSessions row lock ingestion takes before it commits a closure.
                    // Sessions only: never Agents (CARD-1190 locks Sessions, then Agents).
                    // Held until this transaction commits or rolls back.
                    await store.LockSessionIdAsync(sessionId, ct);
                    if (!await AgentTaskReplyService.StillExpectedOpenQuestionAsync(
                            store.Replies, sessionId, expected, ct))
                        throw new OverlayQuestionClosedException();
                }

                var nextSequence = await store.NextQueueSequenceAsync(sessionId, ct);

                row = new SessionQueuedMessage
                {
                    Id = Guid.NewGuid(),
                    AgentSessionId = sessionId,
                    Body = trimmed,
                    Status = QueuedMessageStatus.Pending,
                    Sequence = nextSequence,
                    CreatedAt = now,
                    Origin = origin,
                };
                var staged = BindStagedSpill(sessionId, row);
                if (origin == QueuedMessageOrigin.Channel)
                    row.Body = ChannelPromptCorrelation.Mark(row.Id, row.Body);
                store.Add(row);
                await store.SaveAsync(ct);
                if (guardTx is not null)
                {
                    await guardTx.CommitAsync(ct);
                    // A closure that blocked on the session row lock until this commit
                    // observed an open question at the locked read. That row stays.
                    // A closure that committed before the lock was taken is refused above.
                }

                if (staged is not null) _remoteSpills?.Ack(sessionId, staged);
            }
            finally
            {
                if (guardTx is not null)
                    await guardTx.DisposeAsync();
            }

            var nowBody = await FitQueuedAsync(store, row, row.Body,
                origin == QueuedMessageOrigin.Channel
                    ? TypedBodySpill.TryReadChannelEnvelope(row.Body)
                    : null,
                null, null, ct);
            HoldGeneratedSpillBytes(row, row.Body, nowBody);
            if (!ReferenceEquals(nowBody, trimmed) && nowBody != trimmed)
                row.Body = nowBody;
            BindGeneratedSpill(sessionId, row, nowBody);
            if (!await HoldSpillBodyForDeliveryAsync(store, sessionId, row, nowBody, ct))
                throw new ConflictException(RemoteSpillUndeliverableException.MissingBodyReason);

            nowBaseline = _verification.TranscriptConfirmEnabled
                ? await CaptureTranscriptBaselineAsync(store, sessionId, ct)
                : default;
            row.Status = QueuedMessageStatus.Sent;
            row.SentAt = now;
            row.DeliveryAttempts = 1;
            row.LastDeliveryStartedAt = now;
            row.LastDeliveryGeneration = await CaptureSessionGenerationAsync(sessionId, ct);
            row.LastDeliveryBaselineSequence = nowBaseline.Observable ? nowBaseline.MaxSequence : null;
            ClearAttemptVerdict(row);
            await store.SaveAsync(ct);

            var capturedGeneration = await CaptureSessionGenerationAsync(sessionId, ct);
            outcome = await DeliverAsync(sessionId, nowBody, ct, nowBaseline,
                pointerAttempt: PointerFor(session.AgentKind, row, capturedGeneration),
                taskLaunch: await TaskLaunchForAsync(store, row, ct));
            if (outcome.SpillWriteFailedBeforeInput)
            {
                if (!await TryCommitTaskInputFallbackAsync(store, sessionId, row, ct))
                {
                    await RevertRunAsync(store, [row]);
                    await RecordTransportFailureAsync(sessionId, new RunnerSpillWriteException(), ct);
                }
                throw new ConflictException(
                    "Runner could not write the input spill before typing; queued delivery was deferred.",
                    PhoneHomeProblemTypes.SpillWriteFailedBeforeInput);
            }
            if (outcome.Verdict == DeliveryVerdict.ForbiddenBody)
            {
                await RevertRunAsync(store, [row]);
                await HandleForbiddenBodyAsync(sessionId, [row.Id], nowBody, outcome.RecordText, ct);
                throw new ValidationException(
                    nameof(body),
                    outcome.RecordText ?? "This body is forbidden for this agent kind.");
            }

            if (outcome.Different)
            {
                await HandleDifferentPromptAsync(sessionId, [row.Id], outcome, ct);
                throw new ConflictException(
                    $"Message delivery failed because {Describe(outcome.Verdict)}. See the agent's incidents.");
            }

            if (outcome.UnavailabilityCode is not null)
            {
                store.Remove(row);
                await store.SaveAsync(CancellationToken.None);
                throw PhoneHomeInputUnavailable();
            }
            if (outcome.Verdict is DeliveryVerdict.BackendUnreachable or DeliveryVerdict.ModalBlocked)
            {
                // CARD-2488: ModalBlocked was withheld before the first byte, the same refund as an
                // unreachable backend. The row stays queued for the flush, uncharged and alive.
                row.Status = QueuedMessageStatus.Pending;
                row.SentAt = null;
                row.DeliveryAttempts = 0;
                row.LastDeliveryStartedAt = null;
                row.LastDeliveryGeneration = null;
                row.LastDeliveryBaselineSequence = null;
                ClearAttemptVerdict(row);
                await store.SaveAsync(ct);
                if (outcome.Verdict == DeliveryVerdict.ModalBlocked)
                    return (await GetQueueAsync(sessionId, ct)) with
                    {
                        ModalBlocked = true,
                        ModalBlockedReason = outcome.RecordText,
                    };
                throw new ConflictException(
                    $"Agent session '{sessionId}' cannot accept input because its terminal host is unreachable; try again when it is back.");
            }

            if (outcome.Verdict == DeliveryVerdict.SpillBodyMissing)
                throw new ConflictException(RemoteSpillUndeliverableException.MissingBodyReason);
            if (outcome.SubmitWithheld)
            {
                // CARD-2488: the typed body keeps custody (Sent, no verdict) and the session is
                // not killed; recovery settles it from the transcript or presses Enter only.
                throw new ConflictException(
                    $"The message was typed but its submitting Enter was withheld ({outcome.RecordText}); "
                    + "it stays in flight and a later pass presses Enter only.");
            }
            if (outcome.Verdict == DeliveryVerdict.Delivered)
            {
                if (AcceptedByCompleteUserPrompt(outcome))
                    await store.RecordCompletionReceiptsAsync([row], ct);
                StampAttemptVerdict([row], DeliveryVerdict.Delivered, UtcNow(),
                    releaseSpillBody: AcceptedByCompleteUserPrompt(outcome));
                await SaveDeliveredAsync(store, sessionId, [row], outcome, ct);
            }
            else
            {
                await HandleDeliveryFailureAsync(sessionId, [row.Id], outcome.Verdict, ct, capturedGeneration,
                    pointerConsumed: outcome.PointerConsumed,
                    heldByDraft: outcome.HeldByDraft || outcome.NoBox, mayHaveArrived: outcome.NoBox);
                await using var verifyScope = _scopeFactory.CreateAsyncScope();
                var verifyStore = verifyScope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
                var persisted = await verifyStore.FindMessageStatusAsync(row.Id, ct);
                if (persisted == QueuedMessageStatus.Sent)
                {
                    _logger.LogInformation(
                        "Overlay Now delivery to session {SessionId} grace-confirmed after a {Verdict} verdict",
                        sessionId, outcome.Verdict);
                    return (await GetQueueAsync(sessionId, ct)) with
                    {
                        LastDelivery = ToReceipt(DeliveryOutcome.Confirmed(DeliveryConfirmedBy.Transcript)),
                    };
                }

                throw new ConflictException(outcome.NoBox ? NoBoxAnswer + "." : outcome.HeldByDraft ? HeldByDraftAnswer + "."
                    : "Message delivery could not be verified — the terminal did not accept it "
                    + $"({Describe(outcome.Verdict)}). See the agent's incidents.");
            }
        }
        finally
        {
            nowLock.Release();
        }

        return (await GetQueueAsync(sessionId, ct)) with { LastDelivery = ToReceipt(outcome) };
    }

    /// <summary>Pending and unconfirmed Sent messages, plus whether the agent is currently working.</summary>
    /// <remarks>Built for every change of the queue, also under its lock, so it does not look at the terminal for a parked row.</remarks>
    public async Task<SessionQueueDto> GetQueueAsync(Guid sessionId, CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        return await BuildQueueDtoAsync(
            scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>(), sessionId, MaxAttempts, ct);
    }

    /// <summary>The queue for a reader: a parked row says what works now (<see cref="DescribeParkedAsync"/>).</summary>
    public async Task<SessionQueueDto> GetQueueAsync(Guid sessionId, long since, int limit, CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
        return await BuildQueueDtoAsync(store, sessionId, MaxAttempts, since, limit, null, ct, look: true);
    }

    /// <summary>Remove a pending message before it is delivered.</summary>
    public async Task<SessionQueueDto> CancelAsync(Guid sessionId, Guid messageId, CancellationToken ct)
    {
        var canceled = await CancelUnderLockAsync(
            sessionId, messageId, m => m.Status == QueuedMessageStatus.Pending, ct);
        if (canceled is null)
            throw new NotFoundException(nameof(SessionQueuedMessage), messageId);

        return await GetQueueAsync(sessionId, ct);
    }

    /// <summary>
    /// Prepend <paramref name="prefix"/> to a still-Pending, never-typed message and re-fit it
    /// to <paramref name="ceiling"/>. CARD-0074: the check-note sweep uses this so a task that
    /// settled while the note sat in the queue is marked, not silently delivered as live.
    ///
    /// <para>Same lock, same scoped context, same re-check-under-the-lock shape as
    /// <see cref="CancelAsync"/>. A read-modify-write from the sweep's own scope races
    /// <c>FlushAsync</c>: the flush reads <c>head.Body</c> into memory and stamps Sent in a later
    /// SaveChanges, and an amend landing in that gap makes the stored body disagree with what
    /// was typed — exactly the disagreement CARD-0055/CARD-0024 exist to detect, which can then
    /// trigger the always-on kill on a false <c>NoTranscriptRecord</c>.</para>
    ///
    /// <para>Returns false when the row is gone, no longer Pending, already typed
    /// (<c>DeliveryAttempts != 0</c>), or already carries the prefix. The caller decides what
    /// to say; this only applies it safely.</para>
    /// </summary>
    public async Task<bool> AmendPendingBodyAsync(
        Guid sessionId, Guid messageId, string prefix, int ceiling, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(prefix))
            return false;

        var applied = false;
        var sem = GetLock(sessionId);
        await sem.WaitAsync(ct);
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
            var message = await store.FindMessageTrackedAsync(messageId, sessionId, ct);
            if (message is null)
                return false;

            if (message.Status != QueuedMessageStatus.Pending || message.DeliveryAttempts != 0)
                return false;
            if (message.MaintenanceKind != RemoteControlMaintenanceKind.None)
                return false;

            var intro = prefix.TrimEnd();
            if (message.Body.StartsWith(intro, StringComparison.Ordinal))
                return false;

            message.Body = PrependWithinCeiling(intro, message.Body, ceiling);
            await store.SaveAsync(ct);
            applied = true;
        }
        finally
        {
            sem.Release();
        }

        if (applied)
        {
            var dto = await GetQueueAsync(sessionId, ct);
            await PublishQueueChangedAsync(dto, ct);
        }

        return applied;
    }

    /// <summary>
    /// Cancels a still-Pending message only if it has never been typed. The superseded-check sweep
    /// uses the same lock and re-check-under-lock shape as <see cref="CancelAsync"/> so it cannot
    /// race a flush that has already captured the body for delivery.
    /// </summary>
    public async Task<bool> CancelPendingIfUntypedAsync(Guid sessionId, Guid messageId, CancellationToken ct) =>
        await CancelUnderLockAsync(
            sessionId, messageId,
            m => m.Status == QueuedMessageStatus.Pending && m.DeliveryAttempts == 0, ct) == true;

    /// <summary>
    /// CARD-0747. <see cref="CancelPendingIfUntypedAsync(Guid, Guid, CancellationToken)"/> for the land
    /// notification scan: with <paramref name="lockWait"/> it waits at most that long for the lock and
    /// throws <see cref="SessionQueueBusyException"/>, as the scan's enqueue does (CARD-1705).
    /// </summary>
    public async Task<bool> CancelPendingIfUntypedAsync(Guid sessionId, Guid messageId, CancellationToken ct, TimeSpan? lockWait) =>
        await CancelUnderLockAsync(
            sessionId, messageId,
            m => m.Status == QueuedMessageStatus.Pending && m.DeliveryAttempts == 0, ct, lockWait) == true;

    // A late insert missed the standing switch. Use the same ordered queue gates
    // as AgentControlService and move only the still-unattempted, keyed row.
    internal async Task<bool> CarryPendingCompletionAsync(SessionQueuedMessage row, Guid successor, CancellationToken ct)
    {
        var sessions = new[] { row.AgentSessionId, successor }.Order().ToArray();
        var acquired = 0;
        try
        {
            foreach (var session in sessions)
            {
                if (!await GetLock(session).WaitAsync(AgentTaskLandNotificationService.ScanQueueLockWait, ct))
                    throw new SessionQueueBusyException(session);
                acquired++;
            }
            await using var scope = _scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
            var sequence = await store.NextQueueSequenceAsync(successor, ct);
            return await store.SetBased.UpdateAsync<SessionQueuedMessage>(
                m => m.Id == row.Id && m.AgentSessionId == row.AgentSessionId
                    && m.SourceLandNotificationId == row.SourceLandNotificationId && m.ContentDigest == row.ContentDigest
                    && m.Status == QueuedMessageStatus.Pending && m.DeliveryAttempts == 0,
                [ColumnValue<SessionQueuedMessage>.Of(m => m.AgentSessionId, successor),
                 ColumnValue<SessionQueuedMessage>.Of(m => m.Sequence, sequence),
                 ColumnValue<SessionQueuedMessage>.Of(m => m.WithholdCount, 0),
                 ColumnValue<SessionQueuedMessage>.Of(m => m.FirstWithheldAt, (DateTime?)null),
                 ColumnValue<SessionQueuedMessage>.Of(m => m.LastWithheldAt, (DateTime?)null),
                 ColumnValue<SessionQueuedMessage>.Of(m => m.LastWithholdReason, (string?)null)], ct) == 1;
        }
        finally
        {
            while (acquired > 0) GetLock(sessions[--acquired]).Release();
        }
    }

    /// <summary>
    /// Test seam for the CARD-0747 eligibility race. Invoked after this session's queue lock is held
    /// and before the expiry write, so a witness can retry the source task or publish a land note in
    /// the gap the selection query already passed. Production leaves it null.
    /// </summary>
    internal Func<ISessionMessageQueueStore, CancellationToken, Task>? BeforeAgedExpiryRecheck { get; set; }

    /// <summary>
    /// One locked page of an aged-queue cancel: how many ids the lock covered, how long it was held,
    /// and how many of those ids were published. The publish itself happens after the lock is released.
    /// </summary>
    internal readonly record struct AgedExpiryBatch(int RowsUnderLock, long LockHeldMilliseconds, int PublishedIds);

    /// <summary>
    /// Test seam. Production leaves it null. A scale witness reads one record per locked page.
    /// </summary>
    internal Action<AgedExpiryBatch>? OnAgedExpiryBatch { get; set; }

    /// <summary>
    /// CARD-0747 aged queue rows. Each page is at most <see cref="AgedQueueRowExpiry.BatchSize"/> ids,
    /// one lock hold, then one bounded publish of those ids and a pending count. Message bodies are
    /// not loaded and not published. After the lock is held the full rule is read again
    /// (<paramref name="eligibilityCutoff"/>, terminal source, no open land note, no provider-wait,
    /// no capacity wait, never typed) and applied as one conditional update, so a source retried or a
    /// note published while the lock was waited for is left Pending. Rows are marked Canceled, never
    /// deleted. Returns the ids it canceled.
    /// </summary>
    public async Task<IReadOnlyList<Guid>> CancelPendingIfUntypedAsync(Guid sessionId, IReadOnlyCollection<Guid> messageIds,
        CancellationToken ct, TimeSpan? lockWait, DateTime eligibilityCutoff)
    {
        var canceled = new List<Guid>();
        if (messageIds.Count == 0)
            return canceled;
        foreach (var page in messageIds.Chunk(AgedQueueRowExpiry.BatchSize))
            canceled.AddRange(await CancelEligiblePageAsync(sessionId, page, ct, lockWait, eligibilityCutoff));
        return canceled;
    }

    private async Task<IReadOnlyList<Guid>> CancelEligiblePageAsync(Guid sessionId, Guid[] page, CancellationToken ct,
        TimeSpan? lockWait, DateTime eligibilityCutoff)
    {
        var canceled = new List<Guid>();
        var sem = GetLock(sessionId);
        if (lockWait is { } bound)
        {
            if (!await sem.WaitAsync(bound, ct)) throw new SessionQueueBusyException(sessionId);
        }
        else
            await sem.WaitAsync(ct);
        var hold = Stopwatch.StartNew();
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
            if (BeforeAgedExpiryRecheck is { } mutate)
                await mutate(store, ct);
            var now = UtcNow();
            var ids = page.ToList();
            var eligibleIds = await store.ListAgedEligibleIdsAsync(eligibilityCutoff, sessionId, ids, ct);
            if (eligibleIds.Count > 0)
            {
                var written = await store.CancelAgedEligibleAsync(eligibilityCutoff, sessionId, eligibleIds, now, ct);
                if (written == eligibleIds.Count)
                    canceled.AddRange(eligibleIds);
                else
                    canceled.AddRange(await store.ListNowCanceledAsync(eligibleIds, ct));
            }
        }
        finally
        {
            hold.Stop();
            sem.Release();
        }

        if (canceled.Count > 0)
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
            var pending = await store.CountPendingAsync(sessionId, ct);
            await PublishExpiryAsync(sessionId, canceled, pending, ct);
        }
        OnAgedExpiryBatch?.Invoke(new AgedExpiryBatch(page.Length, hold.ElapsedMilliseconds, canceled.Count));
        return canceled;
    }

    private async Task PublishExpiryAsync(Guid sessionId, IReadOnlyList<Guid> canceledIds, int pendingRemaining, CancellationToken ct)
    {
        try
        {
            await _eventBus.PublishToGroupAsync(
                AgentSessionGroups.Session(sessionId), "SessionQueueExpiry",
                new SessionQueueExpiryNotice(sessionId, canceledIds, pendingRemaining), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to publish queue expiry for session {SessionId}", sessionId);
        }
    }

    /// <summary>
    /// CARD-2694: cancels the relaunch continues still pending and untyped on the session and returns
    /// the oldest one's interrupted prompt, which the new launch's continue takes over.
    /// </summary>
    public async Task<long?> TakeOverPendingResumeContinuesAsync(Guid sessionId, CancellationToken ct)
    {
        var sem = GetLock(sessionId);
        await sem.WaitAsync(ct);
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
            var earlier = (await store.ListPendingTrackedAsync(sessionId, ct))
                .Where(m => m.ResumesPromptSequence != null && m.DeliveryAttempts == 0)
                .OrderBy(m => m.Sequence).ToList();
            if (earlier.Count == 0)
                return null;
            var now = UtcNow();
            foreach (var message in earlier)
            {
                message.Status = QueuedMessageStatus.Canceled;
                message.CanceledAt = now;
            }
            await store.SaveAsync(ct);
            return earlier[0].ResumesPromptSequence;
        }
        finally
        {
            sem.Release();
        }
    }

    /// <summary>
    /// CARD-0354: after boot successfully arms remote-control (or finds the bridge already live),
    /// drop leftover queued <c>/remote-control</c> rows. Health-watch enqueues that body WhenIdle
    /// as Ui origin; a kill/restart leaves the row on the persistent session, and delivering it
    /// again after the preamble already armed opens the CARD-0292 management menu. The body also
    /// writes no UserPrompt, so CARD-0055 used to <c>NoTranscriptRecord</c>-kill the always-on
    /// agent — the ClaudeBot-Antiphon restart loop.
    /// </summary>
    public async Task<int> CancelPendingRemoteControlAsync(Guid sessionId, CancellationToken ct)
    {
        var sem = GetLock(sessionId);
        await sem.WaitAsync(ct);
        var canceled = 0;
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
            var pending = await store.ListPendingTrackedAsync(sessionId, ct);
            if (pending.Count == 0)
                return 0;

            var now = UtcNow();
            foreach (var message in pending)
            {
                if (message.MaintenanceKind == RemoteControlMaintenanceKind.AutomaticArm
                    && message.DeliveryAttempts == 0
                    && message.MaintenanceResult is RemoteControlArmResult.Requested
                        or null)
                {
                    message.Status = QueuedMessageStatus.Canceled;
                    message.CanceledAt = now;
                    message.MaintenanceSlotActive = false;
                    canceled++;
                    continue;
                }

                if (message.MaintenanceKind != RemoteControlMaintenanceKind.None)
                    continue;
                if (message.DeliveryAttempts != 0)
                    continue;
                if (message.Origin is QueuedMessageOrigin.Ui or QueuedMessageOrigin.Channel)
                    continue;
                if (!string.Equals(FirstCommandToken(message.Body), "/remote-control", StringComparison.OrdinalIgnoreCase))
                    continue;
                message.Status = QueuedMessageStatus.Canceled;
                message.CanceledAt = now;
                canceled++;
            }

            if (canceled > 0)
                await store.SaveAsync(ct);
        }
        finally
        {
            sem.Release();
        }

        if (canceled > 0)
        {
            _logger.LogInformation(
                "Canceled {Count} leftover queued /remote-control on session {SessionId} (CARD-0354)",
                canceled, sessionId);
            await PublishQueueChangedAsync(await GetQueueAsync(sessionId, ct), ct);
        }

        return canceled;
    }

    /// <summary>
    /// Cancel still-Pending copies of a schedule (CARD-0057 D3). One outstanding copy per
    /// recurring schedule: a daily prompt that missed three days delivers once on boot.
    /// </summary>
    public async Task<IReadOnlyList<Guid>> CancelPendingBySourceScheduleAsync(
        Guid sourceScheduleId, CancellationToken ct)
    {
        List<(Guid SessionId, Guid MessageId)> pending;
        await using (var scope = _scopeFactory.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
            pending = (await store.ListPendingByScheduleAsync(sourceScheduleId, ct))
                .Select(m => (m.SessionId, m.MessageId))
                .ToList();
        }

        var canceled = new List<Guid>(pending.Count);
        foreach (var (sessionId, messageId) in pending)
        {
            if (await CancelPendingIfUntypedAsync(sessionId, messageId, ct))
                canceled.Add(messageId);
        }

        return canceled;
    }

    /// <summary>
    /// CARD-0091. Cancels a message only if it is still Pending and parked while its session lock
    /// is held. A Send-now or late confirm that marked it Sent first wins; an earlier human Drop
    /// simply returns false.
    /// </summary>
    public async Task<bool> CancelParkedIfStaleAsync(Guid sessionId, Guid messageId, CancellationToken ct) =>
        await CancelUnderLockAsync(
            sessionId, messageId,
            m => m.Status == QueuedMessageStatus.Pending && m.DeliveryAttempts >= MaxAttempts, ct) == true;

    /// <summary>
    /// The single cancel write primitive. A null result means the row did not exist; false means
    /// it existed but no longer met the caller's precondition. The lock is shared with all queue
    /// delivery paths, so a caller's evidence is always rechecked immediately before the write.
    /// </summary>
    private async Task<bool?> CancelUnderLockAsync(
        Guid sessionId,
        Guid messageId,
        Func<SessionQueuedMessage, bool> when,
        CancellationToken ct,
        TimeSpan? lockWait = null)
    {
        var canceled = false;
        var sem = GetLock(sessionId);
        if (lockWait is { } bound)
        {
            if (!await sem.WaitAsync(bound, ct)) throw new SessionQueueBusyException(sessionId);
        }
        else
            await sem.WaitAsync(ct);
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
            var message = await store.FindMessageTrackedAsync(messageId, sessionId, ct);
            if (message is null)
                return null;

            if (!when(message))
                return false;

            message.Status = QueuedMessageStatus.Canceled;
            message.CanceledAt = UtcNow();
            await store.SaveAsync(ct);
            canceled = true;
        }
        finally
        {
            sem.Release();
        }

        if (canceled)
            await PublishQueueChangedAsync(await GetQueueAsync(sessionId, ct), ct);
        return canceled;
    }

    /// <summary>
    /// Keep the prefix whole and trim the original body's tail when the pair exceeds the
    /// ceiling. The banner is worth more to the reader than the last block of a snapshot
    /// they have just been told is historical.
    /// </summary>
    internal static string PrependWithinCeiling(string prefix, string body, int ceiling)
    {
        var intro = prefix.TrimEnd() + "\n\n";
        if (ceiling < 1)
            ceiling = 1;
        if (intro.Length >= ceiling)
            return intro[..ceiling];
        var room = ceiling - intro.Length;
        return body.Length <= room ? intro + body : intro + body[..room];
    }

    // A queue snapshot can describe a hold. Confirmation includes reconciliation of an earlier attempt.
    public async Task<SessionQueueDto> RequireSendNowAsync(Guid sessionId, Guid messageId, CancellationToken ct)
    {
        var result = await SendNowAsync(sessionId, messageId, ct);
        if (result.LastDelivery is not null) return result;
        var reason = result.ModalBlockedReason ?? "No new submission was confirmed";
        var row = result.Messages.FirstOrDefault(m => m.Id == messageId);
        throw new ConflictException(row is null ? reason : SendNowHold(reason, row.CreatedAt));
    }

    private async Task<SessionQueueDto> ReconciledQueueAsync(Guid sessionId, SessionQueuedMessage message, CancellationToken ct)
    {
        var queue = await GetQueueAsync(sessionId, ct);
        await PublishQueueChangedAsync(queue, ct);
        return message.DeliveryVerdict is DeliveryVerdict.Delivered or DeliveryVerdict.LateConfirmed
            ? queue with { LastDelivery = ToReceipt(DeliveryOutcome.Confirmed(DeliveryConfirmedBy.Transcript)) }
            : queue;
    }

    // Ordinary replies share the event key. Both inline and spilled corrections carry
    // the task marker and the REFINEMENT header written by DelegationReportFormatter.
    private static bool IsRefinementBody(string body, Guid? task = null) =>
        DelegationReportFormatter.TryReadTaskMarkerId(body) is { } id
        && (task is null || id == DelegationReportFormatter.Short(task.Value))
        && body.StartsWith($"[antiphon-task:{id}] REFINEMENT", StringComparison.Ordinal);

    private static bool IsCorrection(SessionQueuedMessage message) =>
        message.Origin == QueuedMessageOrigin.Delegation
        && (MidTurnInterruptPolicy.IsRefinementKey(message.ConversationKey)
            || AgentTaskInputService.TryParseConversationKey(message.ConversationKey, out var task, out _)
            && IsRefinementBody(message.Body, task));

    private string SendNowHold(string reason, DateTime createdAt) =>
        $"{reason}. Message waiting for {Math.Max(0, (int)(UtcNow() - createdAt).TotalMinutes)} minutes.";

    // CARD-2825. Text and one Enter wait in Grok for the end of the turn (measured in CARD-0355: a row, and no record).
    // Another Enter is Grok's "send now", and a submit in an older version ended the turn. See C2825GrokRunningTurnTests.
    private const string GrokInTurn = "Grok cannot safely take input while working without risking interruption";

    /// <summary>
    /// CARD-2825: how long a typed message may wait for the end of a turn in Grok. A Grok that hangs looks the same, so
    /// somebody must hear of it then.
    /// </summary>
    internal static readonly TimeSpan WaitInGrokLimit = TimeSpan.FromMinutes(60);

    /// <summary>
    /// CARD-2835: a Grok in its turn draws several times a second, also during a silent command (measured with 1.0.41). If it
    /// shows a running turn and its terminal printed nothing for this long, it hangs. A gap of half of it between two
    /// readings, such as the sleep of a machine, starts the count again.
    /// </summary>
    internal static readonly TimeSpan FrozenGrokAfter = TimeSpan.FromMinutes(5);

    // In memory only: a restart of the server starts the count again.
    private readonly ConcurrentDictionary<Guid, (DateTime Generation, long Counter, DateTime Since, DateTime Last)> _still = new();

    // The counter of a terminal that has stood still for long enough, otherwise null. A herdr counter does not mean this. The
    // runner serves its last picture and counter also while it has no connection to the terminal, and then says Pending.
    private async Task<long?> ReadFrozenCounterAsync(ISessionMessageQueueStore store, Guid sessionId, DateTime generation,
        CancellationToken ct)
    {
        if (await store.FindSessionUntrackedAsync(sessionId, ct) is not { SessionBackend: SessionBackend.PtyHost }
            || await _runtime.TryGetLiveMetadataAsync(sessionId, ct) is not { Pending: null, LastSequence: var counter })
        {
            _still.TryRemove(sessionId, out _);
            return null;
        }
        var now = UtcNow();
        if (!_still.TryGetValue(sessionId, out var seen) || seen.Generation != generation || seen.Counter != counter
            || now - seen.Last > FrozenGrokAfter / 2)
            seen = (generation, counter, now, now);
        _still[sessionId] = seen with { Last = now };
        return now - seen.Since >= FrozenGrokAfter
            && await store.FindAgentByPersistentSessionAsync(sessionId.ToString("D"), ct) is { AlwaysOn: true } ? counter : null;
    }

    // The message was typed and may have arrived. It is not typed again: a person decides. A record that comes later still
    // confirms it. The session is not restarted, unless its terminal still stands at frozenCounter after the last look.
    private async Task<FlushResult> ParkTypedAsync(ISessionMessageQueueStore store, Guid sessionId,
        IReadOnlyList<SessionQueuedMessage> run, DateTime? generation, CancellationToken ct, long? frozenCounter = null)
    {
        foreach (var message in run)
            message.DeliveryAttempts = MaxAttempts;
        await store.SaveAsync(ct);
        await HandleDeliveryFailureAsync(sessionId, run.Select(m => m.Id).ToList(), DeliveryVerdict.NoTranscriptRecord,
            ct, generation, heldByDraft: true, mayHaveArrived: true, frozenCounter: frozenCounter);
        return FlushResult.Failed;
    }

    private async Task<bool> IsGrokInTurnAsync(ISessionMessageQueueStore store, Guid sessionId, CancellationToken ct) =>
        await ReadWorkingAsync(store, sessionId, ct) || await ShowsBusyGrokAsync(sessionId, ct);

    private async Task<bool> ShowsBusyGrokAsync(Guid sessionId, CancellationToken ct) =>
        GrokComposerScreen.IsBusy((await _runtime.TryGetLiveSnapshotAsync(sessionId, ct))?.RenderedScreen);

    /// <summary>Promote one row. A withheld attempt returns the queue without a delivery receipt.</summary>
    public async Task<SessionQueueDto> SendNowAsync(Guid sessionId, Guid messageId, CancellationToken ct)
    {
        DeliveryOutcome outcome;
        var sem = GetLock(sessionId);
        await sem.WaitAsync(ct);
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
            var message = await store.FindMessageTrackedAsync(messageId, sessionId, ct)
                ?? throw new NotFoundException(nameof(SessionQueuedMessage), messageId);

            if (message.Status != QueuedMessageStatus.Pending)
                throw new ConflictException("Message is no longer pending.");

            if (message.MaintenanceKind is RemoteControlMaintenanceKind.AutomaticArm
                or RemoteControlMaintenanceKind.LegacyUnclassified)
            {
                throw new ConflictException(
                    "This remote-control maintenance request cannot be forced through SendNow.");
            }

            var session = await RequireSessionAsync(sessionId, ct);
            await RequireImmediateAdmissionAsync(session, ct);
            if (!await CanWriteResumeInputAsync(store, sessionId, ct))
                return await GetQueueAsync(sessionId, ct);
            if (StandingResumeNote.IsNote(message)
                && (await CaptureSessionGenerationAsync(sessionId, ct) is not { } noteGeneration
                    || message.RuntimeActionKey != StandingResumeNote.Key(noteGeneration)))
                return await GetQueueAsync(sessionId, ct);
            var beforeCall = store.CaptureValues(message);
            await EnsureRulesAllowOrdinaryInputAsync(sessionId, ct);
            await EnsureNoUnconfirmedExpectationBodyAsync(sessionId, ct);

            if (await ReadDialogWithholdAsync(store, sessionId,
                includeOverflow: !WasTyped(message, AgentKind.ClaudeCode), ct) is { } sendNowWithhold)
            {
                if (sendNowWithhold.ChargeAttempt)
                    await ChargeDurableWithholdAsync(store, sessionId, sendNowWithhold.Text, ct);
                return await BuildQueueDtoAsync(store, sessionId, MaxAttempts, 0, PendingNotePageDefault,
                    sendNowWithhold.Text, ct);
            }

            // Same late-confirm as the automatic paths: a previously attempted message whose body
            // is already in the transcript went in, and re-typing it here would put it in twice.
            // Truncated is also "handled" — the body submitted, so re-typing would double-send.
            if ((await LateConfirmAttemptedMessagesAsync(store, sessionId, [message], ct)).Handled > 0)
                return await ReconciledQueueAsync(sessionId, message, ct);

            if (!await SupervisionInputCurrentAsync(store, message, ct))
                return await GetQueueAsync(sessionId, ct);

            var correction = IsCorrection(message);
            if (session.AgentKind == AgentKind.Grok && await IsGrokInTurnAsync(store, sessionId, ct))
                throw new ConflictException(SendNowHold(GrokInTurn + ". " + (message.DeliveryAttempts < MaxAttempts
                    ? "The message stays in the queue and goes out at the end of the turn"
                    : "The message stays in the queue. Send it again after the turn"), message.CreatedAt));

            var ceilings = await CeilingsForSessionAsync(store, sessionId, ct);
            if (await RecoverPointerAsync(store, sessionId, [message], ceilings, session.AgentKind, ct) is not null)
                return await ReconciledQueueAsync(sessionId, message, ct);

            // A manual promotion can also finish a paste left by a previous attempt.
            var typed = WasTyped(message, session.AgentKind);
            if (typed && !correction
                && await ReadPersonsTextAsync(sessionId, session.AgentKind, message.Body, ct) == PersonsText.Stands)
                throw new ConflictException(SendNowHold(HeldByDraftAnswer, message.CreatedAt));
            if (session.AgentKind == AgentKind.ClaudeCode && (correction || typed))
            {
                var reading = await ClassifyTypedComposerAsync(sessionId, session.AgentKind, [(message.Id, message.Body)], ct);
                if (typed && ComposerStillHoldsTypedBody(reading.Finding)
                    && !DeliveryGenerationChanged(message, SessionGeneration.Normalize(session.StartedAt)))
                {
                    await EnterOnlyConfirmLockedAsync(store, sessionId, [message], message.Body, ct, ceilings,
                        sendingCorrectionNow: correction);
                    return await ReconciledQueueAsync(sessionId, message, ct);
                }
                if (reading.Finding != TypedComposerFinding.Clear)
                    throw new ConflictException(SendNowHold("Claude has a draft or no readable empty composer", message.CreatedAt));
                if (typed && IsCompactCommand(session.AgentKind, message.Body)
                    && !DeliveryGenerationChanged(message, session.StartedAt))
                    throw new ConflictException("This /compact was already typed in this session generation.");
            }
            else if (typed && !correction && !DeliveryGenerationChanged(message, SessionGeneration.Normalize(session.StartedAt))
                && await HowToRetryAsync(sessionId, session.AgentKind, message.Body, ct) is var retry and not Retry.Type)
            {
                if (retry == Retry.Wait)
                    throw new ConflictException(SendNowHold("The message was typed before and may still stand in the "
                        + "terminal, whose input box cannot be read. Look at the session first", message.CreatedAt));
                await EnterOnlyConfirmLockedAsync(store, sessionId, [message], message.Body, ct, ceilings, boxNotEmpty: true);
                return await ReconciledQueueAsync(sessionId, message, ct);
            }
            else if (correction)
            {
                var screen = (await _runtime.TryGetLiveSnapshotAsync(sessionId, ct))?.RenderedScreen;
                if (screen is null || !ComposerReadsEmpty(session.AgentKind, screen))
                    throw new ConflictException(SendNowHold("Draft or no readable empty composer", message.CreatedAt));
            }

            var firstCompletion = FirstCompletionAttempt(message);
            async Task<bool> RetiredAsync(ITransactionScope? claim = null)
            {
                var result = await RetireObsoleteEndsAsync(store, [message], ct, claim, beforeCall);
                if (result == FlushResult.Recompose) _completionNotes?.TryEnqueue(sessionId);
                return result is not null;
            }
            if (firstCompletion && await RetiredAsync())
                return await BuildQueueDtoAsync(store, sessionId, MaxAttempts, ct);

            var baseline = await CaptureTranscriptBaselineAsync(store, sessionId, ct);
            ChannelPromptCorrelation.PrepareFirstAttempt(message);
            var sendNowBody = await FitQueuedAsync(store, message, message.Body,
                message.Origin == QueuedMessageOrigin.Channel
                    ? TypedBodySpill.TryReadChannelEnvelope(message.Body)
                    : null,
                null, null, ct);
            HoldGeneratedSpillBytes(message, message.Body, sendNowBody);
            BindGeneratedSpill(sessionId, message, sendNowBody);
            if (!await HoldSpillBodyForDeliveryAsync(store, sessionId, message, sendNowBody, ct))
                throw new ConflictException(RemoteSpillUndeliverableException.MissingBodyReason);
            if (sendNowBody == message.Body && !await EnsureLocalSpillFilesAsync(store, sessionId, [message], sendNowBody, ct))
            {
                await store.ChargeDurableWithholdAsync(sessionId, ISessionMessageQueueStore.InboxFileUnwritable, UtcNow(), ct, [message.Id]);
                throw new ConflictException("The message's text could not be written to the session's inbox folder; nothing was typed.");
            }
            message.Body = sendNowBody;
            if (await CancelExpiredBriefsAsync(store, [message], ct))
                return await BuildQueueDtoAsync(store, sessionId, MaxAttempts, ct);
            await using var claim = firstCompletion ? await store.BeginOrJoinAsync(ct) : null;
            if (claim is not null && await RetiredAsync(claim))
                return await BuildQueueDtoAsync(store, sessionId, MaxAttempts, ct);
            var startedAt = UtcNow();
            BootPromptDeliveryHistory.RecordAttempt(store.BootHistory, message, startedAt);
            message.Status = QueuedMessageStatus.Sent;
            message.SentAt = startedAt;
            message.DeliveryAttempts++;
            message.LastDeliveryStartedAt = startedAt;
            message.LastDeliveryGeneration = await CaptureSessionGenerationAsync(sessionId, ct);
            message.LastDeliveryBaselineSequence = baseline.Observable ? baseline.MaxSequence : null;
            ClearAttemptVerdict(message);
            await store.SaveAsync(ct);
            if (claim is not null) await claim.CommitAsync(ct);
            if (await CancelJustClaimedExpiredBriefsAsync(store, [message], ct))
                return await BuildQueueDtoAsync(store, sessionId, MaxAttempts, ct);
            var capturedGeneration = await CaptureSessionGenerationAsync(sessionId, ct);
            try
            {
                outcome = await DeliverAsync(sessionId, sendNowBody, ct, baseline,
                    correction: correction,
                    firstInputDeadlineAt: FirstInputDeadline([message]),
                    pointerAttempt: PointerFor(session.AgentKind, message),
                    resumeNote: StandingResumeNote.IsNote(message),
                    taskLaunch: await TaskLaunchForAsync(store, message, ct));
            }
            catch (OptionalBriefExpiredException)
            {
                await CancelJustClaimedExpiredBriefsAsync(store, [message], ct);
                return await BuildQueueDtoAsync(store, sessionId, MaxAttempts, ct);
            }
            if (outcome.SpillWriteFailedBeforeInput)
            {
                if (!await TryCommitTaskInputFallbackAsync(store, sessionId, message, ct))
                {
                    await RevertRunAsync(store, [message]);
                    await RecordTransportFailureAsync(sessionId, new RunnerSpillWriteException(), ct);
                }
                throw new ConflictException(
                    "Runner could not write the input spill before typing; queued delivery was deferred.",
                    PhoneHomeProblemTypes.SpillWriteFailedBeforeInput);
            }
            if (outcome.UnavailabilityCode is not null)
            {
                // A pre-body refusal did not consume this attempt. Restore every scalar, including
                // the OLD baseline/verdict and spill, rather than clearing prior delivery evidence.
                BootPromptDeliveryHistory.DiscardUnwrittenAttempt(store.BootHistory, message);
                store.RestoreValues(message, beforeCall);
                await store.SaveAsync(CancellationToken.None);
                throw PhoneHomeInputUnavailable();
            }
            if (outcome.Verdict is DeliveryVerdict.ModalBlocked or DeliveryVerdict.BackendUnreachable)
            {
                // CARD-2488: withheld before the first byte, the same as the pre-check withhold
                // above. Not a delivery failure, so restore the row and charge nothing.
                BootPromptDeliveryHistory.DiscardUnwrittenAttempt(store.BootHistory, message);
                store.RestoreValues(message, beforeCall);
                await store.SaveAsync(CancellationToken.None);
                if (outcome.Verdict == DeliveryVerdict.BackendUnreachable)
                    throw new ConflictException(SendNowHold("Herdr unreachable, no input sent", message.CreatedAt));
                return await GetQueueAsync(sessionId, ct) with
                {
                    ModalBlocked = true,
                    ModalBlockedReason = outcome.RecordText,
                };
            }
            if (outcome.Verdict == DeliveryVerdict.SpillBodyMissing)
                throw new ConflictException(RemoteSpillUndeliverableException.MissingBodyReason);
            if (outcome.Verdict == DeliveryVerdict.ForbiddenBody)
            {
                await HandleForbiddenBodyAsync(sessionId, [message.Id], sendNowBody, outcome.RecordText, ct);
                throw new ValidationException(
                    "body",
                    outcome.RecordText ?? "This body is forbidden for this agent kind.");
            }
            if (outcome.Different)
            {
                await HandleDifferentPromptAsync(sessionId, [message.Id], outcome, ct);
                throw new ConflictException(
                    $"Message delivery failed because {Describe(outcome.Verdict)}. The message has been parked in the queue.");
            }
            // Claude can consume an in-turn submission after the synchronous receipt window.
            if (correction && session.AgentKind == AgentKind.ClaudeCode && outcome.Verdict == DeliveryVerdict.NoTranscriptRecord)
                throw new ConflictException(SendNowHold("Typed but unconfirmed. Do not resend", message.CreatedAt));
            if (outcome.SubmitWithheld)
            {
                // CARD-2488: the typed body keeps custody (Sent, no verdict); recovery presses Enter only.
                var held = await GetQueueAsync(sessionId, ct);
                await PublishQueueChangedAsync(held, ct);
                return held;
            }
            if (outcome.Verdict != DeliveryVerdict.Delivered)
            {
                await HandleDeliveryFailureAsync(sessionId, [message.Id], outcome.Verdict, ct, capturedGeneration,
                    pointerConsumed: outcome.PointerConsumed,
                    heldByDraft: outcome.HeldByDraft || outcome.NoBox, mayHaveArrived: outcome.NoBox);
                var disposition = await ReadReceiptAttemptDispositionAsync(sessionId, [message.Id], ct);
                if (disposition.Deferred || (StandingResumeNote.IsNote(message) && disposition.Confirmed))
                {
                    var retained = await GetQueueAsync(sessionId, ct);
                    await PublishQueueChangedAsync(retained, ct);
                    return retained;
                }
                throw new ConflictException(SendNowHold(outcome.NoBox ? NoBoxAnswer : outcome.HeldByDraft ? HeldByDraftAnswer
                    : "Message delivery could not be verified — the terminal did not accept it "
                    + $"({Describe(outcome.Verdict)}). The message has been returned to the queue", message.CreatedAt));
            }

            if (AcceptedByCompleteUserPrompt(outcome))
                await store.RecordCompletionReceiptsAsync([message], ct);
            StampAttemptVerdict([message], DeliveryVerdict.Delivered, UtcNow(),
                releaseSpillBody: AcceptedByCompleteUserPrompt(outcome));
            await SaveDeliveredAsync(store, sessionId, [message], outcome, ct);
            LogCheckTranscriptConfirmation(message, outcome.HasCompleteUserPrompt);
        }
        finally
        {
            sem.Release();
        }

        var dto = await GetQueueAsync(sessionId, ct);
        await PublishQueueChangedAsync(dto, ct);
        return dto with { LastDelivery = ToReceipt(outcome) };
    }

    /// <summary>
    /// Called when a session reaches a turn-end (idle). Delivers the next queued message if any; otherwise
    /// the agent has completely finished, so broadcast <c>SessionFinished</c>.
    /// </summary>
    public Task<SessionQueueTurnEndResult> OnTurnEndAsync(Guid sessionId, CancellationToken ct) =>
        OnTurnEndCoreAsync(sessionId, null, ct);

    internal async Task<SessionQueueTurnEndResult> OnRuntimeActionAsync(SessionRuntimeAction action,
        bool superseded, CancellationToken ct)
    {
        if (!superseded) return await OnTurnEndCoreAsync(action.AgentSessionId, action, ct);
        // The coordinator has checked generation and completed routing. Transfer only the
        // input wakeup to the newer request, preserving this boundary's notification and
        // the action's separately persisted late-confirm publication phase.
        if (action.TurnBoundary) await PublishFinishedAsync(action.AgentSessionId, ct);
        return new(new HashSet<Guid>(), new HashSet<Guid>());
    }

    private async Task<SessionQueueTurnEndResult> OnTurnEndCoreAsync(Guid sessionId, SessionRuntimeAction? action, CancellationToken ct)
    {
        FlushResult flush;
        var lateConfirmed = new LateConfirmCollector();
        var sem = GetLock(sessionId);
        await sem.WaitAsync(ct);
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
            if (!await CanWriteResumeInputAsync(store, sessionId, ct))
                return lateConfirmed.ToResult() with { Deferred = true };
            // Cancel-not-strand: a Supervision /compact that sat through a turn must not fire now.
            if (action is not null)
            {
                // Receipt verdicts and their exact publication obligation share SaveChanges.
                await store.RequireRuntimeActionAsync(action.Id, ct);
                var session = await store.FindSessionUntrackedAsync(sessionId, ct);
                if (session is null || session.StartedAt != action.AcceptedGeneration) return lateConfirmed.ToResult();
                if (await store.HasEarlierRuntimeActionAsync(
                        sessionId, action.Id, SessionRuntimeActionCoordinator.QueuePhase,
                        SessionRuntimeActionCoordinator.ChannelReplyDebt, ct)
                    || (session.Status == SessionStatus.Running && session.GrokRulesState != GrokRulesState.Failed
                        && await ReadWorkingAsync(store, sessionId, ct)))
                    return lateConfirmed.ToResult() with { Deferred = true };
            }
            var receipts = await ReconcileDeliveredSpillsLockedAsync(store, sessionId, ct);
            lateConfirmed.Record(receipts);
            await CancelPendingSupervisionLockedAsync(store, sessionId, "turn-end", ct);
            flush = await DeliverNextLockedAsync(store, sessionId, ct, lateConfirmed);
            if (flush == FlushResult.Nothing && receipts.Confirmed > 0)
                flush = FlushResult.LateConfirmed;
            if (action is not null && flush == FlushResult.Nothing && lateConfirmed.TemporarilyBlocked
                && await store.AnyPendingAsync(sessionId, ct))
                return lateConfirmed.ToResult() with { Deferred = true };
        }
        finally
        {
            sem.Release();
        }

        if (flush == FlushResult.Nothing && (action is null || action.TurnBoundary))
        {
            await PublishFinishedAsync(sessionId, ct);
        }
        else if (flush != FlushResult.Nothing)
        {
            // Delivered (queue shrank) or Failed (message reverted to Pending) — either way the
            // queue view changed. A failed flush is NOT "finished".
            await PublishQueueChangedAsync(await GetQueueAsync(sessionId, ct), ct);
        }

        return lateConfirmed.ToResult();
    }

    /// <summary>
    /// Stranded-queue watchdog (called periodically by the session-health hosted service): delivers
    /// pending messages that have been sitting on an IDLE, live, always-on session longer than
    /// <see cref="DeliveryVerificationSettings.StrandedAgeSeconds"/>. This is the redelivery half of
    /// delivery verification — after a verification failure kills a wedged session and the
    /// supervisor resumes it (same session id), nothing else would flush the reverted message until
    /// the next turn end, which an idle session never produces. Flush and page lost deliveries
    /// before spending time on missing incidents.
    /// </summary>
    public async Task<int> FlushStrandedQueuesAsync(CancellationToken ct)
    {
        try
        {
            var flushed = await FlushStrandedQueuesCoreAsync(ct);
            await PageLostDeliveriesAsync(null, ct);
            return flushed;
        }
        finally
        {
            await RecoverDeliveryIncidentsAsync(ct);
        }
    }

    private async Task<int> FlushStrandedQueuesCoreAsync(CancellationToken ct)
    {
        // CARD-1892: receipt/attention work must outlive the retry discovery window
        // and must not depend on an idle screen, a rules ACK, or an always-on owner.
        List<Guid> unknownSessions;
        await using (var scope = _scopeFactory.CreateAsyncScope())
            unknownSessions = await scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>()
                .ListComposerlessUnknownSessionIdsAsync(ct);
        foreach (var sessionId in unknownSessions)
        {
            var sem = GetLock(sessionId);
            await sem.WaitAsync(ct);
            FlushResult? result;
            try
            {
                await using var scope = _scopeFactory.CreateAsyncScope();
                result = await HoldComposerlessUnknownLockedAsync(
                    scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>(), sessionId, ct);
            }
            finally
            {
                sem.Release();
            }
            if (result is FlushResult.LateConfirmed or FlushResult.Failed)
                await PublishQueueChangedAsync(await GetQueueAsync(sessionId, ct), ct);
        }

        // A delivered spill owes a receipt, not another input attempt. Discover it before the
        // ordinary Pending/InterruptedSent early return and all input-admission gates.
        List<Guid> receiptSessions;
        await using (var scope = _scopeFactory.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
            receiptSessions = await store.ListDistinctSessionIdsAsync(QueueAttention.DeliveredSpillAwaitingReceipt, ct);
        }
        foreach (var sessionId in receiptSessions)
        {
            var sem = GetLock(sessionId);
            await sem.WaitAsync(ct);
            LateConfirmCounts receipts;
            try
            {
                await using var scope = _scopeFactory.CreateAsyncScope();
                var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
                receipts = await ReconcileDeliveredSpillsLockedAsync(store, sessionId, ct);
            }
            finally
            {
                sem.Release();
            }
            if (receipts.Confirmed > 0)
                await PublishQueueChangedAsync(await GetQueueAsync(sessionId, ct), ct);
        }

        var now = UtcNow();
        var cutoff = now - TimeSpan.FromSeconds(_verification.StrandedAgeSeconds);
        var interruptedAge = now - InterruptedAttemptAge;
        var interruptedFloor = now - InterruptedAttemptWindow;
        await ParkForgottenAsync(now, ct);

        List<Guid> candidates;
        await using (var scope = _scopeFactory.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
            // CARD-0501 re-review R2: discovery is <see cref="QueueAttention.NeedsAttention"/> and
            // nothing else. This query used to carry its own hand-written filter, and the hand-written
            // filter excluded rows at the attempts cap on EVERY arm — right for a Pending row (parking
            // means exactly "no automatic retry", and a session whose only pending message is parked
            // must not even be woken up for it), wrong for an interrupted Sent one. A crashed Sent row
            // at the cap has NOT parked yet: it still owes a late-confirm and a revert to the visible
            // parked shape, and the flush path it would reach withholds the Enter on its own. Excluding
            // it from discovery meant a session holding only that row was never brought into scope at
            // all, and the row sat Sent forever — past this sweep, past ParkedMessageSweepService (which
            // reads Pending-at-the-cap), past everything but an unrelated direct flush.
            var maxAttempts = MaxAttempts;
            var scopedSessionIds = await store.ListDistinctSessionIdsAsync(
                QueueAttention.NeedsAttention(maxAttempts, cutoff, interruptedAge, interruptedFloor), ct);
            if (scopedSessionIds.Count == 0)
                return 0;

            // Always-on agents' sessions: their composer is guaranteed fresh after a
            // verification-failure restart, so re-typing cannot double up. Other sessions keep
            // their pending messages visible for a human to resend — EXCEPT delegation briefs,
            // which no human is watching: a delegate whose boot brief stranded sits at an idle
            // prompt forever (live miss 2026-08-09, CARD-0003). A stranded-then-reverted brief is
            // safe to re-type: a transport failure never reached the terminal, and a verification
            // failure withheld the submitting Enter.
            var keys = scopedSessionIds.Select(id => id.ToString("D")).ToList();
            var alwaysOnKeys = await store.ListAlwaysOnPersistentSessionIdsAsync(keys, ct);
            var machineOriginSessionIds = await store.ListDistinctSessionIdsAmongAsync(
                scopedSessionIds,
                QueueAttention.MachineOriginNeedsAttention(maxAttempts, cutoff, interruptedAge, interruptedFloor), ct);
            candidates = alwaysOnKeys.Select(Guid.Parse)
                .Union(machineOriginSessionIds)
                .ToList();
        }

        if (candidates.Count == 0)
            return 0;

        // CARD-0679 (review 87af1bf6): an unknown phone-home session keeps its queued work moving;
        // a runner that is really unreachable leaves the row Pending (BackendUnreachable).
        var sweep = await _runtime.ListSweepCandidatesAsync(includeUnknownRemote: true, ct);
        await using (var candidateScope = _scopeFactory.CreateAsyncScope())
        {
            var candidateStore = candidateScope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
            var sessions = await candidateStore.ListRunningBindingsAsync(candidates, ct);
            candidates = sessions.Where(s => _runtime.IsAcceptedRunnerBinding(s.RunnerId)
                    && sweep.KeepsQueuedWork(s.Id, s.RunnerId))
                .Select(s => s.Id).ToList();
        }
        var flushed = 0;
        foreach (var sessionId in candidates)
        {
            ct.ThrowIfCancellationRequested();
            var result = FlushResult.Nothing;
            var sem = GetLock(sessionId);
            await sem.WaitAsync(ct);
            try
            {
                await using var scope = _scopeFactory.CreateAsyncScope();
                var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
                if (await CanWriteResumeInputAsync(store, sessionId, ct) && !await ReadWorkingAsync(store, sessionId, ct))
                    result = await DeliverNextLockedAsync(store, sessionId, ct);
            }
            catch (Exception ex) when (RunnerDeadline.Expired(ex, ct))
            {
                _logger.LogDebug("Stranded queue deferred after runner deadline for session {SessionId}", sessionId);
                continue;
            }
            finally
            {
                sem.Release();
            }

            if (result == FlushResult.Delivered)
            {
                flushed++;
                _logger.LogInformation(
                    "Stranded-queue watchdog delivered a pending message to idle session {SessionId}", sessionId);
            }

            // A late-confirm is not a delivery — nothing was typed — but the queue still changed.
            if (result is FlushResult.Delivered or FlushResult.LateConfirmed)
                await PublishQueueChangedAsync(await GetQueueAsync(sessionId, ct), ct);
        }

        return flushed;
    }

    /// <summary>
    /// Deliver pending messages to a session that just finished booting. The launch paths call
    /// this right after their boot typing completes, because the enqueue path deliberately
    /// refuses to type into a Starting session — without this nudge a fresh delegate's brief
    /// would wait for the stranded-queue watchdog's next sweep.
    /// </summary>
    /// <param name="lockWait">
    /// CARD-1716: null waits for the session's queue lock however long a delivery holds it. The channel
    /// wake worker passes a bound: if the lock is still held when it expires, nothing is done and
    /// <see cref="SessionQueueBusyException"/> is thrown.
    /// </param>
    public Task FlushSessionAsync(Guid sessionId, CancellationToken ct, TimeSpan? lockWait = null) =>
        FlushSessionReportingDeliveryAsync(sessionId, ct, lockWait);

    /// <summary>
    /// <see cref="FlushSessionAsync"/>, reporting whether this flush completed a delivery
    /// (CARD-1150 F10/F11, <see cref="CompletedInput"/>). After a completed delivery the recipient
    /// may be Working, so the resumed launch treats its later bookkeeping as best-effort.
    /// </summary>
    internal async Task<bool> FlushSessionReportingDeliveryAsync(Guid sessionId, CancellationToken ct, TimeSpan? lockWait = null)
    {
        var sem = GetLock(sessionId);
        if (lockWait is { } bound)
        {
            if (!await sem.WaitAsync(bound, ct)) throw new SessionQueueBusyException(sessionId);
        }
        else await sem.WaitAsync(ct);
        FlushResult result;
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
            // Boot is not the moment to compact — cancel-not-strand, a later sweep re-derives.
            var receipts = await ReconcileDeliveredSpillsLockedAsync(store, sessionId, ct);
            await CancelPendingSupervisionLockedAsync(store, sessionId, "boot-flush", ct);
            result = await CanWriteResumeInputAsync(store, sessionId, ct) && !await ReadWorkingAsync(store, sessionId, ct)
                ? await DeliverNextLockedAsync(store, sessionId, ct)
                : FlushResult.Nothing;
            if (result == FlushResult.Nothing && receipts.Confirmed > 0)
                result = FlushResult.LateConfirmed;
        }
        finally
        {
            sem.Release();
        }

        if (result != FlushResult.Nothing)
            await PublishQueueChangedAsync(await GetQueueAsync(sessionId, ct), ct);
        return CompletedInput(result);
    }

    /// <summary>
    /// CARD-1150 F10/F11, the one input rule of the resumed launch: only a delivery whose result is
    /// <see cref="FlushResult.Delivered"/> (typed and its submission confirmed) leaves the
    /// recipient possibly Working. Every refusal, failure verdict, late confirmation and exception
    /// yields another result or propagates, so the launch keeps its pre-S2 failure path. No
    /// delivery step marks input on its own; a new result or verdict is false until classified.
    /// </summary>
    internal static bool CompletedInput(FlushResult result) => result == FlushResult.Delivered;

    /// <summary>CARD-1150 F11: the only verdict that returns <see cref="FlushResult.Delivered"/>.</summary>
    internal static bool CompletedDelivery(DeliveryVerdict verdict) => verdict == DeliveryVerdict.Delivered;

    /// <summary>CARD-1150 F11: the only local-command result that becomes a Delivered verdict.</summary>
    internal static bool CompletedLocalCommand(LocalCommandTypeResult typed) => typed == LocalCommandTypeResult.Sent;

    /// <summary>
    /// NARROW flush for a manual compaction boundary (CARD-0041): deliver the next queued message
    /// if the session is idle, and nothing else. A manual boundary IS a turn end for the working
    /// rule — without a flush here, messages queued before the compaction sit until the stranded
    /// watchdog's next sweep, which only serves always-on sessions (the CARD-0029 delegation brief
    /// is the live case), and a session that never takes another turn never flushes at all.
    ///
    /// Deliberately NOT <see cref="OnTurnEndAsync"/>: an empty queue must NOT publish
    /// <c>SessionFinished</c> (every idle /compact would fire a spurious "Agent finished" toast —
    /// the SessionFinishedDuplicateTests domain), and the channel/review/task dispatchers must NOT
    /// run (task settlement would be attempted against the STALE pre-compaction report, the exact
    /// mis-settle CARD-0029 warns about). Compaction is not a report.
    /// </summary>
    public async Task FlushIfIdleAsync(Guid sessionId, CancellationToken ct)
    {
        var result = FlushResult.Nothing;
        var sem = GetLock(sessionId);
        await sem.WaitAsync(ct);
        try
        {
            result = await FlushIfIdleLockedAsync(sessionId, ct);
        }
        finally
        {
            sem.Release();
        }

        if (result != FlushResult.Nothing)
            await PublishQueueChangedAsync(await GetQueueAsync(sessionId, ct), ct);
    }

    private async Task<FlushResult> FlushIfIdleLockedAsync(Guid sessionId, CancellationToken ct)
    {
        var result = FlushResult.Nothing;
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
        var receipts = await ReconcileDeliveredSpillsLockedAsync(store, sessionId, ct);
        if (await CanWriteResumeInputAsync(store, sessionId, ct) && !await ReadWorkingAsync(store, sessionId, ct))
        {
            // A pending auto-compact after a *manual* compact is redundant; drop it.
            await CancelPendingSupervisionLockedAsync(store, sessionId, "idle-flush", ct);
            result = await DeliverNextLockedAsync(store, sessionId, ct);
        }
        if (result == FlushResult.Nothing && receipts.Confirmed > 0)
            result = FlushResult.LateConfirmed;
        return result;
    }

    /// <summary>Replace an optional completion only while it can still win the delivery claim.</summary>
    public async Task<string?> TryApplyDistillationAsync(
        DistillRequest request, string digest, string distilled, CancellationToken ct)
    {
        if (request.Mode != OutputDistillerMode.Apply) return "shadow";
        if (request.QueuedMessageId is not Guid noteId) return "note-missing";
        if (_timeProvider.GetUtcNow() >= request.DeadlineAt) return "deadline";
        using var budget = new ExecutionBudget(request.DeadlineAt, _timeProvider, ct);
        try
        {
            var token = budget.Token;
            await using var scope = _scopeFactory.CreateAsyncScope();
            var queue = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
            return await queue.WithinStatementTimeoutAsync(async () =>
            {
                var sessionId = await queue.FindMessageSessionIdAsync(noteId, token);
                if (sessionId is not Guid session) return "note-missing";
                // Disk validation consumes the original request budget, before the delivery/DB locks.
                // Read an untracked snapshot so the locked read below actually observes a changed path.
                var snapshot = await queue.FindTaskUntrackedAsync(request.TaskId, token);
                var reports = scope.ServiceProvider.GetService<IAgentReportStore>();
                var usablePath = snapshot is not null && reports is not null
                    && await reports.IsUsableAsync(snapshot.ResultFilePath, snapshot.Result ?? "", token)
                        ? snapshot.ResultFilePath : null;
                IReadOnlyList<string> attachments;
                try { attachments = snapshot is null ? [] : DeliverableBundleService.ListAttachableFiles(snapshot); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return "metadata-unavailable"; }
                if (AfterReportValidationAsync is not null) await AfterReportValidationAsync(token);
                var sem = GetLock(session);
                await sem.WaitAsync(token);
                try
                {
                    if (_timeProvider.GetUtcNow() >= request.DeadlineAt) return "deadline";
                    await using var transaction = await queue.BeginAsync(token);
                    var milliseconds = Math.Max(1, (long)(request.DeadlineAt - _timeProvider.GetUtcNow()).TotalMilliseconds)
                        .ToString(System.Globalization.CultureInfo.InvariantCulture);
                    await queue.SetLocalStatementTimeoutAsync(milliseconds, token);
                    // The source row lock also orders this decision against full-report polling.
                    var source = await queue.LockAgentTaskForUpdateAsync(request.TaskId, token);
                    var note = await queue.LockQueuedMessageForUpdateAsync(noteId, token);
                    if (source is null || note is null) return "note-missing";
                    // CARD-0544 D-9: only a Completion obligation's keyed row may be distilled; every other
                    // keyed kind keeps its immutable Body. The rendering freezes with the first attempt, so
                    // the unclaimed-row check below is also what rejects a late replacement.
                    var keyedProfiled = note.SourceLandNotificationId is Guid keyedId
                        && await queue.IsProfiledCompletionObligationAsync(keyedId, token);
                    if (note.SourceLandNotificationId != null && !keyedProfiled
                        || note.SourceTaskId != request.TaskId || note.ContentDigest != digest
                        || note.Origin != QueuedMessageOrigin.Delegation
                        || DelegationNoteDigest.Compute(source.Result ?? source.FailureReason ?? "") != digest)
                        return "identity";
                    if (note.Status != QueuedMessageStatus.Pending || note.DeliveryAttempts != 0) return "delivery-claimed";
                    if (source.LastPolledResultHash == digest) return "full-report-read";
                    if (source.DeliverableBundleDir != snapshot?.DeliverableBundleDir
                        || source.DeliverablePdfPath != snapshot?.DeliverablePdfPath) return "metadata-changed";
                    if (BeforeDistillationUpdateAsync is not null) await BeforeDistillationUpdateAsync(token);
                    if (_timeProvider.GetUtcNow() >= request.DeadlineAt) return "deadline";
                    var header = string.IsNullOrWhiteSpace(note.NoteHeader) ? "" : note.NoteHeader.TrimEnd();
                    var selectedPath = source.ResultFilePath == usablePath && source.Result == snapshot?.Result
                        ? usablePath : null;
                    var body = DelegationReportFormatter.BuildDistilledNoteBody(header, distilled, source, selectedPath, attachments);
                    var deadline = request.DeadlineAt.UtcDateTime;
                    var changed = await queue.ApplyDistilledBodyAsync(noteId, body, deadline, token);
                    if (changed == 0 || _timeProvider.GetUtcNow() >= request.DeadlineAt) return "deadline";
                    await transaction.CommitAsync(token);
                    return (string?)null;
                }
                finally { sem.Release(); }
            }, ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && budget.Token.IsCancellationRequested) { return "deadline"; }
        catch (QueueStatementTimeoutException) { return "deadline"; }
    }

    private async Task CancelPendingSupervisionLockedAsync(
        ISessionMessageQueueStore store, Guid sessionId, string reason, CancellationToken ct)
    {
        var pending = await store.ListPendingSupervisionCompactsAsync(sessionId, ct);
        if (pending.Count == 0)
            return;

        var now = UtcNow();
        foreach (var message in pending)
        {
            message.Status = QueuedMessageStatus.Canceled;
            message.CanceledAt = now;
        }
        await store.SaveAsync(ct);
        _logger.LogInformation(
            "Canceled {Count} Supervision compact(s) on session {SessionId} ({Reason})",
            pending.Count, sessionId, reason);
    }

    // The DB session status is the ready gate: Starting means the launch's ready probe has not
    // yet seen an idle composer, so nothing may type into the terminal (see EnqueueAsync).
    private async Task<bool> IsAcceptingInputAsync(Guid sessionId, CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
        return await store.SessionIsRunningAsync(sessionId, ct);
    }

    internal enum FlushResult { Nothing, Delivered, Failed, LateConfirmed, Recompose }

    private async Task EnsureRulesAllowOrdinaryInputAsync(Guid sessionId, CancellationToken ct, bool answer = false)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
        var session = await store.RequireSessionUntrackedAsync(sessionId, ct);
        // The turn waits for the answer and a due rules read waits for the turn, so the answer goes first.
        if (GrokRulesRefreshService.IsClosed(session) && !(answer && session.GrokRulesState == GrokRulesState.Pending))
            throw new ConflictException(session.GrokRulesFailure ?? await GrokRulesRefreshService.PendingRefusalAsync(
                    scope.ServiceProvider.GetRequiredService<IGrokRulesStore>(), session, UtcNow(), ct),
                session.GrokRulesState == GrokRulesState.Failed
                    ? (session.GrokRulesFailure?.Split(':')[0] ?? "grok_rules_initialization_failed")
                    : "grok_rules_initialization_pending");
        if (session.AgentKind != AgentKind.ClaudeCode) return;
        var floor = UtcNow() - CompactReceiptWindow;
        var attempts = await store.ListTrackedForSessionAsync(sessionId, m => m.LastDeliveryStartedAt > floor
            && (m.Status == QueuedMessageStatus.Pending || m.Status == QueuedMessageStatus.Sent && m.DeliveryVerdict == null), false, ct);
        if (attempts.Any(m => IsCompactCommand(session.AgentKind, m.Body) && !DeliveryGenerationChanged(m, session.StartedAt)))
            throw new ConflictException("Waiting for Claude to finish /compact.");
    }

    // Claims and delivers the oldest pending message (caller holds the per-session lock). With
    // batching enabled, a CONTIGUOUS head run of Channel-origin messages from the SAME conversation
    // coalesces into one delivery under the batch markers (OpenClaw's 'collect' model): a run of 1
    // is literally today's behaviour; UI/System messages and conversation changes break the run, so
    // cross-origin FIFO order is preserved and operator messages keep 1:1 turns.
    // Null generation is reserved for pre-migration rows: only a launch after their typing
    // proves the old composer gone. Missing evidence must never authorize cancellation.
    private static bool DeliveryGenerationChanged(SessionQueuedMessage message, DateTime currentGeneration) =>
        message.LastDeliveryGeneration is { } generation
            ? !SessionGeneration.Equal(generation, currentGeneration)
            : message.LastDeliveryStartedAt is { } started
                && SessionGeneration.Compare(currentGeneration, started) > 0;

    // CARD-2742: a row whose body may stand in the composer. A charged attempt was typed, and so
    // was a Claude attempt that CARD-0103 refunded after its body went out (the refund keeps
    // LastDeliveryStartedAt; a pre-byte refund clears it). Codex and Grok keep the charged rule.
    private static bool WasTyped(SessionQueuedMessage message, AgentKind kind) =>
        message.DeliveryAttempts > 0
        || (kind == AgentKind.ClaudeCode && message.LastDeliveryStartedAt is not null);

    // True when a Pending row that this flush is NOT going to deliver may still be holding the
    // composer: it was typed at least once, its typing belongs to the CURRENT generation, and the
    // CARD-0650 composer reading says the box is not clear. That is the same reading Enter-only
    // recovery uses, so the two cannot disagree. A collapsed paste occupies the Claude box as
    // "[Pasted text #N]" with the body head off screen; the head match used to call that empty.
    //
    // An unreadable snapshot or an unreadable Claude box holds too: "the composer cannot be shown
    // empty" is the same answer RecoverDeliveryRunLockedAsync gives, and guessing empty is the
    // direction that corrupts a delivery rather than delaying one.
    private async Task<bool> HeldBackTypingBlocksTheComposerAsync(
        Guid sessionId,
        AgentKind kind,
        IReadOnlyList<SessionQueuedMessage> pending,
        IReadOnlyList<SessionQueuedMessage> deliverable,
        DateTime sessionGeneration,
        CancellationToken ct)
    {
        var deliverableIds = deliverable.Select(m => m.Id).ToHashSet();
        var heldBack = pending
            .Where(m => !deliverableIds.Contains(m.Id))
            .Where(m => (m.DeliveryAttempts > 0 || (IsCodexPointer(kind, m) && m.LastDeliveryStartedAt != null))
                && !DeliveryGenerationChanged(m, sessionGeneration))
            .ToList();
        if (heldBack.Count == 0)
            return false;

        if (heldBack.Any(m => IsCodexPointer(kind, m))) return true;

        return await TypedBodiesBlockComposerAsync(
            sessionId, kind, heldBack.Select(m => (m.Id, m.Body)).ToArray(), "held-back message", ct);
    }

    // CARD-0266: cancellation changes queue bookkeeping, never the terminal's composer. Any
    // submitted UserPrompt after the typing floor proves that composer was emptied, regardless
    // of its text; this is release evidence, not a delivery verdict for the canceled message.
    private async Task<bool> CanceledTypingBlocksTheComposerAsync(
        ISessionMessageQueueStore store, Guid sessionId, AgentKind kind, DateTime generation, CancellationToken ct)
    {
        var canceled = await store.ListCanceledTypingAsync(sessionId, generation, ct);
        var bufferedPointer = false;
        var unrecorded = new List<(Guid Id, string Body)>();
        foreach (var message in canceled.Where(m => !DeliveryGenerationChanged(m, generation)))
            if ((message.DeliveryAttempts > 0 || IsCodexPointer(kind, message))
                && !await TryFindAnyUserPromptAboveAsync(store, sessionId, message, ct))
            {
                unrecorded.Add((message.Id, message.Body));
                bufferedPointer |= IsCodexPointer(kind, message);
            }
        if (unrecorded.Count == 0)
            return false;

        return await TypedBodiesBlockComposerAsync(sessionId, kind, unrecorded, "canceled message", ct, bufferedPointer);
    }

    private Task<bool> TryFindAnyUserPromptAboveAsync(
        ISessionMessageQueueStore store, Guid sessionId, SessionQueuedMessage message, CancellationToken ct)
    {
        if (message.LastDeliveryBaselineSequence is { } floor)
            return store.AnyUserPromptAboveAsync(sessionId, floor, ct);
        if (message.LastDeliveryStartedAt is { } started)
        {
            var tolerance = TimeSpan.FromSeconds(
                Math.Max(0, _verification.UnobservableBaselineConfirmClockToleranceSeconds));
            var confirmFrom = started - tolerance;
            return store.AnyUserPromptAtOrAfterAsync(sessionId, confirmFrom, ct);
        }
        // No floor cannot establish that an unrelated historical prompt followed this typing.
        return Task.FromResult(false);
    }

    private async Task<bool> CancelDeadBriefsAsync(ISessionMessageQueueStore store,
        IEnumerable<SessionQueuedMessage> messages, DateTime currentGeneration, CancellationToken ct)
    {
        var pending = messages.Where(m => m.Status == QueuedMessageStatus.Pending
            && m.ExecutionTaskId != null).ToList();
        var changed = await CancelExpiredBriefsAsync(store, pending, ct);
        var taskIds = pending.Where(m => m.Status == QueuedMessageStatus.Pending)
            .Select(m => m.ExecutionTaskId!.Value).Distinct().ToList();
        if (taskIds.Count == 0) return changed;
        var tasks = (await store.ListTaskStatusesAsync(taskIds, ct)).ToDictionary(t => t.Id);
        foreach (var message in pending.Where(m => m.Status == QueuedMessageStatus.Pending))
        {
            if (!tasks.TryGetValue(message.ExecutionTaskId!.Value, out var task)
                || !AgentTaskService.IsSettled(task.Status))
                continue;
            var untyped = message.DeliveryAttempts == 0;
            if (!untyped && !DeliveryGenerationChanged(message, currentGeneration))
                continue;

            message.Status = QueuedMessageStatus.Canceled;
            message.CanceledAt = UtcNow();
            changed = true;
            _logger.LogInformation(
                "Canceled orphaned brief {MessageId} for terminal task {TaskId} ({Status}): {Reason}",
                message.Id, task.Id.ToString("N")[..8], task.Status,
                untyped ? "never typed" : "delivery generation changed");
        }
        if (changed) await store.SaveAsync(ct);
        return changed;
    }

    // Human SendNow and first-input deadline checks deliberately retain expiry-only semantics.
    private async Task<bool> CancelExpiredBriefsAsync(ISessionMessageQueueStore store,
        IEnumerable<SessionQueuedMessage> messages, CancellationToken ct)
    {
        var expired = messages.Where(m => m.Status == QueuedMessageStatus.Pending
            && m.ExecutionDeadlineAt <= UtcNow() && m.DeliveryAttempts == 0
            && m.ExecutionTaskId != null).ToList();
        foreach (var message in expired)
        {
            message.Status = QueuedMessageStatus.Canceled;
            message.CanceledAt = UtcNow();
            var completedAt = UtcNow();
            var token = Guid.NewGuid();
            await store.CancelDispatchedOptionalWorkAsync(message.ExecutionTaskId!.Value, completedAt, token, ct);
        }
        if (expired.Count > 0) await store.SaveAsync(ct);
        return expired.Count > 0;
    }

    /// <summary>Test barrier after disk validation, before taking delivery ownership.</summary>
    internal Func<CancellationToken, Task>? AfterReportValidationAsync { get; set; }
    internal Func<CancellationToken, Task>? BeforeDistillationUpdateAsync { get; set; }

    // Only this invocation knows the first claim has not typed anything yet. Recovered
    // attempts must never use this path: their first byte may already be in the composer.
    private async Task<bool> CancelJustClaimedExpiredBriefsAsync(ISessionMessageQueueStore store,
        IEnumerable<SessionQueuedMessage> messages, CancellationToken ct)
    {
        var expired = messages.Where(m => m.Status == QueuedMessageStatus.Sent
            && m.DeliveryAttempts == 1 && m.ExecutionTaskId != null
            && m.ExecutionDeadlineAt <= UtcNow()).ToList();
        foreach (var message in expired)
        {
            BootPromptDeliveryHistory.DiscardUnwrittenAttempt(store.BootHistory, message);
            message.Status = QueuedMessageStatus.Pending;
            message.SentAt = null;
            message.DeliveryAttempts = 0;
        }
        return await CancelExpiredBriefsAsync(store, expired, ct);
    }

    private sealed class OptionalBriefExpiredException : Exception;

    private static DateTime? FirstInputDeadline(IEnumerable<SessionQueuedMessage> messages) =>
        messages.Where(m => m.DeliveryAttempts == 1 && m.ExecutionTaskId != null)
            .Select(m => m.ExecutionDeadlineAt).Min();

    private async Task<bool> IsQuotaRetrySuppressedAsync(
        ISessionMessageQueueStore store, Guid sessionId, string body, CancellationToken ct)
    {
        var shortId = DelegationReportFormatter.TryReadTaskMarkerId(body);
        if (shortId is null)
            return false;
        var tasks = await store.ListSessionQuotaTasksAsync(sessionId, ct);
        var matching = tasks.Where(t => string.Equals(
                DelegationReportFormatter.Short(t.Id), shortId, StringComparison.OrdinalIgnoreCase)
            && (body == $"{DelegationReportFormatter.TaskMarker(t.Id)} {_apiErrorRecovery.TransientPrompt}"
                || body == $"{DelegationReportFormatter.TaskMarker(t.Id)} {_apiErrorRecovery.WallPrompt}"))
            .ToList();
        if (matching.Count == 0)
            return false;
        if (matching.Any(t => t.Status == AgentTaskStatus.Blocked
            && t.FailureCode == AgentTaskFailureCode.SubscriptionQuotaExceeded))
            return true;
        var latestReason = await store.LatestRecoveryReasonAsync(sessionId, ct);
        return latestReason == ApiErrorRecoveryReasons.QuotaBlocked;
    }

    private async Task<FlushResult> DeliverNextLockedAsync(
        ISessionMessageQueueStore store,
        Guid sessionId,
        CancellationToken ct,
        LateConfirmCollector? lateConfirmed = null)
    {
        // Only a committed retirement of at least one pending row can request another
        // pass. Keep the same session gate, but reread the queue and all admission gates.
        var retired = false;
        while (true)
        {
            var result = await DeliverNextPassLockedAsync(store, sessionId, ct, lateConfirmed);
            if (result != FlushResult.Recompose)
                return retired && result == FlushResult.Nothing ? FlushResult.LateConfirmed : result;
            retired = true;
            store.DetachTracked<SessionQueuedMessage>();
            if (await ReadWorkingAsync(store, sessionId, ct)) return FlushResult.LateConfirmed;
        }
    }

    private async Task<FlushResult> DeliverNextPassLockedAsync(
        ISessionMessageQueueStore store, Guid sessionId, CancellationToken ct, LateConfirmCollector? lateConfirmed)
    {
        FlushResult TemporaryBlock()
        {
            if (lateConfirmed is not null) lateConfirmed.TemporarilyBlocked = true;
            return FlushResult.Nothing;
        }

        if (!await CanWriteResumeInputAsync(store, sessionId, ct)) return TemporaryBlock();
        var rulesSession = await store.FindSessionUntrackedAsync(sessionId, ct);
        if (rulesSession?.DefinitionName == GitHubReviewWorker.Definition)
            return await DeliverPickupAsync(rulesSession, ct);
        if (rulesSession is null || rulesSession.Status != SessionStatus.Running
            || rulesSession.GrokRulesState == GrokRulesState.Failed
            || !await _runtime.IsLiveOrUnknownAsync(rulesSession, ct)) return FlushResult.Nothing;
        // A legacy launch could commit Running and the kill before publishing
        // failure. Fence every automatic wake before rules input or attempt charge.
        if (await RunnerSlotService.HasDeferredKillAsync(store.RunnerSlots, rulesSession, ct))
            return TemporaryBlock();
        try { await _runtime.EnsureInputTransportAvailableAsync(rulesSession, ct); }
        catch (ServiceUnavailableException ex) when (ex.Code == PhoneHomeProblemTypes.Unavailable)
        {
            return TemporaryBlock();
        }
        using var rulesScope = _scopeFactory.CreateScope();
        var rules = rulesScope.ServiceProvider.GetService<GrokRulesRefreshService>();
        if (rules is not null)
        {
            await rules.ReconcileAsync(sessionId, ct);
            rulesSession = await store.FindSessionUntrackedAsync(sessionId, ct);
        }
        // CARD-0574 D-10: one automatic admission predicate. Never type into a session that is
        // not Running. Starting means the launch's ready probe has not seen an idle composer;
        // Created has no process; Stopping/Stopped/Failed are written only by kill and failure.
        // Live miss 2026-08-09, session 429445c3: a Starting session's write landed during TUI
        // boot, Claude started working, and the launch's ready probe — which waits for an IDLE
        // composer — timed out and killed a healthy already-working delegate at 2m41s.
        if (rulesSession is null || rulesSession.Status != SessionStatus.Running)
            return FlushResult.Nothing;
        var rulesClosed = GrokRulesRefreshService.IsClosed(rulesSession);
        if (rulesSession.GrokRulesState == GrokRulesState.Failed) return FlushResult.Nothing;
        // CARD-0161: resolve ceilings once per flush for this session (herdr vs pty).
        var ceilings = await CeilingsForSessionAsync(store, sessionId, ct);

        // CARD-0161 B4: herdr agent_blocked → defer (Nothing). Never park/fail/kill.
        if (ceilings.Backend == DeliveryBackend.HerdrPane
            && await _runtime.TryGetLiveMetadataAsync(sessionId, ct) is { } blockedMeta
            && string.Equals(blockedMeta.AgentStatus, "blocked", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogDebug(
                "Deferring delivery to herdr session {SessionId}: agent_status=blocked", sessionId);
            return TemporaryBlock();
        }

        // CARD-0186 S3: herdr unreachable (pending adoption, or 503 herdr_unreachable) → defer.
        // No attempt charged, nothing parked, never killed.
        if (await _runtime.TryGetLiveMetadataAsync(sessionId, ct) is { } pendingMeta
            && Herdr.IsPendingUnreachable(pendingMeta.Pending))
        {
            _logger.LogDebug(
                "Deferring delivery to herdr session {SessionId}: Pending={Pending}",
                sessionId, pendingMeta.Pending);
            return TemporaryBlock();
        }

        var withhold = await ReadDialogWithholdAsync(store, sessionId, includeOverflow: true, ct);
        if (withhold is { ChargeAttempt: true } durable)
            await ChargeDurableWithholdAsync(store, sessionId, durable.Text, ct);
        if (withhold is { NewBodyOnly: false } flushWithhold)
        {
            // CARD-2742: a typed, unconfirmed row held here past the transcript deadline gets the
            // same one-per-attempt Error as a composerless kind. No write, no charge, no kill.
            // The transcript is asked first: a row it confirms is delivered, not stuck.
            if (await LoadInterruptedSentRunAsync(store, sessionId, ct) is { Count: > 0 } held)
            {
                await _runtime.CatchUpTranscriptAsync(sessionId, ct);
                var heldLate = await LateConfirmAttemptedMessagesAsync(store, sessionId, held, ct);
                lateConfirmed?.Record(heldLate);
                var stuck = held.Where(m => m.Status == QueuedMessageStatus.Sent && m.DeliveryVerdict == null).ToList();
                if (stuck.Count > 0)
                    await RecordUnknownInputAttentionAsync(sessionId, stuck, ct, flushWithhold.Text);
            }
            return TemporaryBlock();
        }

        // A rendered Grok prompt may be submitted scrollback, not an unsubmitted draft.
        // Unknown attempts without a composer reader never authorize either write.
        if (await HoldComposerlessUnknownLockedAsync(store, sessionId, ct, lateConfirmed) is { } unknown)
            return unknown;

        // A completed delivery call can leave a fresh uncertain attempt. Reconcile its
        // receipt immediately, or submit only its still-visible body; the age window
        // remains mandatory before a clear composer can authorize retyping.
        var freshFloor = UtcNow() - InterruptedAttemptAge;
        var fresh = await store.ListFreshUnverdictedSentAsync(sessionId, freshFloor, ct);
        if (fresh.Count > 0)
        {
            var first = fresh[0];
            fresh = fresh.Where(m => m.LastDeliveryStartedAt == first.LastDeliveryStartedAt
                && m.Origin == first.Origin && m.ConversationKey == first.ConversationKey).ToList();
            if (rulesClosed && fresh.Any(m => m.RulesRefreshKey is null))
            {
                var confirmed = await LateConfirmAttemptedMessagesAsync(store, sessionId, fresh, ct);
                lateConfirmed?.Record(confirmed);
                return confirmed.Handled > 0 ? FlushResult.LateConfirmed : FlushResult.Nothing;
            }
            var recovered = await RecoverDeliveryRunLockedAsync(store, sessionId, fresh, ct, ceilings,
                lateConfirmed, retainOnClear: true);
            if (recovered != FlushResult.Nothing) return recovered;
            if (fresh.Any(m => m.Status == QueuedMessageStatus.Sent && m.DeliveryVerdict == null))
                return FlushResult.Nothing;
        }

        var interrupted = await LoadInterruptedSentRunAsync(store, sessionId, ct);
        if (rulesClosed && interrupted.Any(m => m.RulesRefreshKey is null))
        {
            // A boundary must hold new input, not discard evidence for input already sent.
            // Confirm from the transcript only: ordinary recovery must not re-press Enter
            // or retype through the closed rules barrier.
            var confirmed = await LateConfirmAttemptedMessagesAsync(store, sessionId, interrupted, ct);
            lateConfirmed?.Record(confirmed);
            interrupted = interrupted.Where(m => m.Status == QueuedMessageStatus.Sent
                && m.DeliveryVerdict == null).ToList();
            if (interrupted.Any(m => m.RulesRefreshKey is null))
                return confirmed.Handled > 0 ? FlushResult.LateConfirmed : FlushResult.Nothing;
        }
        if (interrupted.Count > 0)
        {
            var recovered = await RecoverDeliveryRunLockedAsync(
                store, sessionId, interrupted, ct, ceilings, lateConfirmed);
            if (recovered != FlushResult.Nothing)
                return recovered;
            if (interrupted.Any(m => m.Status == QueuedMessageStatus.Sent && m.DeliveryVerdict == null))
                return FlushResult.Nothing;
        }

        var pending = await store.ListDeliverablePendingAsync(sessionId, rulesClosed, ct);
        // A refunded attempt can still finish by Enter. Never batch a waiting row into it.
        if (withhold is { NewBodyOnly: true })
            pending.RemoveAll(m => !WasTyped(m, rulesSession.AgentKind));
        if (pending.Count == 0)
            return rulesClosed || withhold is not null ? TemporaryBlock() : FlushResult.Nothing;

        // CARD-1543: share provider metadata only within this generation-bound attempt.
        // Runtime writes still revalidate the generation and live dialog/input revisions.
        var attemptSession = await store.RequireSessionGenerationKindAsync(sessionId, ct);
        var sessionGeneration = SessionGeneration.Normalize(attemptSession.StartedAt);
        var sessionKind = attemptSession.AgentKind;
        pending = await FoldWithheldNotesAsync(store, sessionId, pending, sessionGeneration, ct);
        pending = pending.Where(m => !StandingResumeNote.IsNote(m)
            || m.RuntimeActionKey == StandingResumeNote.Key(sessionGeneration)).ToList();
        if (await CancelDeadBriefsAsync(store, pending, sessionGeneration, ct))
            pending = pending.Where(m => m.Status == QueuedMessageStatus.Pending).ToList();
        // CARD-0330: a completion note the distiller is still improving is not in the flush's
        // head run. SendNow ignores holds; a HoldUntil in the past is not a hold.
        var nowUtc = UtcNow();
        pending = pending.Where(m => m.HoldUntil is null || m.HoldUntil <= nowUtc
            || (IsCodexPointer(rulesSession.AgentKind, m) && m.LastDeliveryStartedAt != null)).ToList();
        if (pending.Count == 0)
            return FlushResult.Nothing;

        // THE anti-duplicate keystone (CARD-0055 D3): nothing may re-type a message that has been
        // typed before without first asking the transcript whether it actually went in. A delivery
        // fails verification for two very different reasons — the body never reached Claude, or it
        // did and the matcher was blind (ingestion stall, a fork, a text transform) — and only the
        // transcript can tell them apart. Automatic retry is safe BECAUSE the retry looks first.
        var late = await LateConfirmAttemptedMessagesAsync(store, sessionId, pending, sessionKind, ct);
        lateConfirmed?.Record(late);
        if (late.Handled > 0)
            pending = pending.Where(m => m.Status == QueuedMessageStatus.Pending).ToList();

        // Receipts first, then the same last-look gate used by interrupted recovery and
        // SendNow. A notice retains WhenIdle semantics on every queue input path.
        foreach (var message in pending.Where(m => m.SourceTaskSupervisionNoticeId != null).ToList())
            if (!await SupervisionInputCurrentAsync(store, message, ct)) pending.Remove(message);
        if (pending.Count == 0) return late.Handled > 0 ? FlushResult.LateConfirmed : FlushResult.Nothing;

        // Parked messages (at the attempts cap) stay Pending and visible, but no automatic path
        // types them again — that is what "parks for a human" means. They are still late-confirmed
        // above, so a park resolves itself if the body turns out to have landed complete. A
        // truncated park stays parked: identity-without-completeness is not Sent.
        var deliverable = pending
            .Where(m => m.DeliveryAttempts < MaxAttempts)
            .Where(m => m.HoldUntil is null || m.HoldUntil <= nowUtc)
            .Where(m => m.MaintenanceKind != RemoteControlMaintenanceKind.LegacyUnclassified)
            .Where(m => m.DeferredFromRunAttemptId == null
                || m.MaintenanceAcceptedStartedAt is not { } deferredG
                || SessionGeneration.Equal(deferredG, sessionGeneration))
            .ToList();
        if (deliverable.Any(m => m.Origin == QueuedMessageOrigin.Supervision))
        {
            var retained = new List<SessionQueuedMessage>(deliverable.Count);
            foreach (var message in deliverable)
                if (message.Origin != QueuedMessageOrigin.Supervision
                    || !await IsQuotaRetrySuppressedAsync(store, sessionId, message.Body, ct))
                    retained.Add(message);
            deliverable = retained;
        }
        if (deliverable.Count == 0)
            return late.Handled > 0 ? FlushResult.LateConfirmed : FlushResult.Nothing;

        // CARD-0501 review F1: SKIPPING a held-back row does not EMPTY its composer. A row that was
        // typed in this generation and never confirmed may still be standing there unsubmitted (the
        // Enter-only park above is exactly how that state is reached, and parking deliberately does
        // not restart the session). Typing the next body on top of it makes the terminal receive
        // BOTH as one prompt, and the containment matcher would then mark the next row Delivered for
        // a prompt it never owned. So: hold everything until the composer is demonstrably clear, or
        // a new generation proves the old composer gone. This is a defer — no attempt is charged,
        // nothing is parked, and the no-kill guards above are untouched.
        //
        // The ordinary exit is the late-confirm that already ran: a held body that really did land
        // becomes Sent and stops being a held-back row at all. A cleared composer or a relaunch
        // also releases it. Cancellation alone never proves the composer empty (CARD-0266).
        if (await HeldBackTypingBlocksTheComposerAsync(
                sessionId, sessionKind, pending, deliverable, sessionGeneration, ct))
            return late.Handled > 0 ? FlushResult.LateConfirmed : FlushResult.Nothing;

        if (await CanceledTypingBlocksTheComposerAsync(store, sessionId, sessionKind, sessionGeneration, ct))
            return late.Handled > 0 ? FlushResult.LateConfirmed : FlushResult.Nothing;

        // CARD-0650 D-7: the same hold for an unconfirmed watchdog prompt of this generation.
        if (await ExpectationBodyBlocksComposerAsync(store, sessionId, sessionGeneration, ct))
            return late.Handled > 0 ? FlushResult.LateConfirmed : FlushResult.Nothing;

        pending = deliverable;

        if (pending.Count > 0
            && pending[0].MaintenanceKind == RemoteControlMaintenanceKind.AutomaticArm)
        {
            await using var recoveryScope = _scopeFactory.CreateAsyncScope();
            var recovery = recoveryScope.ServiceProvider.GetService<RemoteControlRecoveryService>();
            if (recovery is not null)
                await recovery.ExecuteAutomaticArmUnderLockAsync(sessionId, pending[0].Id, ct);
            return FlushResult.Nothing;
        }

        // CARD-0132 S1.3: the per-session lock already protects this read and cancellation from a
        // concurrent flush. A check whose subject settled never consumes the caller's next turn;
        // a missing completion note retains the CARD-0074 bannered fallback instead.
        var changedSuperseded = false;
        foreach (var message in pending.Where(m => m.Origin == QueuedMessageOrigin.Check).ToList())
        {
            if (message.SourceLandNotificationId is Guid legacyNotification
                && await store.IsLegacyCheckNoteAsync(legacyNotification, ct))
                continue;
            if (!AgentTaskCheckService.TryParseCheckConversationKey(message.ConversationKey, out var taskId))
                continue;
            var supersession = await AgentTaskCheckService.EvaluateAsync(store.Checks, taskId, ct);
            if (supersession is not { Settled: true } settled)
                continue;

            var task = await store.FindTaskParentAsync(taskId, ct);
            if (task?.ParentSessionId is Guid parentSession
                && await AgentTaskCheckService.HasCompletionNoteAsync(store.Checks, parentSession, task.RootTaskId, ct))
            {
                message.Status = QueuedMessageStatus.Canceled;
                message.CanceledAt = UtcNow();
                changedSuperseded = true;
                continue;
            }

            var capturedAt = AgentTaskCheckService.TryReadCapturedAt(message.Body, out var parsed)
                ? parsed : message.CreatedAt;
            var banner = AgentTaskCheckService.SupersededBanner(
                settled.Status, settled.SettledAt, capturedAt);
            if (!message.Body.StartsWith(AgentTaskCheckService.SupersededMarker, StringComparison.Ordinal))
            {
                message.Body = PrependWithinCeiling(banner, message.Body, ceilings.ReplyInlineMaxChars);
                changedSuperseded = true;
            }
        }
        if (changedSuperseded)
        {
            await store.SaveAsync(ct);
            // The last-look supersession above can create an orphan in THIS flush, after the
            // initial composer checks. Recheck before typing the next surviving completion note.
            if (await CanceledTypingBlocksTheComposerAsync(store, sessionId, sessionKind, sessionGeneration, ct))
                // As in the all-superseded case below, publish the changed queue without
                // reporting a new delivery or charging an attempt to the surviving note.
                return FlushResult.LateConfirmed;
        }
        pending = pending.Where(m => m.Status == QueuedMessageStatus.Pending).ToList();
        if (pending.Count == 0)
            return changedSuperseded ? FlushResult.LateConfirmed : FlushResult.Nothing;

        // CARD-0132 S3b: a status poll only replaces a completion report when this particular
        // queued row recorded the exact report the parent session read. Unlike the Check-origin
        // supersession loop above, this never cancels a row: the short pointer is still delivered.
        var changedShrunk = false;
        if (_delegationSettings.ShrinkPolledCompletionNotes)
        {
            foreach (var message in pending.Where(m =>
                         m.Origin == QueuedMessageOrigin.Delegation
                         && m.DeliveryAttempts == 0
                         && m.SourceTaskId is not null
                         && m.ContentDigest is not null).ToList())
            {
                // CARD-0544 D-9: a keyed row shrinks only when it is an unfrozen Completion obligation.
                if (message.SourceLandNotificationId is Guid keyed
                    && !await store.IsUnfrozenCompletionObligationAsync(keyed, ct))
                    continue;
                var contentDigest = message.ContentDigest;
                var noteHeader = message.NoteHeader;
                if (contentDigest is null || noteHeader is null)
                    continue;
                var task = await store.FindTaskUntrackedAsync(message.SourceTaskId.Value, ct);
                if (task is null
                    || !AgentTaskService.IsSettled(task.Status)
                    || task.LastPolledResultHash is null
                    || task.LastPolledResultAt is null
                    || !string.Equals(contentDigest, task.LastPolledResultHash, StringComparison.Ordinal))
                    continue;

                var reportChars = message.Body.Length;
                message.Body = DelegationReportFormatter.BuildPolledNoteBody(
                    noteHeader, task, reportChars, task.LastPolledResultAt.Value);
                store.Add(new AgentTaskEvent
                {
                    Id = Guid.NewGuid(),
                    AgentTaskId = task.Id,
                    Type = AgentTaskEventType.NoteShrunk,
                    Detail = $"Polled {task.LastPolledResultAt.Value:O}; digest {contentDigest[..Math.Min(8, contentDigest.Length)]}; withheld {reportChars:N0} chars.",
                    At = UtcNow(),
                });
                _logger.LogInformation(
                    "Polled completion note on task {ShortId} {Outcome} for session {SessionId}",
                    DelegationReportFormatter.Short(task.Id), "shrunk", sessionId);
                changedShrunk = true;
            }
        }
        if (changedShrunk)
            await store.SaveAsync(ct);

        pending = await ApplyCapacityHoldAsync(store, sessionId, pending, ct);
        if (pending.Count == 0)
            return FlushResult.Nothing;

        if (_capacityRecovery is { IsEnabled: true }
            && pending[0].CapacityRecoveryActionKey is { } redeemKey
            && pending[0].CapacityWaitId is { } redeemWaitId)
        {
            var wait = await store.FindCapacityWaitAsync(redeemWaitId, ct);
            if (wait is not null)
            {
                var result = await _capacityRecovery.RedeemAsync(
                    wait.Id, redeemKey, wait.ExecutionKind, CapacityRedemptionPath.Queue, ct);
                if (!result.Ok)
                    return FlushResult.Nothing;
            }
        }

        var head = pending[0];
        var run = new List<SessionQueuedMessage> { head };

        // Delegation batches for the same reason Channel does — five delegates finishing together
        // should reach the orchestrator as ONE note, not five turns — but with a size cap. Task
        // reports run to thousands of characters where chat messages run to tens, so an uncapped
        // run could push 100k into a TUI in a single paste. The overflow simply rides the next
        // turn-end, which the queue already does naturally.
        var batches = _bridgeSettings.BatchingEnabled
            && !IsCodexPointer(rulesSession.AgentKind, head)
            && head.SpecialistInputPolicyJson is null
            && head.ConversationKey is not null
            && head.Origin is QueuedMessageOrigin.Channel or QueuedMessageOrigin.Delegation;

        // Shared delegation pointers are one committed wire, even after a pre-input refund.
        // Never fold another report into that wire or batch two copies of it together.
        var shared = batches && head.Origin == QueuedMessageOrigin.Delegation
            && head.Body.Contains(TypedBodySpill.PointerHeadline, StringComparison.Ordinal)
            && pending.Count > 1 && pending[1].Body == head.Body;
        if (batches)
        {
            var budget = head.Origin == QueuedMessageOrigin.Delegation
                ? Math.Max(head.Body.Length, ceilings.ReplyInlineMaxChars)
                : int.MaxValue;
            var used = head.Body.Length;

            foreach (var m in pending.Skip(1))
            {
                if (IsCodexPointer(rulesSession.AgentKind, m)) break;
                if (shared && m.Body != head.Body) break;
                if (!shared && head.Origin == QueuedMessageOrigin.Delegation
                    && (run.Any(OwnedSpillPointer.Is) && OwnedSpillPointer.Is(m) // One input carries one file.
                        || m.Body.Contains(TypedBodySpill.PointerHeadline, StringComparison.Ordinal)
                            && !OwnedSpillPointer.Is(m))) break;
                // A shared channel spill is already one immutable delivery. Retyping a retry
                // must not batch its pointers into a second spill or overwrite the owned file.
                if (head.Origin == QueuedMessageOrigin.Channel
                    && (ChannelPromptCorrelation.IsSpillPointer(head.Body)
                        || ChannelPromptCorrelation.IsSpillPointer(m.Body))
                    && (head.Body != m.Body || !ChannelPromptCorrelation.SameDeliveredBatch(head, m)))
                    break;
                if (m.SpecialistInputPolicyJson is not null
                    || m.ExecutionTaskId != head.ExecutionTaskId
                    || m.Origin != head.Origin || m.ConversationKey != head.ConversationKey)
                    break;
                if (!shared && used + m.Body.Length > budget)
                    break;
                used += m.Body.Length;
                run.Add(m);
            }
        }

        var firstCompletion = run.Any(FirstCompletionAttempt);
        if (firstCompletion && await RetireObsoleteEndsAsync(store, run, ct) is { } early)
            return early;

        foreach (var member in run)
            ChannelPromptCorrelation.PrepareFirstAttempt(member);

        var composed = run.Count == 1 || shared || (head.Origin == QueuedMessageOrigin.Channel
            && ChannelPromptCorrelation.IsSpillPointer(head.Body)
            && run.All(m => m.Body == head.Body))
            ? head.Body
            : ChannelPromptFormat.FormatBatch(
                run.Take(run.Count - 1).Select(m => m.Body).ToList(), run[^1].Body);

        // CARD-0025: spill an oversize composed body BEFORE the Sent stamp, and persist the
        // POINTER as each row's Body in that same SaveChanges. Confirmation, late-confirm,
        // PromptsMatch and CARD-0024 completeness all compare the stored Body against the
        // transcript; leaving the original while typing a pointer would fire Truncated on
        // every successful spill and leave Channel replies unroutable. Under-ceiling batches
        // keep their original per-row bodies so each still matches by containment.
        var channelEnvelope = head.Origin == QueuedMessageOrigin.Channel
            ? TypedBodySpill.TryReadChannelEnvelope(run[^1].Body)
            : null;
        // CARD-0544 D-9: Completion obligations freeze their rendering with the first typed
        // attempt. A retry replays that committed wire text instead of recomposing it.
        var completionRows = await CompletionNotificationsForRunAsync(store, run, ct);
        if (ResetUnauthorizedCompletionRenderings(run, completionRows))
        {
            // A rendering lost its snapshot header: restore the raw fallback, type nothing now.
            await store.SaveAsync(ct);
            return FlushResult.Nothing;
        }
        var committedWire = completionRows.Count > 0
            && completionRows.All(n => TaskCompletionNotification.TryReadDelivery(n.CompletionDeliveryJson) is { } d
                && d.MemberQueueIds.Count == run.Count && run.All(m => d.MemberQueueIds.Contains(m.Id)))
            ? TaskCompletionNotification.TryReadDelivery(completionRows[0].CompletionDeliveryJson)!.WireText
            : null;
        // CARD-2886. The runner admits only a queue id as a durable spill name.
        // A refunded head has already spent its id. Use the first unused member's
        // id for the batch and leave the old file and its bytes untouched.
        var owner = shared ? run.FirstOrDefault(OwnedSpillPointer.Is) ?? head : head;
        var logicalBodies = run.ToDictionary(m => m.Id, m => m.Body);
        if (head.Origin == QueuedMessageOrigin.Delegation && committedWire is null)
        {
            foreach (var member in run.Where(m => IsOwnedSpillPointer(m.Body, m.Id)))
            {
                if (!await HoldSpillBodyForDeliveryAsync(store, sessionId, member, member.Body, ct))
                    return FlushResult.Failed;
            }
            if (!shared && run.Count > 1 && System.Text.Encoding.UTF8.GetByteCount(composed) > ceilings.SingleWriteMaxBytes)
            {
                owner = run.First(m => !OwnedSpillPointer.Is(m));
                foreach (var member in run.Where(OwnedSpillPointer.Is))
                {
                    if (member.RemoteSpillBody is null) return FlushResult.Failed;
                    logicalBodies[member.Id] = member.RemoteSpillBody;
                }
                composed = ChannelPromptFormat.FormatBatch(
                    run.Take(run.Count - 1).Select(m => logicalBodies[m.Id]).ToList(), logicalBodies[run[^1].Id]);
            }
        }
        string body;
        try
        {
            body = committedWire ?? await FitQueuedAsync(store, owner, composed, channelEnvelope, ceilings,
                head.Origin == QueuedMessageOrigin.Channel ? ChannelPromptCorrelation.OpeningMarker(head.Body) : null, ct);
        }
        catch (InboxWriteTimeout)
        {
            return FlushResult.Failed;
        }
        catch (TypedBodySpill.ClaudeChannelSpillRefusedException ex)
        {
            _logger.LogWarning(
                ex,
                "Claude channel paste collapse refused for session {SessionId}; leaving the rows pending",
                sessionId);
            return FlushResult.Failed;
        }
        var spilled = committedWire is null && body != composed;
        var beforeSpill = firstCompletion && spilled ? store.CaptureValues(owner) : null;
        if (spilled)
        {
            HoldGeneratedSpillBytes(owner, composed, body);
            BindGeneratedSpill(sessionId, owner, body);
        }
        else if ((committedWire is not null || head.Origin != QueuedMessageOrigin.Delegation)
            && !await HoldSpillBodyForDeliveryAsync(store, sessionId, owner, body, ct))
            return FlushResult.Failed;
        if (!spilled && !await EnsureLocalSpillFilesAsync(store, sessionId, run, body, ct))
        {
            // Only these messages: the ones behind them could be typed.
            await store.ChargeDurableWithholdAsync(sessionId, ISessionMessageQueueStore.InboxFileUnwritable, UtcNow(), ct,
                run.Select(m => m.Id).ToList());
            return FlushResult.Failed;
        }
        if (committedWire is not null && head.RemoteSpillBody is null)
            await RestageCommittedSpillAsync(store, sessionId, run, completionRows, committedWire, ct);

        // CARD-0340 S3 / CARD-0342: a previously typed body still standing in the composer gets
        // Enter only in the process that took the typing (CARD-0501). Claude uses the composer
        // box, so a collapsed paste whose head is off screen is still standing (CARD-1505).
        // A new generation proves the old composer gone even when history shows the same body.
        if (await RecoverPointerAsync(store, sessionId, run, ceilings, sessionKind, ct) is { } pointerRecovery)
            return pointerRecovery;

        // CARD-2742: a refunded attempt is still a typed attempt, so the composer is read first.
        if (run.Any(m => WasTyped(m, sessionKind))
            && run.Where(m => WasTyped(m, sessionKind))
                .All(m => !DeliveryGenerationChanged(m, sessionGeneration)))
        {
            // CARD-2822: the body may stand in front of a person's text. Neither an Enter nor a second body goes there.
            if (await ReadPersonsTextAsync(sessionId, sessionKind, body, ct) == PersonsText.Stands)
            {
                await ReportHeldByDraftAsync(sessionId, head.LastDeliveryStartedAt ?? head.CreatedAt);
                await PageHeldByDraftAsync(sessionId, head, ct);
                return FlushResult.Nothing;
            }
            // CARD-2825: it is not in the box, so Grok may keep it for the end of the turn. It gets no Enter and no second copy.
            if (sessionKind == AgentKind.Grok && await _runtime.TryGetLiveSnapshotAsync(sessionId, ct) is { RenderedScreen: var screen }
                && GrokComposerScreen.IsBusy(screen) && !BoxHoldsText(sessionKind, screen, body))
            {
                var frozen = await ReadFrozenCounterAsync(store, sessionId, sessionGeneration, ct);
                return frozen is null && UtcNow() - (head.LastDeliveryStartedAt ?? head.CreatedAt) < WaitInGrokLimit
                    ? FlushResult.Nothing : await ParkTypedAsync(store, sessionId, run, sessionGeneration, ct, frozen);
            }
            _still.TryRemove(sessionId, out _);
            var retryReading = await ClassifyTypedComposerAsync(sessionId, sessionKind, [(head.Id, body)], ct);
            // CARD-2836: the message can also stand in the conversation, above a dialog.
            var noBox = retryReading.Finding == TypedComposerFinding.HeadOccupied && await LeftTheBoxAsync(sessionId, sessionKind, body, ct);
            if (ComposerStillHoldsTypedBody(retryReading.Finding) && !noBox)
                return await EnterOnlyConfirmLockedAsync(store, sessionId, run, body, ct, ceilings);
            var retry = noBox ? Retry.Wait : retryReading.Finding == TypedComposerFinding.Clear
                ? await HowToRetryAsync(sessionId, sessionKind, body, ct) : Retry.Type;
            if (retry != Retry.Type)
            {
                if (retry == Retry.EnterOnly)
                    return await EnterOnlyConfirmLockedAsync(store, sessionId, run, body, ct, ceilings, boxNotEmpty: true);
                if (UtcNow() - _runtime.LastPersonsKeyAt(sessionId) < PersonsTextLimit)
                {
                    await PageHeldByDraftAsync(sessionId, head, ct);
                    return FlushResult.Nothing;
                }
                // A server that was down has not looked, so its box gets the whole time from the start of this one. A server
                // that restarts all the time never looks for so long, so after the window two minutes are enough (CARD-2850).
                var typedAt = head.LastDeliveryStartedAt ?? head.CreatedAt;
                var wait = UtcNow() - typedAt > InterruptedAttemptWindow ? LookAfterRestart : PersonsTextLimit;
                if (UtcNow() - (typedAt > _startedAt ? typedAt : _startedAt) < wait)
                    return FlushResult.Nothing;
                return await ParkTypedAsync(store, sessionId, run, sessionGeneration, ct);
            }
            if (retryReading.Finding != TypedComposerFinding.Clear)
            {
                _logger.LogInformation(
                    "Deferring redelivery to session {SessionId}: the composer cannot be shown empty",
                    sessionId);
                return FlushResult.Nothing;
            }
            if (IsCompactCommand(sessionKind, body)) return FlushResult.Nothing;
        }

        // Recheck after composing the run, while the delivery lock is still held and before an
        // attempt is charged. A concurrent adoption may have blocked its recovery after the
        // earlier pending-row selection.
        foreach (var message in run)
            if (message.Origin == QueuedMessageOrigin.Supervision
                && await IsQuotaRetrySuppressedAsync(store, sessionId, message.Body, ct))
                return FlushResult.Nothing;

        // Stamped BEFORE a byte is typed, and deliberately NOT undone by the revert on failure: the
        // attempt happened, and the baseline is what the next attempt's late-confirm reads. A crash
        // between here and the write costs one attempt, which is the safe direction to be wrong in.
        var now = UtcNow();
        var baseline = await CaptureTranscriptBaselineAsync(store, sessionId, ct);
        if (await CancelExpiredBriefsAsync(store, run, ct)) return FlushResult.Nothing;
        var freeze = committedWire is null && completionRows.Count > 0;
        await using var claim = freeze || firstCompletion ? await store.BeginOrJoinAsync(ct) : null;
        if (firstCompletion && await RetireObsoleteEndsAsync(store, run, ct, claim, beforeSpill, owner) is { } lateRetirement)
            return lateRetirement;
        foreach (var m in run)
        {
            if (m.RulesRefreshKey is not null && m.RulesDeadlineAt is null)
            {
                var rulesSettings = rulesScope.ServiceProvider.GetService<IOptions<GrokRulesSettings>>()?.Value ?? new();
                m.RulesDeadlineAt = now.AddSeconds(m.RulesRefreshKey.StartsWith("launch:", StringComparison.Ordinal)
                    ? rulesSettings.InitializationTimeoutSeconds : rulesSettings.RefreshTimeoutSeconds);
            }
            BootPromptDeliveryHistory.RecordAttempt(store.BootHistory, m, now);
            m.Status = QueuedMessageStatus.Sent;
            m.SentAt = now;
            m.DeliveryAttempts++;
            m.LastDeliveryStartedAt = now;
            m.LastDeliveryGeneration = sessionGeneration;
            m.LastDeliveryBaselineSequence = baseline.Observable ? baseline.MaxSequence : null;
            ClearAttemptVerdict(m);
            if (spilled)
                m.Body = body;
        }
        // The task lock, first attempt and frozen rendering commit before any bytes are typed.
        await store.SaveAsync(ct);
        if (freeze)
            await FreezeCompletionRenderingAsync(store, sessionId, run, completionRows, logicalBodies, composed, body,
                spilled, now, ct);
        if (claim is not null) await claim.CommitAsync(ct);

        DeliveryOutcome outcome;
        DateTime? capturedGeneration = null;
        try
        {
            foreach (var landRow in run.Where(m => m.SourceLandNotificationId != null))
                if (rulesScope.ServiceProvider.GetService<LandDeliveryBoundary>() is { } landBoundary)
                    await landBoundary.ReachedAsync("queue-before-typing", landRow.SourceTaskId!.Value, landRow.Id, ct);
            if (await CancelJustClaimedExpiredBriefsAsync(store, run, ct)) return FlushResult.Nothing;
            using var observation = new RuntimePhase(_logger, _timeProvider, sessionId, "queue.delivery-confirm");
            var target = await CaptureDeliveryTargetAsync(sessionId, head.ExecutionTaskId, ct);
            capturedGeneration = target.Generation;
            outcome = await DeliverAsync(sessionId, body, ct, baseline, ceilings, FirstInputDeadline(run),
                pointerAttempt: PointerFor(rulesSession.AgentKind, head, sessionGeneration),
                resumeNote: StandingResumeNote.IsNote(head),
                correction: sessionKind == AgentKind.ClaudeCode && IsCorrection(head), taskLaunch: target.TaskLaunch);
        }
        catch (OptionalBriefExpiredException)
        {
            await CancelJustClaimedExpiredBriefsAsync(store, run, ct);
            return FlushResult.Nothing;
        }
        catch (Exception ex) when (InputDeliveryUncertainException.Is(ex))
        {
            // Sent + null verdict is a persisted attempt awaiting evidence. The runner
            // may have written/submitted it even though its reply was lost. Preserve
            // its generation, baseline and clock for ordinary interrupted recovery.
            _logger.LogWarning(
                "Input delivery unknown for session {SessionId}; retaining {Count} attempt(s) pending transcript evidence",
                sessionId, run.Count);
            try
            {
                await RecordTransportFailureAsync(sessionId,
                    new InputDeliveryUncertainException(sessionId), CancellationToken.None);
            }
            catch (Exception)
            {
                // Diagnostic persistence cannot turn Input uncertainty into a launch failure.
                _logger.LogWarning("Could not record unknown Input delivery for session {SessionId}", sessionId);
            }
            return FlushResult.Failed;
        }
        catch (Exception ex)
        {
            // Definitive refusals and other non-transport errors retain the existing retry
            // path. Ambiguous transport outcomes above retain the in-flight attempt instead.
            _logger.LogWarning(
                ex,
                "Delivery to session {SessionId} threw before the terminal accepted it; reverting {Count} message(s) to Pending",
                sessionId, run.Count);
            await RevertRunAsync(store, run);
            await RecordTransportFailureAsync(sessionId, ex, ct);
            return FlushResult.Failed;
        }

        if (outcome.SpillWriteFailedBeforeInput)
        {
            if (run.Count != 1
                || !await TryCommitTaskInputFallbackAsync(store, sessionId, run[0], ct))
            {
                // The runner proved that the first pointer write never reached the terminal.
                // Retaining its attempt would make pointer recovery hold an empty composer forever.
                await RevertRunAsync(store, run, refundUnwrittenPointer: run.Count == 1
                    && run[0].DeliveryAttempts == 1 && IsCodexPointer(rulesSession.AgentKind, run[0]));
                await RecordTransportFailureAsync(sessionId, new RunnerSpillWriteException(), ct);
            }
            return FlushResult.Failed;
        }

        if (CompletedDelivery(outcome.Verdict))
        {
            foreach (var landRow in run.Where(m => m.SourceLandNotificationId != null))
                if (rulesScope.ServiceProvider.GetService<LandDeliveryBoundary>() is { } landBoundary)
                    await landBoundary.ReachedAsync("queue-before-verdict", landRow.SourceTaskId!.Value, landRow.Id, ct);
            // CARD-0491: a mid-turn refinement stays Sent with a null verdict until a complete
            // UserPrompt confirms it. Screen-only Delivered is not that confirm. Ordinary keys
            // keep today's stamp.
            var transcriptConfirmed = AcceptedByCompleteUserPrompt(outcome);
            if (transcriptConfirmed)
                await store.RecordCompletionReceiptsAsync(run, ct);
            var stamp = run.Where(m =>
                transcriptConfirmed || !MidTurnInterruptPolicy.IsRefinementKey(m.ConversationKey)).ToList();
            if (stamp.Count > 0)
                StampAttemptVerdict(stamp, DeliveryVerdict.Delivered, UtcNow(),
                    releaseSpillBody: transcriptConfirmed);
            await ArmBootReplyWatchAsync(store, sessionId, ct);
            await SaveDeliveredAsync(store, sessionId, run, outcome, ct);
            foreach (var message in stamp)
                LogCheckTranscriptConfirmation(message, outcome.HasCompleteUserPrompt);
            return FlushResult.Delivered;
        }

        if (outcome.Verdict == DeliveryVerdict.SpillBodyMissing)
            return FlushResult.Failed;

        if (outcome.Verdict is DeliveryVerdict.BackendUnreachable or DeliveryVerdict.ModalBlocked)
        {
            // Stamped Sent + attempts++ before typing; refund so this is identical to the blocked
            // gate (FlushResult.Nothing, zero attempts charged). CARD-2488: ModalBlocked has the
            // same shape. A dialog, or a dialog snapshot that could not be read, withheld the
            // write before its first byte. It is not a delivery failure: no attempt charge, no
            // park, no kill (DeliveryVerdict.ModalBlocked).
            foreach (var m in run)
            {
                BootPromptDeliveryHistory.DiscardUnwrittenAttempt(store.BootHistory, m);
                m.Status = QueuedMessageStatus.Pending;
                m.SentAt = null;
                if (m.DeliveryAttempts > 0)
                    m.DeliveryAttempts--;
                m.LastDeliveryStartedAt = null;
                m.LastDeliveryGeneration = null;
                m.LastDeliveryBaselineSequence = null;
                ClearAttemptVerdict(m);
            }

            await store.SaveAsync(ct);
            if (outcome.Verdict == DeliveryVerdict.ModalBlocked)
                _logger.LogInformation(
                    "Deferring delivery to session {SessionId}: input withheld ({Reason}); no attempt charged",
                    sessionId, outcome.RecordText ?? "dialog");
            else
                _logger.LogInformation(
                    "Deferring delivery to session {SessionId}: herdr unreachable (no attempt charged)",
                    sessionId);
            return TemporaryBlock();
        }

        if (outcome.SubmitWithheld)
        {
            // CARD-2488: the rows keep the Sent stamp and null verdict written before typing, an
            // attempt awaiting evidence. Fresh and interrupted recovery settle it from the
            // transcript or press Enter only; nothing re-types the body and nothing kills.
            CompletionDeliveryFailed();
            return FlushResult.Failed;
        }

        var ids = run.Select(m => m.Id).ToList();
        if (outcome.Verdict == DeliveryVerdict.ForbiddenBody)
        {
            await HandleForbiddenBodyAsync(sessionId, ids, body, outcome.RecordText, ct);
            return FlushResult.Failed;
        }
        if (outcome.Different)
        {
            await HandleDifferentPromptAsync(sessionId, ids, outcome, ct);
            return FlushResult.Failed;
        }

        await HandleDeliveryFailureAsync(sessionId, ids, outcome.Verdict, ct, capturedGeneration,
            pointerConsumed: outcome.PointerConsumed,
            heldByDraft: outcome.HeldByDraft || outcome.NoBox, mayHaveArrived: outcome.NoBox);
        var disposition = await ReadReceiptAttemptDispositionAsync(sessionId, ids, ct);
        if (disposition.Deferred) return TemporaryBlock();
        if (run.Any(StandingResumeNote.IsNote) && disposition.Confirmed) return FlushResult.LateConfirmed;
        return FlushResult.Failed;
    }

    /// <summary>
    /// Discharge screen-delivered spill ownership from committed, complete UserPrompt evidence.
    /// The caller owns the session semaphore. Unlike retry late-confirmation, partial evidence
    /// changes nothing, and neither input nor the original attempt identity is touched.
    /// </summary>
    private async Task<LateConfirmCounts> ReconcileDeliveredSpillsLockedAsync(
        ISessionMessageQueueStore store, Guid sessionId, CancellationToken ct)
    {
        var owed = await store.ListTrackedForSessionAsync(
            sessionId, QueueAttention.DeliveredSpillAwaitingReceipt, orderBySequence: false, ct);
        var released = new List<SessionQueuedMessage>();
        var confirmedIds = new List<Guid>();
        var channelIds = new List<Guid>();
        var tolerance = TimeSpan.FromSeconds(
            Math.Max(0, _verification.UnobservableBaselineConfirmClockToleranceSeconds));
        foreach (var message in owed)
        {
            if (!PromptSubmissionMatch.RequiresTextMatch(message.Body))
                continue;

            List<string?> texts;
            if (message.LastDeliveryBaselineSequence is { } baseline)
                texts = await store.ListUserPromptTextsAsync(sessionId, baseline, null, ct);
            else if (message.LastDeliveryStartedAt is { } started)
                texts = await store.ListUserPromptTextsAsync(sessionId, null, started - tolerance, ct);
            else
                continue;

            if (!texts.Any(text => text != null && PromptSubmissionMatch.IsCompleteIn(message.Body, text)))
                continue;

            message.RemoteSpillBody = null;
            await store.RecordCompletionReceiptsAsync([message], ct);
            message.DeliveryVerdict = DeliveryVerdict.LateConfirmed;
            message.DeliveryVerdictAt = UtcNow();
            released.Add(message);
            confirmedIds.Add(message.Id);
            if (message.Origin == QueuedMessageOrigin.Channel)
                channelIds.Add(message.Id);
        }

        // The verdict and byte release are one commit. Failed saves leave the durable obligation
        // available to the next fresh context, and callers publish only after this returns.
        if (confirmedIds.Count > 0)
        {
            store.UnionLateConfirmedChannelIds(sessionId, channelIds);
            await store.SaveAsync(ct);
            foreach (var message in released)
                LogCheckTranscriptConfirmation(message, hasCompleteUserPrompt: true);
        }
        return new LateConfirmCounts(confirmedIds.Count, 0, confirmedIds, channelIds);
    }

    /// <summary>
    /// CARD-0491. A Sent mid-turn refinement with a null verdict becomes
    /// <see cref="DeliveryVerdict.LateConfirmed"/> only when <see cref="TranscriptConfirm.Classify"/>
    /// reports a complete UserPrompt past that attempt's baseline. A head match leaves the verdict
    /// null and does not park, truncate, or retype. Does not consult
    /// <see cref="DeliveryVerificationSettings.TranscriptConfirmEnabled"/>.
    /// </summary>
    internal async Task ConfirmSentRefinementsAsync(Guid sessionId, CancellationToken ct)
    {
        // CARD-1188: the transcript action calls this for each stored prompt. The queue
        // lock is held across a delivery's confirm poll, so waiting here stalls the event pump
        // even when this session has nothing to confirm. The unlocked count is the skip; the
        // locked read below remains the one that writes the verdict.
        if (!await HasOutstandingSentRefinementAsync(sessionId, ct))
            return;

        var sem = GetLock(sessionId);
        await sem.WaitAsync(ct);
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
            var rows = await store.ListOutstandingSentRefinementsAsync(sessionId, ct);
            var kind = await store.FindSessionKindAsync(sessionId, ct);
            var changed = false;
            foreach (var row in rows)
            {
                if (row.LastDeliveryBaselineSequence is not long floor)
                    continue;
                if (!MidTurnInterruptPolicy.IsRefinementKey(row.ConversationKey) && !IsCorrection(row)) continue;
                var match = await TryFindConfirmingRecordAsync(store, sessionId, row.Body, floor, ct, provider: kind);
                if (!match.Complete)
                    continue;
                row.DeliveryVerdict = DeliveryVerdict.LateConfirmed;
                row.DeliveryVerdictAt = UtcNow();
                changed = true;
            }

            if (changed)
                await store.SaveAsync(ct);
        }
        finally
        {
            sem.Release();
        }
    }

    private async Task<bool> HasOutstandingSentRefinementAsync(Guid sessionId, CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
        return await store.AnyOutstandingSentRefinementAsync(sessionId, ct);
    }

    /// <summary>
    /// CARD-0055 D3's late-confirm: for every Pending message that has already been typed at least
    /// once, re-run the prompt matcher over eligible transcript rows that arrived after that
    /// attempt's stored baseline. A COMPLETE match means the body DID reach Claude — the first
    /// attempt's verification was simply blind (ingestion stall, a mid-session fork, a slow tailer)
    /// — so the message is marked Sent with ZERO writes to the terminal and never typed again.
    /// Identity without completeness is CARD-0024 truncation: park, do not mark Sent (a splice
    /// that lands after the confirm window must not be promoted on the next flush).
    ///
    /// This is what makes the automatic retry above safe. The re-pressed Enter inside a delivery
    /// cannot double-submit (empty composer, per-session lock); the place a duplicate to a human
    /// could originate is a REDELIVERY that re-types, and this runs before every one of them.
    ///
    /// Two deliberate restrictions:
    /// <list type="bullet">
    /// <item>Text match only. The weak arm — "any UserPrompt past the baseline counts" — is fine
    /// inside a 30-second confirm window but not here, where the window is however long the message
    /// has sat Pending: some prompt will always have arrived. A short body that cannot be identified
    /// by text is therefore redelivered rather than assumed delivered. Duplicating an auto-continue
    /// is cheap; silently dropping a human's "yes please" is not.</item>
    /// <item>CARD-0164: a message with no stored sequence baseline (unobservable at attempt time)
    /// is late-confirmed against a <b>wall-clock</b> floor keyed on <c>LastDeliveryStartedAt</c>
    /// (same <c>UnobservableBaselineConfirmClockToleranceSeconds</c> as the inline confirm). The
    /// old claim that "no floor, so a match would prove nothing" is superseded — the floor is the
    /// attempt's own wall clock, and CARD-0056's argument applies: copied history and backfill keep
    /// original timestamps. Without this arm, a WhenIdle first flush on a fresh herdr session that
    /// reverted for NoSubmitOutput was re-typed on the very turn-end its own delivery produced.</item>
    /// </list>
    /// </summary>
    private Task<LateConfirmCounts> LateConfirmAttemptedMessagesAsync(
        ISessionMessageQueueStore store, Guid sessionId, IReadOnlyList<SessionQueuedMessage> pending, CancellationToken ct)
        => LateConfirmAttemptedMessagesAsync(store, sessionId, pending, null, ct);

    private async Task<LateConfirmCounts> LateConfirmAttemptedMessagesAsync(
        ISessionMessageQueueStore store, Guid sessionId, IReadOnlyList<SessionQueuedMessage> pending,
        AgentKind? knownKind, CancellationToken ct)
    {
        var kind = knownKind ?? await TryGetSessionKindAsync(sessionId, ct);
        var currentGeneration = DeliveryEvidenceFor(kind).UsesPointerDelivery || pending.Any(StandingResumeNote.IsNote)
            ? await CaptureSessionGenerationAsync(sessionId, ct) : null;
        if (!_verification.TranscriptConfirmEnabled && !pending.Any(m => IsCodexPointer(kind, m) || StandingResumeNote.IsNote(m) || IsCorrection(m)))
            return LateConfirmCounts.Empty;

        // A delayed Claude tool boundary can be present in the runner before it is stored here.
        if (kind == AgentKind.ClaudeCode && pending.Any(m => IsCorrection(m) && WasTyped(m, AgentKind.ClaudeCode)))
            await _runtime.CatchUpTranscriptAsync(sessionId, ct);

        var confirmed = 0;
        var truncated = 0;
        var confirmedMessageIds = new List<Guid>();
        var confirmedChannelMessageIds = new List<Guid>();
        var confirmedByUserPrompt = new List<SessionQueuedMessage>();
        var tolerance = TimeSpan.FromSeconds(
            Math.Max(0, _verification.UnobservableBaselineConfirmClockToleranceSeconds));
        foreach (var m in pending)
        {
            var pointer = IsCodexPointer(kind, m);
            if (StandingResumeNote.IsNote(m) && (currentGeneration is not { } noteGeneration
                || !SessionGeneration.Equal(m.LastDeliveryGeneration, noteGeneration))) continue;
            var correction = IsCorrection(m);
            var boundary = IsCompactCommand(kind, m.Body);
            if ((!_verification.TranscriptConfirmEnabled && !pointer && !StandingResumeNote.IsNote(m) && !correction)
                || (m.DeliveryAttempts == 0 && !((pointer || correction || boundary) && m.LastDeliveryStartedAt != null)))
                continue;
            if (boundary && !await HasCompactReceiptAsync(sessionId, new(m.LastDeliveryBaselineSequence != null,
                m.LastDeliveryBaselineSequence ?? 0, m.LastDeliveryGeneration, m.LastDeliveryStartedAt), ct))
            {
                if (m.LastDeliveryStartedAt <= UtcNow() - CompactReceiptWindow
                    && (m.Status == QueuedMessageStatus.Sent || m.DeliveryAttempts < MaxAttempts)
                    && await CaptureSessionGenerationAsync(sessionId, ct) is { } current && !DeliveryGenerationChanged(m, current))
                {
                    m.DeliveryAttempts = MaxAttempts;
                    StampAttemptVerdict([m], DeliveryVerdict.NoTranscriptRecord, UtcNow());
                    await RevertRunAsync(store, [m]);
                }
                continue;
            }
            if (!boundary && !PromptSubmissionMatch.RequiresTextMatch(m.Body) && !StandingResumeNote.IsNote(m))
                continue;

            var userPromptOnly = StandingResumeNote.IsNote(m) || correction && kind != AgentKind.ClaudeCode;
            TranscriptConfirm match;
            if (pointer)
            {
                if (currentGeneration is not { } generation || DeliveryGenerationChanged(m, generation)) continue;
                match = await ReadPointerReceiptAsync(sessionId, m.Body, PointerFor(kind, m, generation)!, ct);
            }
            else if (boundary)
            {
                match = new(true, true, null, TranscriptKinds.CompactBoundary);
            }
            else if (m.LastDeliveryBaselineSequence is { } floor)
            {
                match = await TryFindConfirmingRecordAsync(store, sessionId, m.Body, floor, ct, userPromptOnly, kind);
            }
            else if (m.LastDeliveryStartedAt is { } started)
            {
                // CARD-0164 null-baseline arm: wall-clock floor from the attempt's own start.
                match = await TryFindUnobservableConfirmingRecordAsync(
                    store, sessionId, m.Body, started - tolerance, ct, userPromptOnly, kind);
            }
            else
            {
                continue;
            }

            if (!match.Identity)
                continue;

            if (!match.Complete)
            {
                // Park the tracked entity in THIS context so the rest of the flush (the
                // deliverable filter) sees the cap. HandleDifferentPromptAsync uses its own scope
                // for the incident and the durable park; the two writes are the same values.
                if (m.Status == QueuedMessageStatus.Sent)
                {
                    m.Status = QueuedMessageStatus.Pending;
                    m.SentAt = null;
                }
                m.DeliveryAttempts = Math.Max(m.DeliveryAttempts, MaxAttempts);
                var difference = DeliveryOutcome.Difference(m.Body, match.Text);
                if (m.DeliveryVerdict != difference.Verdict)
                    await HandleDifferentPromptAsync(sessionId, [m.Id], difference, ct);
                truncated++;
                continue;
            }

            m.Status = QueuedMessageStatus.Sent;
            m.SentAt = UtcNow();
            await store.RecordCompletionReceiptsAsync([m], ct);
            m.DeliveryVerdict = DeliveryVerdict.LateConfirmed;
            m.DeliveryVerdictAt = m.SentAt;
            m.RemoteSpillBody = null;
            confirmed++;
            confirmedMessageIds.Add(m.Id);
            if (m.Origin == QueuedMessageOrigin.Channel)
                confirmedChannelMessageIds.Add(m.Id);
            if (match.HasCompleteUserPrompt)
                confirmedByUserPrompt.Add(m);
            _logger.LogInformation(
                "Message {MessageId} on session {SessionId} late-confirmed by a complete {TranscriptKind} "
                + "record after attempt {Attempt} (baseline {Baseline}), so it is marked Sent and the "
                + "redelivery is skipped",
                m.Id, sessionId, match.Kind, m.DeliveryAttempts,
                m.LastDeliveryBaselineSequence?.ToString() ?? $"wall-clock from {m.LastDeliveryStartedAt:o}");
        }

        if (confirmed > 0)
        {
            store.UnionLateConfirmedChannelIds(sessionId, confirmedChannelMessageIds);
            await store.SaveAsync(ct);
            foreach (var message in confirmedByUserPrompt)
                LogCheckTranscriptConfirmation(message, hasCompleteUserPrompt: true);
        }

        return new LateConfirmCounts(confirmed, truncated, confirmedMessageIds, confirmedChannelMessageIds);
    }

    internal void CloseObsoleteEnd(AgentTaskLandNotification note, DateTime now)
    {
        _logger.LogWarning(
            "Retiring unsent {Kind} notification {NotificationId} for task {TaskId} because event {SourceEventId} no longer matches the task end (queue {QueueMessageId})",
            note.Kind, note.Id, note.TaskId, note.SourceEventId, note.QueueMessageId);
        note.State = LandNotificationState.NotRequired;
        note.LastErrorCode = "task_end_superseded";
        note.LastErrorAt = now;
        note.ConcurrencyToken = Guid.NewGuid();
    }

    private static bool FirstCompletionAttempt(SessionQueuedMessage row) =>
        row.DeliveryAttempts == 0 && row.SourceLandNotificationId != null && row.SourceTaskId != null
        && row.ConversationKey?.StartsWith(TaskCompletionNotification.KeyPrefix, StringComparison.Ordinal) == true;

    // Avoid composing or spilling a known obsolete end. A task can still reopen during
    // composition, so the first-attempt claim always makes the final decision.
    private async Task<FlushResult?> RetireObsoleteEndsAsync(ISessionMessageQueueStore store,
        IReadOnlyList<SessionQueuedMessage> run, CancellationToken ct, ITransactionScope? claim = null,
        ITrackedValues? beforeSpill = null, SessionQueuedMessage? spillOwner = null)
    {
        var first = run.Where(FirstCompletionAttempt).ToDictionary(m => m.SourceLandNotificationId!.Value);
        var ids = first.Keys.ToArray();
        if (claim is null && !await store.HasObsoleteEndsAsync(ids, ct)) return null;
        await using var early = claim is null ? await store.BeginOrJoinAsync(ct) : null;
        var head = run[0];
        var obsolete = await store.LockObsoleteEndsAsync(head.AgentSessionId, first.Values.Select(m => m.Id).ToArray(),
            first.Values.Select(m => m.SourceTaskId!.Value).ToArray(), ids, ct);
        if (obsolete is null) return FlushResult.LateConfirmed;
        if (obsolete.Count == 0) return null;
        // BindGeneratedSpill already acknowledged the staged delegation pointer. Undo
        // its held bytes and path (and SendNow's pointer) before saving any cancellation.
        if (beforeSpill is not null) store.RestoreValues(spillOwner ?? head, beforeSpill);
        var now = UtcNow();
        foreach (var note in obsolete)
        {
            var row = first[note.Id];
            row.Status = QueuedMessageStatus.Canceled;
            row.CanceledAt = now;
            CloseObsoleteEnd(note, now);
        }
        await store.SaveAsync(ct);
        await (claim ?? early!).CommitAsync(ct);
        return FlushResult.Recompose;
    }

    /// <summary>CARD-0544 D-9. The Completion obligations (untracked) whose keyed rows are in this run.</summary>
    private static async Task<List<AgentTaskLandNotification>> CompletionNotificationsForRunAsync(
        ISessionMessageQueueStore store, IReadOnlyList<SessionQueuedMessage> run, CancellationToken ct)
    {
        var keyed = run.Where(m => m.SourceLandNotificationId != null)
            .Select(m => m.SourceLandNotificationId!.Value).ToList();
        if (keyed.Count == 0)
            return [];
        return await store.ListCompletionNotificationsAsync(keyed, ct);
    }

    /// <summary>
    /// CARD-0544 G-108. Before a first attempt, every Completion rendering (distilled, polled,
    /// raw) must still start with its snapshot's exact header; one that does not is replaced by
    /// the raw fallback. Frozen renderings are replayed, never re-judged.
    /// </summary>
    private static bool ResetUnauthorizedCompletionRenderings(
        IReadOnlyList<SessionQueuedMessage> run, IReadOnlyList<AgentTaskLandNotification> completions)
    {
        var changed = false;
        foreach (var notification in completions)
        {
            if (notification.CompletionDeliveryJson is not null)
                continue;
            var snapshot = TaskCompletionNotification.TryReadSnapshot(notification.CompletionSnapshotJson);
            var row = run.First(m => m.SourceLandNotificationId == notification.Id);
            if (snapshot is null || row.DeliveryAttempts > 0 || TaskCompletionNotification.RenderingKeepsHeader(snapshot, row.Body))
                continue;
            row.Body = notification.Body;
            changed = true;
        }
        return changed;
    }

    /// <summary>
    /// CARD-0604 D-3. Re-stage a REMOTE session's spilled body when a frozen Completion rendering
    /// is replayed. The frozen wire text is the pointer; the body itself is reconstructed from the
    /// members' own frozen logical notes, which is exactly what was composed and spilled on the
    /// first attempt. A local session, an unspilled rendering or a rendering whose members are not
    /// all frozen stages nothing.
    /// </summary>
    internal async Task RestageCommittedSpillAsync(
        ISessionMessageQueueStore store, Guid sessionId, IReadOnlyList<SessionQueuedMessage> run,
        IReadOnlyList<AgentTaskLandNotification> completions, string wire, CancellationToken ct)
    {
        if (_remoteSpills is null)
            return;
        var runnerCwd = await store.FindRunnerCwdAsync(sessionId, ct);
        if (string.IsNullOrWhiteSpace(runnerCwd))
            return;

        var logicals = new List<string>(run.Count);
        foreach (var row in run)
        {
            var notification = completions.FirstOrDefault(n => n.Id == row.SourceLandNotificationId);
            if (notification is null
                || TaskCompletionNotification.TryReadDelivery(notification.CompletionDeliveryJson) is not { } delivery)
                return;
            logicals.Add(delivery.LogicalNote);
        }

        var composed = logicals.Count == 1
            ? logicals[0]
            : ChannelPromptFormat.FormatBatch(logicals.Take(logicals.Count - 1).ToList(), logicals[^1]);
        // The wire text IS the body when nothing was spilled; only a pointer needs a body behind it.
        if (string.Equals(wire, composed, StringComparison.Ordinal))
            return;

        var relative = TypedBodySpill.InboxRelativePath(SpillStem(run, wire));
        _remoteSpills.Stage(sessionId, runnerCwd!, new PhoneHomeInputSpill(relative, composed));
    }

    private static string SpillStem(IReadOnlyList<SessionQueuedMessage> run, string wire) =>
        (run.FirstOrDefault(m => IsOwnedSpillPointer(wire, m.Id)) ?? run[0]).Id.ToString("D");

    /// <summary>
    /// CARD-0544 G-106/G-110. Freeze each Completion member's logical note, the exact composed wire
    /// text, batch membership and any spill identity. Only a still-unfrozen row is written, so a
    /// concurrent replay cannot replace a committed rendering.
    /// </summary>
    internal static async Task FreezeCompletionRenderingAsync(
        ISessionMessageQueueStore store, Guid sessionId, IReadOnlyList<SessionQueuedMessage> run,
        IReadOnlyList<AgentTaskLandNotification> completions, IReadOnlyDictionary<Guid, string> logicalBodies,
        string composed, string wire, bool spilled, DateTime now, CancellationToken ct)
    {
        string? spillPath = null;
        string? spillSha = null;
        if (spilled)
        {
            var stem = SpillStem(run, wire);
            var session = await store.FindSessionCwdsAsync(sessionId, ct);
            // CARD-0604 D-4. A REMOTE session's file is written by the RUNNER, under RunnerCwd,
            // with POSIX separators -- the same join RunnerWorkspaceService.WriteSpillAsync makes.
            // Deriving it from the desktop Cwd froze a Windows path that exists on neither
            // machine, so the receipt named a file nobody could ever open.
            if (!string.IsNullOrWhiteSpace(session?.RunnerCwd))
            {
                spillPath = session.RunnerCwd!.Replace('\\', '/').TrimEnd('/')
                    + "/" + TypedBodySpill.InboxRelativePath(stem);
                spillSha = TaskCompletionNotification.Sha256(composed);
            }
            else if (!string.IsNullOrWhiteSpace(session?.Cwd))
            {
                spillPath = TypedBodySpill.InboxAbsolutePath(session.Cwd!, stem);
                spillSha = TaskCompletionNotification.Sha256(composed);
            }
        }
        var members = run.Select(m => m.Id).ToList();
        foreach (var notification in completions)
        {
            if (notification.CompletionDeliveryJson is not null)
                continue;
            var row = run.First(m => m.SourceLandNotificationId == notification.Id);
            var logical = logicalBodies[row.Id];
            var kind = logical == notification.Body ? "raw"
                : logical.Contains("Report withheld", StringComparison.Ordinal) ? "polled" : "distilled";
            if (run.Count > 1) kind += "+batch";
            if (spilled) kind += "+spill";
            var json = TaskCompletionNotification.SerializeDelivery(new TaskCompletionNotification.Delivery(
                TaskCompletionNotification.SnapshotVersion, kind, logical, wire, TaskCompletionNotification.Sha256(wire),
                members, spillPath, spillSha, now));
            await store.SetCompletionDeliveryIfNullAsync(notification.Id, json, ct);
        }
    }

    private static async Task RevertRunAsync(ISessionMessageQueueStore store, IReadOnlyList<SessionQueuedMessage> run,
        bool refundUnwrittenPointer = false)
    {
        foreach (var m in run)
        {
            m.Status = QueuedMessageStatus.Pending;
            m.SentAt = null;
            if (refundUnwrittenPointer)
            {
                BootPromptDeliveryHistory.DiscardUnwrittenAttempt(store.BootHistory, m);
                m.DeliveryAttempts--;
                m.LastDeliveryStartedAt = null;
                m.LastDeliveryGeneration = null;
                m.LastDeliveryBaselineSequence = null;
                ClearAttemptVerdict(m);
            }
        }
        // Not the caller's token: when the revert is racing shutdown, completing it is the point.
        await store.SaveAsync(CancellationToken.None);
    }

    // CARD-2850: when the task is over, nobody needs its brief any more. Such a row is canceled and not paged.
    private static async Task<HashSet<Guid>> ListSettledTasksAsync(
        ISessionMessageQueueStore store, IEnumerable<SessionQueuedMessage> rows, CancellationToken ct)
    {
        var ids = rows.Where(m => m.ExecutionTaskId != null).Select(m => m.ExecutionTaskId!.Value).Distinct().ToList();
        return ids.Count == 0 ? [] : (await store.ListTaskStatusesAsync(ids, ct))
            .Where(t => AgentTaskService.IsSettled(t.Status)).Select(t => t.Id).ToHashSet();
    }

    // CARD-2850: a Sent row that nobody settled within the window, because the server was down or a turn lasted longer.
    // An Enter or a second copy is no longer safe. The transcript is asked a last time, then a person decides.
    private async Task ParkForgottenAsync(DateTime now, CancellationToken ct)
    {
        var forgotten = QueueAttention.InterruptedSent(now - InterruptedAttemptWindow, now - DeliveryFailurePage.Window);
        List<RunningSessionBinding> sessions;
        await using (var scope = _scopeFactory.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
            sessions = await store.ListRunningBindingsAsync(await store.ListDistinctSessionIdsAsync(forgotten, ct), ct);
        }
        foreach (var sessionId in sessions.Select(s => s.Id))
        {
            var sem = GetLock(sessionId);
            await sem.WaitAsync(ct);
            try
            {
                await using var scope = _scopeFactory.CreateAsyncScope();
                var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
                if (await ReadWorkingAsync(store, sessionId, ct))
                    continue;
                var rows = (await store.ListTrackedForSessionAsync(sessionId, forgotten, orderBySequence: true, ct))
                    .Where(m => m.MaintenanceKind == RemoteControlMaintenanceKind.None && m.RulesRefreshKey is null
                        && !IsAutoCompact(m) && !StandingResumeNote.IsNote(m)).ToList();
                // After a start of the server its runner may not be connected yet. Then a later pass asks.
                if (rows.Count == 0
                    || await _runtime.CatchUpLastRecordsAsync(sessionId, ct) is var records && records == AgentSessionRuntime.LastRecords.Unread)
                    continue;
                await LateConfirmAttemptedMessagesAsync(store, sessionId, rows, ct);
                // A runner that was restarted too answers, but has perhaps not found the transcript file yet.
                if (records == AgentSessionRuntime.LastRecords.None && UtcNow() - _startedAt < PersonsTextLimit)
                    continue;
                rows.RemoveAll(m => m.Status != QueuedMessageStatus.Sent || m.DeliveryVerdict != null);
                var settled = await ListSettledTasksAsync(store, rows, ct);
                foreach (var row in rows.Where(m => m.ExecutionTaskId is { } task && settled.Contains(task)).ToList())
                {
                    row.Status = QueuedMessageStatus.Canceled;
                    row.CanceledAt = UtcNow();
                    rows.Remove(row);
                    _logger.LogInformation("Canceled brief {MessageId} of the settled task {TaskId}: nothing confirms that it arrived",
                        row.Id, row.ExecutionTaskId);
                }
                // Nobody can read Grok's box, so its row stays Sent under an alert of its own, and a record still settles it.
                rows = rows.Except(await store.ListComposerlessUnknownAsync(sessionId, ct)).ToList();
                // CARD-2844: a brief that names a file keeps its tries for a new process.
                var kind = await TryGetSessionKindAsync(sessionId, ct);
                if (rows.Where(m => IsCodexPointer(kind, m)).ToList() is { Count: > 0 } pointers)
                    await DeferPointersAsync(store, sessionId, pointers, ct);
                rows.RemoveAll(m => IsCodexPointer(kind, m));
                foreach (var row in rows)
                    row.DeliveryAttempts = MaxAttempts;
                StampAttemptVerdict(rows, DeliveryVerdict.NoTranscriptRecord, UtcNow());
                await RevertRunAsync(store, rows);
            }
            finally
            {
                sem.Release();
            }
            await PublishQueueChangedAsync(await GetQueueAsync(sessionId, ct), ct);
        }
    }

    // Claude has a real composer region and Codex has its provider-specific pointer
    // reader. Keep their recovery paths; a whole-screen substring is no such reader.
    private async Task<FlushResult?> HoldComposerlessUnknownLockedAsync(
        ISessionMessageQueueStore store, Guid sessionId, CancellationToken ct, LateConfirmCollector? lateConfirmed = null)
    {
        var unknown = await store.ListComposerlessUnknownAsync(sessionId, ct);
        if (unknown.Count == 0) return null;

        await _runtime.CatchUpTranscriptAsync(sessionId, ct);
        var late = await LateConfirmAttemptedMessagesAsync(store, sessionId, unknown, ct);
        lateConfirmed?.Record(late);
        var remaining = unknown.Where(m => m.Status == QueuedMessageStatus.Sent && m.DeliveryVerdict == null).ToList();
        if (remaining.Count > 0)
            await RecordUnknownInputAttentionAsync(sessionId, remaining, ct);

        // No screen classification, attempt charge, generation reset, Enter, or body write.
        // An operator owns recovery after attention; a complete UserPrompt still wins later.
        return late.Confirmed > 0 ? FlushResult.LateConfirmed
            : late.Truncated > 0 ? FlushResult.Failed : FlushResult.Nothing;
    }

    private const string UnknownInputReason = "input-delivery-unknown";

    private async Task RecordUnknownInputAttentionAsync(
        Guid sessionId, IReadOnlyList<SessionQueuedMessage> remaining, CancellationToken ct, string? heldBy = null)
    {
        var started = remaining.Min(m => m.LastDeliveryStartedAt ?? m.SentAt ?? m.CreatedAt);
        if (UtcNow() - started < InterruptedAttemptAge) return;
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
            // Durable episode dedup survives service recreation. A genuinely new attempt
            // has a later start and therefore owes its own decision if it too stays unknown.
            if (await store.HasIncidentSinceAsync(sessionId, UnknownInputReason, started, ct)) return;
            var owner = await SessionOwnerLookup.ResolveOwningAgentIdAsync(store.Owners, sessionId, ct);
            await scope.ServiceProvider.GetRequiredService<AgentSupervisorService>().RecordIncidentAsync(
                owner, sessionId, AgentIncidentKind.DeliveryTransportFailed, AlertSeverity.Error,
                heldBy is null
                    ? "Input delivery is still unknown after the transcript confirmation deadline; "
                        + "orchestrator decision required. The attempt is held for a complete UserPrompt "
                        + "or explicit recovery. No automatic Enter, retype, or process stop is authorized."
                    : $"Typed input is still unconfirmed after the transcript deadline: the screen reads '{heldBy}', "
                        + "so Enter is withheld. Recovery presses Enter only, never retypes, once the composer "
                        + "reads again. Orchestrator decision required.",
                failureReason: UnknownInputReason, ct: ct);
            await store.SaveAsync(ct);
            if (owner is Guid agentId)
                await _eventBus.PublishToAllAsync("AgentChanged", new AgentChangedEventDto(agentId), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Keep the unknown attempt held; the next watchdog pass retries the notice.
            _logger.LogError(ex, "Failed to record unknown Input attention for session {SessionId}", sessionId);
        }
    }

    private async Task<List<SessionQueuedMessage>> LoadInterruptedSentRunAsync(
        ISessionMessageQueueStore store, Guid sessionId, CancellationToken ct)
    {
        var now = UtcNow();
        var ageFloor = now - InterruptedAttemptAge;
        var windowFloor = now - InterruptedAttemptWindow;
        // CARD-0501 re-review R2: the SAME expression the sweep discovers on, so the two cannot
        // drift. This selector has no attempts-cap clause on purpose — see QueueAttention.
        var rows = await store.ListTrackedForSessionAsync(
            sessionId, QueueAttention.InterruptedSent(ageFloor, windowFloor), orderBySequence: true, ct);
        if (rows.Count == 0)
            return rows;

        var head = rows[0];
        return rows
            .Where(m => m.LastDeliveryStartedAt == head.LastDeliveryStartedAt
                && m.Origin == head.Origin
                && m.ConversationKey == head.ConversationKey)
            .ToList();
    }

    /// <summary>
    /// CARD-0340 S3 / CARD-0342 shared recovery: transcript first, then Enter-only when the
    /// composer-box reading says the typed body is still there, otherwise revert a <c>Sent</c>
    /// run to Pending with attempts kept. Never claims the composer is empty when a snapshot
    /// cannot be read or Claude's box cannot be read.
    /// </summary>
    private async Task<FlushResult> RecoverDeliveryRunLockedAsync(
        ISessionMessageQueueStore store,
        Guid sessionId,
        IReadOnlyList<SessionQueuedMessage> run,
        CancellationToken ct,
        PtyDeliveryCeilings ceilings,
        LateConfirmCollector? lateConfirmed = null,
        bool retainOnClear = false)
    {
        if (run.Count == 0 || !await CanWriteResumeInputAsync(store, sessionId, ct))
            return FlushResult.Nothing;
        if (run.Any(m => m.MaintenanceKind != RemoteControlMaintenanceKind.None))
            return FlushResult.Nothing;
        if (await IsModalBlockedLockedAsync(store, sessionId, ct))
            return FlushResult.Nothing;

        var kind = await TryGetSessionKindAsync(sessionId, ct);
        var compact = IsCompactCommand(kind, run[0].Body);
        if (compact) await _runtime.CatchUpTranscriptAsync(sessionId, ct);
        var late = await LateConfirmAttemptedMessagesAsync(store, sessionId, run, kind, ct);
        lateConfirmed?.Record(late);
        var remaining = run
            .Where(m => m.Status == QueuedMessageStatus.Sent && m.DeliveryVerdict == null)
            .ToList();
        if (remaining.Count == 0)
        {
            // A manual boundary ends the turn. Let this same flush send the waiting brief.
            if (late.Confirmed > 0 && !compact)
                return FlushResult.LateConfirmed;
            return late.Truncated > 0 ? FlushResult.Failed : FlushResult.Nothing;
        }

        foreach (var message in remaining)
            if (!await SupervisionInputCurrentAsync(store, message, ct)) return FlushResult.Nothing;

        // CARD-0501 re-review F3: the attempts cap is DURABLE, but it is filtered in
        // DeliverNextLockedAsync over the PENDING set only — and interrupted-Sent recovery runs
        // before that filter, selecting purely on Status/verdict/age. A crash between the Enter-only
        // charge and its failure handler (the seam EnterOnlyConfirmLockedAsync documents) leaves the
        // row Sent, verdict null, ALREADY AT the cap; without this the next sweep presses Enter
        // again and charges MaxAttempts+1, and the cycle that CARD-0501 exists to bound repeats
        // without limit.
        //
        // The cap is therefore enforced here too, by falling through to the revert below: Pending
        // with attempts kept is exactly the parked shape every `DeliveryAttempts >= MaxAttempts`
        // predicate already reads, so the row becomes visible-and-parked, stays late-confirmable on
        // every later flush, and is covered by the F1 composer hold — which is what keeps the body
        // still standing in the composer from being typed on top of. No verdict is invented: the
        // crash lost that observation, and inventing one would claim evidence we never had.
        //
        // All-or-nothing across the run: a recovered run is ONE composed body under ONE Enter, so a
        // single capped row means none of it may be submitted.
        var atCap = remaining.Any(m => m.DeliveryAttempts >= MaxAttempts);

        var currentGeneration = await CaptureSessionGenerationAsync(sessionId, ct);
        var generationChanged = currentGeneration is { } current
            && remaining.Any(m => DeliveryGenerationChanged(m, current));
        var personsText = false;
        if (!generationChanged && !atCap)
        {
            if (await RecoverPointerAsync(store, sessionId, remaining, ceilings, ct) is { } pointerRecovery)
                return pointerRecovery;
            var body = ReconstructRunBody(remaining);
            if (kind is not { } sessionKind)
                return FlushResult.Nothing;
            // CARD-2822: a person's text can stay for longer than the window in which a Sent row is looked at. A Pending
            // row waits for its end, and the transcript and the box are asked again before anything is typed.
            personsText = await ReadPersonsTextAsync(sessionId, sessionKind, body, ct) == PersonsText.Stands;
            var reading = personsText
                ? new TypedComposerReading(TypedComposerFinding.Clear, remaining[0].Id)
                : await ClassifyTypedComposerAsync(sessionId, sessionKind, [(remaining[0].Id, body)], ct);
            // CARD-2836: as a Pending row it waits for the box, and somebody hears of it if that does not come back.
            if (reading.Finding == TypedComposerFinding.HeadOccupied && await LeftTheBoxAsync(sessionId, sessionKind, body, ct))
                reading = new(TypedComposerFinding.Clear, reading.BodyId);
            if (ComposerStillHoldsTypedBody(reading.Finding))
            {
                if (compact && !await ClaudeBoxHoldsAsync(sessionId, body, ct))
                    return FlushResult.Nothing; // A person's draft (CARD-2809).
                if (retainOnClear && (await _runtime.TryGetLiveSnapshotAsync(sessionId, ct) is not { } freshSnapshot
                    || !ComposerDeliveryEvidence.HeadFragmentIsVisibleWhole(freshSnapshot.RenderedScreen,
                        PtyInputEncoding.NormalizeBody(body.Trim()))))
                    return FlushResult.Nothing;
                return await EnterOnlyConfirmLockedAsync(store, sessionId, remaining, body, ct, ceilings);
            }
            if (reading.Finding != TypedComposerFinding.Clear)
            {
                _logger.LogInformation(
                    "Leaving interrupted delivery on session {SessionId} untouched: the composer "
                    + "cannot be shown empty",
                    sessionId);
                return FlushResult.Nothing;
            }
        }

        if (!generationChanged && (retainOnClear || compact))
            return FlushResult.Nothing;

        foreach (var message in remaining.Where(m => m.Status == QueuedMessageStatus.Sent))
        {
            message.Status = QueuedMessageStatus.Pending;
            message.SentAt = null;
        }

        await store.SaveAsync(ct);
        _logger.LogInformation(
            "Reverted {Count} interrupted Sent message(s) on session {SessionId} to Pending "
            + "(attempts kept); {Reason}, so {Next}",
            remaining.Count, sessionId,
            atCap ? $"a message in the run has already been charged {MaxAttempts} attempt(s)"
                : generationChanged ? "delivery generation changed"
                : personsText ? "a person's text holds the terminal"
                : "the composer is clear of the typed body",
            atCap ? "it parks for a human rather than consuming another attempt"
                : "the ordinary path may re-type");
        return FlushResult.Nothing;
    }

    // anyText: the limit of a person's text is over, or the box of Codex or Grok cannot be read more closely (CARD-2822).
    private static bool CanRetryEnter(
        AgentKind? kind, string screen, string body, bool correction, out string? draft, bool anyText = false)
    {
        draft = null;
        if (kind != AgentKind.ClaudeCode || !ClaudeScreen.TryReadComposer(screen, out draft))
            return !correction || anyText && kind != AgentKind.ClaudeCode; // Ordinary overflow has its own CARD-2742 reading.
        if (anyText)
            return true;
        if (draft.StartsWith("[Pasted text #", StringComparison.Ordinal) && body.Contains('\n'))
            return draft.EndsWith($" +{body.Count(c => c == '\n')} lines]", StringComparison.Ordinal);
        return correction ? ComposerDeliveryEvidence.WholeBodyEquals(body, draft)
            : ComposerDeliveryEvidence.IsVisible("", draft, body) && !ComposerDeliveryEvidence.TextFollows(draft, body);
    }

    private async Task<FlushResult> EnterOnlyConfirmLockedAsync(
        ISessionMessageQueueStore store,
        Guid sessionId,
        IReadOnlyList<SessionQueuedMessage> run,
        string body,
        CancellationToken ct,
        PtyDeliveryCeilings ceilings, bool sendingCorrectionNow = false, bool boxNotEmpty = false)
    {
        foreach (var message in run)
            if (!await SupervisionInputCurrentAsync(store, message, ct)) return FlushResult.Nothing;
        if (!await CanWriteResumeInputAsync(store, sessionId, ct)) return FlushResult.Nothing;
        var kind = await TryGetSessionKindAsync(sessionId, ct);
        var head = run[0];
        if (head.SpecialistInputPolicyJson is not null)
        {
            await SpillQueueBodyAsync(sessionId, body, "", null, store, ct, ceilings,
                head.SpecialistInputPolicyJson);
            if (head.ExecutionDeadlineAt <= UtcNow()) return FlushResult.Nothing;
        }
        var observable = head.LastDeliveryBaselineSequence is not null;
        var baseline = new TranscriptBaseline(observable, head.LastDeliveryBaselineSequence ?? 0,
            head.LastDeliveryGeneration, head.LastDeliveryStartedAt);
        DateTime? unobservableFrom = null;
        if (!observable && head.LastDeliveryStartedAt is { } started)
        {
            unobservableFrom = started - TimeSpan.FromSeconds(
                Math.Max(0, _verification.UnobservableBaselineConfirmClockToleranceSeconds));
        }

        if (await _runtime.TryGetLiveSnapshotAsync(sessionId, ct) is not { } before
            || boxNotEmpty && !BoxHoldsText(kind, before.RenderedScreen, body))
            return FlushResult.Nothing;

        var correction = IsCorrection(head);
        var abandoned = await ReadPersonsTextAsync(sessionId, kind, body, ct) == PersonsText.Abandoned;
        if (!CanRetryEnter(kind, before.RenderedScreen, body, correction, out var draft, abandoned || boxNotEmpty))
            return FlushResult.Nothing;
        // Then the message may have left the box long ago, without a record. It must not be typed a second time.
        var mayHaveArrived = abandoned && !BoxShowsBody(kind, before.RenderedScreen, body);

        var submitBaseline = await SettlePostEvidenceAsync(sessionId, ct);
        var capturedGeneration = await CaptureSessionGenerationAsync(sessionId, ct);
        var pointerAttempt = PointerFor(kind, head, capturedGeneration);
        if (pointerAttempt is not null)
        {
            await _runtime.CatchUpTranscriptAsync(sessionId, ct);
            var late = await LateConfirmAttemptedMessagesAsync(store, sessionId, run, ct);
            if (late.Handled > 0) return late.Confirmed > 0 ? FlushResult.LateConfirmed : FlushResult.Failed;
            if (!(await ObservePointerAsync(sessionId, body, pointerAttempt, ct)).CompleteComposer)
            {
                await DeferPointersAsync(store, sessionId, run, ct);
                return FlushResult.Nothing;
            }
            PointerMilestone(sessionId, pointerAttempt, "enter-only");
        }
        if (!correction && pointerAttempt is null
            && await ReadPersonsTextAsync(sessionId, kind, body, ct) == PersonsText.Stands)
        {
            await ReportHeldByDraftAsync(sessionId, head.LastDeliveryStartedAt ?? head.CreatedAt);
            return FlushResult.Nothing;
        }
        // CARD-2836: the last look before the Enter. A dialog can have opened since the first one.
        if (kind != AgentKind.ClaudeCode && !(await _runtime.TryGetLiveSnapshotAsync(sessionId, ct) is { RenderedScreen: var last }
                && (abandoned || boxNotEmpty ? BoxHoldsText(kind, last, body) : StillInBox(kind, null, last, body))))
            return FlushResult.Nothing;
        try
        {
            await _runtime.SendInputAsync(sessionId, "\r", ct, taskLaunch: await TaskLaunchForAsync(store, head, ct),
                correction: correction, expectedComposer: correction ? draft : null);
        }
        catch (Exception ex) when (IsHerdrUnreachable(ex))
        {
            return FlushResult.Nothing;
        }
        catch (ProviderDialogInputRefusedException ex)
        {
            // CARD-2488: a refused Enter wrote nothing; the run keeps its custody for a later sweep.
            _logger.LogInformation(
                "Enter-only recovery for session {SessionId} was withheld ({Reason}); leaving {Count} message(s) for a later sweep",
                sessionId, ex.Reason, run.Count);
            return FlushResult.Nothing;
        }

        if (mayHaveArrived)
        {
            foreach (var message in run)
                message.DeliveryAttempts = MaxAttempts;
            await store.SaveAsync(CancellationToken.None);
        }

        if (sendingCorrectionNow)
        {
            // A working Claude can queue this Enter until the tool finishes. Keep the original attempt floor.
            head.Status = QueuedMessageStatus.Sent;
            head.SentAt = UtcNow();
            ClearAttemptVerdict(head);
            await store.SaveAsync(CancellationToken.None);
        }

        _logger.LogInformation(
            "Enter-only recovery for {Count} message(s) on session {SessionId}: the composer still "
            + "holds the typed body, so nothing is re-typed",
            run.Count, sessionId);

        DeliveryOutcome outcome;
        try
        {
            outcome = await WaitForTranscriptConfirmAsync(
                sessionId, body, baseline, submitBaseline.Sequence, before.RenderedScreen, kind,
                ct, ceilings, unobservableFrom, firstInputDeadlineAt: FirstInputDeadline(run), pointerAttempt: pointerAttempt,
                resumeNote: StandingResumeNote.IsNote(head), correction: correction, onlyIntoText: mayHaveArrived);
            outcome = outcome with { PointerConsumed = pointerAttempt is not null };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Enter-only recovery for session {SessionId} threw; leaving {Count} message(s) for a later sweep",
                sessionId, run.Count);
            return FlushResult.Nothing;
        }

        var ids = run.Select(m => m.Id).ToList();
        if (CompletedDelivery(outcome.Verdict))
        {
            var now = UtcNow();
            var accepted = AcceptedByCompleteUserPrompt(outcome);
            if (accepted)
                await store.RecordCompletionReceiptsAsync(run, ct);
            foreach (var message in run)
            {
                message.Status = QueuedMessageStatus.Sent;
                message.SentAt ??= now;
                message.DeliveryVerdict = DeliveryVerdict.Delivered;
                message.DeliveryVerdictAt = now;
                if (accepted)
                    message.RemoteSpillBody = null;
            }

            await ArmBootReplyWatchAsync(store, sessionId, ct);
            await SaveDeliveredAsync(store, sessionId, run, outcome, ct);
            foreach (var message in run)
                LogCheckTranscriptConfirmation(message, outcome.HasCompleteUserPrompt);
            return FlushResult.Delivered;
        }

        if (outcome.Different)
        {
            await HandleDifferentPromptAsync(sessionId, ids, outcome, ct);
            return FlushResult.Failed;
        }

        if (sendingCorrectionNow && outcome.Verdict == DeliveryVerdict.NoTranscriptRecord)
            throw new ConflictException(SendNowHold("Typed but unconfirmed. Do not resend", head.CreatedAt));
        if (outcome.Verdict == DeliveryVerdict.BackendUnreachable)
            return FlushResult.Nothing;

        // Success finishes the original typing. Failure consumes another bounded recovery cycle;
        // retain its typing time, transcript floor and generation for late-confirm.
        //
        // The charge is saved BEFORE the handler runs and in a different scope from it, deliberately
        // (CARD-0501 D-3): HandleDeliveryFailureAsync reloads the rows and computes "parked" from the
        // count it reads, so the count has to be durable first. A crash in between therefore costs
        // the attempt and loses the incident, which is the safe direction — the alternative is an
        // Enter-only cycle that can repeat without bound. The boundary below is the observation seam
        // for that ordering; production installs the no-op base class.
        foreach (var message in run)
        {
            BootPromptDeliveryHistory.RecordAttempt(store.BootHistory, message, UtcNow());
            // Neither does a cycle count that a person ended by typing: three of them are no reason to give up.
            if (!mayHaveArrived && !outcome.HeldByDraft)
                message.DeliveryAttempts++;
        }
        await store.SaveAsync(ct);
        using (var boundaryScope = _scopeFactory.CreateScope())
            if (boundaryScope.ServiceProvider.GetService<LandDeliveryBoundary>() is { } chargeBoundary)
                await chargeBoundary.ReachedAsync(
                    "queue-enter-only-charged", head.ExecutionTaskId ?? Guid.Empty, head.Id, ct);
        // A terminal that took the Enter does not hang. A dialog over the box is an effect of it too.
        var tookEnter = mayHaveArrived && CanReadBoxOf(kind)
            && await _runtime.TryGetLiveSnapshotAsync(sessionId, ct) is { } after && !BoxHoldsText(kind, after.RenderedScreen, body);
        await HandleDeliveryFailureAsync(sessionId, ids, outcome.Verdict, ct, capturedGeneration,
            enterOnlyRecovery: true, pointerConsumed: outcome.PointerConsumed,
            heldByDraft: outcome.HeldByDraft || outcome.NoBox || tookEnter, mayHaveArrived: mayHaveArrived || outcome.NoBox);
        // CARD-2849: such a cycle is not counted, so a key after each Enter would hide a terminal that hangs for good.
        if (outcome.HeldByDraft) await PageHeldByDraftAsync(sessionId, head, ct);
        return FlushResult.Failed;
    }

    private static string ReconstructRunBody(IReadOnlyList<SessionQueuedMessage> run)
    {
        if (run.Count == 1)
            return run[0].Body;
        if (run.All(m => m.Body == run[0].Body))
            return run[0].Body;
        return ChannelPromptFormat.FormatBatch(
            run.Take(run.Count - 1).Select(m => m.Body).ToList(), run[^1].Body);
    }

    // The transport-failure sibling of HandleDeliveryFailureAsync: records the incident (visible on
    // the agent card) but never kills the session — the terminal is not wedged, the path to it
    // failed, and a kill issued over that same path would fail too. Every caller holds a queued
    // row, so the page is the same lost-delivery rule as a verification failure (CARD-2746).
    private async Task RecordTransportFailureAsync(Guid sessionId, Exception failure, CancellationToken ct)
    {
        await RecordTransportIncidentAsync(sessionId, failure, ct);
        await PageLostDeliveriesAsync(sessionId, ct);
    }

    private async Task RecordTransportIncidentAsync(Guid sessionId, Exception failure, CancellationToken ct)
    {
        CompletionDeliveryFailed();
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
            var agent = await store.FindAgentByPersistentSessionAsync(sessionId.ToString("D"), ct);
            if (agent is null)
                return;

            var supervisor = scope.ServiceProvider.GetRequiredService<AgentSupervisorService>();
            await supervisor.RecordIncidentAsync(
                agent.Id, sessionId, AgentIncidentKind.DeliveryTransportFailed, AlertSeverity.Error,
                failure is InputDeliveryUncertainException
                    ? "Input reply was lost. Delivery is unknown; the attempt is waiting for transcript evidence."
                    : $"Message delivery failed in transport before the terminal accepted it: {failure.Message} "
                        + "The message has been returned to the queue for redelivery.",
                raiseAlert: false, ct: ct);
            await store.SaveAsync(ct);
            await _eventBus.PublishToAllAsync("AgentChanged", new AgentChangedEventDto(agent.Id), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Failed to record delivery transport failure for session {SessionId}", sessionId);
        }
    }

    private const int DeliveryUnverifiedDedupMinutes = 10;

    private DeliveryReceiptDto ToReceipt(DeliveryOutcome outcome)
    {
        var degraded = outcome.ConfirmedBy == DeliveryConfirmedBy.Screen;
        return new DeliveryReceiptDto(
            outcome.Verdict.ToString(),
            outcome.ConfirmedBy,
            degraded,
            Reason: degraded
                ? "no matching UserPrompt transcript record arrived within the "
                  + $"{_verification.TranscriptConfirmTimeoutSeconds}s verification window; delivery is "
                  + "unverified until a later matching UserPrompt proves it"
                : null,
            At: UtcNow());
    }

    // CARD-0180: screen-only confirmation is degraded. Warn only once the caller has
    // saved its outcome. A queued attempt keeps a durable verdict for the next sweep.
    private Task SaveDeliveredAsync(ISessionMessageQueueStore store, Guid sessionId,
        IReadOnlyList<SessionQueuedMessage> run, DeliveryOutcome outcome, CancellationToken ct) =>
        outcome.ScreenEnters is int enters
            ? SaveAndReportAsync(store, new ReportableDelivery(sessionId, null, DeliveryVerdict.Delivered,
                run.Select(m => m.Id).ToArray(), AgentIncidentKind.DeliveryUnverified, ScreenEnters: enters), ct)
            : store.SaveAsync(ct);

    private Task ReportScreenOnlyAsync(Guid sessionId, int enters, CancellationToken ct) =>
        TryReportAsync(null, new ReportableDelivery(sessionId, null, DeliveryVerdict.Delivered,
            null, AgentIncidentKind.DeliveryUnverified, ScreenEnters: enters), ct);

    // Sibling of RecordTransportFailureAsync: surfaces an oversize delivery on the agent card and
    // the alert feed. Best-effort by design — an unowned session (no agent row) still gets the log
    // line above, and failing to record must never abort the delivery it is only annotating.
    private async Task RecordOversizeAsync(
        Guid sessionId, int length, PtyDeliveryCeilings ceilings, CancellationToken ct)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
            var agent = await store.FindAgentByPersistentSessionAsync(sessionId.ToString("D"), ct);
            if (agent is null)
                return;

            var supervisor = scope.ServiceProvider.GetRequiredService<AgentSupervisorService>();
            await supervisor.RecordIncidentAsync(
                agent.Id, sessionId, AgentIncidentKind.OversizedTerminalDelivery, AlertSeverity.Warning,
                $"A {length:N0}-byte message was written into this terminal, past the "
                + $"{ceilings.SingleWriteMaxBytes:N0} bytes measured to arrive whole on {ceilings.Backend}. "
                + (ceilings.IsPastePath
                    ? "Beyond that envelope nothing has been measured, and a paste the composer "
                      + "abandons leaves NOTHING rather than a fragment."
                    : "The receiving TUI keeps ONE read chunk per event-loop turn and discards the "
                      + "rest, so part of this — the head, the middle, or all but one chunk — may be "
                      + "missing.")
                + " There is no visible sign either way. Treat what the agent read as unverified.",
                ct: ct);
            await store.SaveAsync(ct);
            await _eventBus.PublishToAllAsync("AgentChanged", new AgentChangedEventDto(agent.Id), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Failed to record oversized delivery for session {SessionId}", sessionId);
        }
    }

    /// <summary>
    /// Result of <see cref="TypeLocalCommandAsync"/> — the shared core of the poll transport and
    /// the local-command arm of <see cref="DeliverAsync"/>. Callers own Esc-before/after,
    /// Navigation, buffer capture, incidents, and kill.
    /// </summary>
    internal enum LocalCommandTypeResult
    {
        /// <summary>Composer never showed the command; Enter was withheld.</summary>
        NotAccepted,
        /// <summary>Enter went out but the output sequence did not advance.</summary>
        NotAdvanced,
        Sent,
    }

    /// <param name="SubmitWithheld">
    /// CARD-2488: the body was typed and the submitting Enter was refused for want of an
    /// observation or by a dialog. The rows stay <c>Sent</c> with no verdict, so interrupted-delivery
    /// recovery settles them from the transcript or presses Enter only. "Send now", which has no row,
    /// adds one (CARD-2821).
    /// </param>
    /// <param name="HeldByDraft">
    /// CARD-2822: no record, and a repeated Enter was held back because it would have submitted a person's text. The
    /// message goes back to the queue, which waits for the end of that text, and the session is not restarted.
    /// </param>
    /// <param name="NoBox">
    /// CARD-2836: no record, and the terminal shows no input box since the Enter, most likely a dialog of the message's
    /// own turn. The message goes back to the queue and is not typed again without the box. The session is not restarted.
    /// </param>
    private readonly record struct DeliveryOutcome(
        DeliveryVerdict Verdict, string? RecordText = null, string ConfirmedBy = DeliveryConfirmedBy.None,
        string? UnavailabilityCode = null, bool SpillWriteFailedBeforeInput = false, bool PointerConsumed = false,
        string? TranscriptKind = null, bool SubmitWithheld = false, bool HasCompleteUserPrompt = false,
        int? ScreenEnters = null, bool HeldByDraft = false, bool NoBox = false,
        int SentLength = 0, int RecordedLength = 0)
    {
        public bool Different => Verdict is DeliveryVerdict.Truncated or DeliveryVerdict.Mismatched;

        public static DeliveryOutcome Difference(string body, string? recorded)
        {
            var sent = PromptSubmissionMatch.Normalize(body).Length;
            var received = PromptSubmissionMatch.Normalize(recorded ?? "").Length;
            return new(received < sent ? DeliveryVerdict.Truncated : DeliveryVerdict.Mismatched,
                SentLength: sent, RecordedLength: received);
        }

        public static DeliveryOutcome Delivered { get; } = new(DeliveryVerdict.Delivered);
        public static DeliveryOutcome Of(DeliveryVerdict verdict, string? recordText = null) =>
            new(verdict, recordText);
        public static DeliveryOutcome Confirmed(string confirmedBy, string? transcriptKind = null) =>
            new(DeliveryVerdict.Delivered, ConfirmedBy: confirmedBy, TranscriptKind: transcriptKind);
    }

    private readonly record struct TranscriptConfirm(
        bool Identity, bool Complete, string? Text, string? Kind, bool HasCompleteUserPrompt = false)
    {
        public static TranscriptConfirm None { get; } = new(false, false, null, null);

        public static TranscriptConfirm Classify(string? body, string? recordText, string kind, bool fullInline = false)
        {
            if (!PromptSubmissionMatch.IsConfirmedBy(body, recordText))
                return None;
            return new(true, fullInline
                ? SpecialistInputPolicy.CompletePromptEquals(body!, recordText)
                : PromptSubmissionMatch.IsCompleteIn(body, recordText), recordText, kind);
        }
    }

    private static Task<bool> RequiresCompleteSpecialistPromptAsync(
        ISessionMessageQueueStore store, Guid sessionId, string body, CancellationToken ct) =>
        store.BodyHasSpecialistPolicyAsync(sessionId, body, ct);

    private static Task<bool> RequiresSubmittedChannelPromptAsync(
        ISessionMessageQueueStore store, Guid sessionId, string body, CancellationToken ct) =>
        store.BodyIsChannelAsync(sessionId, body, ct);

    private async Task<bool> RequiresCompleteSpecialistPromptAsync(
        Guid sessionId, string body, CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        return await RequiresCompleteSpecialistPromptAsync(
            scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>(), sessionId, body, ct);
    }

    private sealed class LateConfirmCollector
    {
        public bool TemporarilyBlocked { get; set; }
        private readonly HashSet<Guid> _messageIds = [];
        private readonly HashSet<Guid> _channelMessageIds = [];

        public void Record(LateConfirmCounts result)
        {
            _messageIds.UnionWith(result.ConfirmedMessageIds);
            _channelMessageIds.UnionWith(result.ConfirmedChannelMessageIds);
        }

        public SessionQueueTurnEndResult ToResult() => new(_messageIds, _channelMessageIds);
    }

    private readonly record struct LateConfirmCounts(
        int Confirmed,
        int Truncated,
        IReadOnlyList<Guid> ConfirmedMessageIds,
        IReadOnlyList<Guid> ConfirmedChannelMessageIds)
    {
        public static LateConfirmCounts Empty { get; } = new(0, 0, [], []);
        public int Handled => Confirmed + Truncated;
    }

    private static ServiceUnavailableException PhoneHomeInputUnavailable() => new(
        "Phone-home runner is unavailable; no message body was sent. Retry when the runner reconnects.",
        PhoneHomeProblemTypes.Unavailable);

    private static bool IsPreBodyPhoneHomeUnavailable(Exception ex) =>
        ex is ServiceUnavailableException { Code: PhoneHomeProblemTypes.Unavailable }
        or PhoneHomeTransportException { Code: PhoneHomeProblemTypes.ConnectionClosedBeforeSend };

    private static bool IsHerdrUnreachable(Exception ex) =>
        Herdr.IsUnreachable(ex)
        || ex is ServiceUnavailableException { Code: var code }
            && (code == PhoneHomeProblemTypes.Unavailable
                || string.Equals(code, "phone_home_unavailable", StringComparison.Ordinal))
        // CARD-0679 D-5: the connection closed before the request was written, so the runner never
        // saw it. A close with the request IN FLIGHT is deliberately not here, nor is a timeout: the
        // runner may have typed it, and refunding the attempt clears the floor the next flush's
        // late-confirm reads, so the body would be typed twice (review 914a96fd D1). Those fall to
        // the transport-failure revert, which keeps the attempt and its baseline.
        || ex is PhoneHomeTransportException { Code: PhoneHomeProblemTypes.ConnectionClosedBeforeSend };

    // CARD-2488: refusals that say nothing about the composer. Any other refusal (missing, exited,
    // generation mismatch, unsupported, or a stale re-Enter whose sequence never moved, CARD-2399)
    // keeps the NoComposerEvidence verdict and its kill.
    private static bool SubmitRefusalKeepsCustody(string reason) =>
        reason is ConditionalInputOutcomes.ObservationUnknown or ConditionalInputOutcomes.ModalBlocked;

    private static string Describe(DeliveryVerdict verdict) => verdict switch
    {
        DeliveryVerdict.NoComposerEvidence => BootPromptDeliveryHistory.MissingComposerEvidence,
        DeliveryVerdict.NoSubmitOutput => "the submitting Enter produced no output",
        DeliveryVerdict.NoTranscriptRecord => "the submitted prompt never became a transcript record",
        DeliveryVerdict.Truncated => "the submitted prompt was truncated",
        DeliveryVerdict.Mismatched => "the submitted prompt contains extra or different text",
        DeliveryVerdict.ForbiddenBody => "the body is forbidden for this agent kind",
        DeliveryVerdict.LocalCommandNotAccepted => "the local TUI command was not accepted by the composer",
        DeliveryVerdict.BackendUnreachable => "the terminal host is unreachable",
        DeliveryVerdict.LateConfirmed => "late-confirmed by a matching UserPrompt",
        DeliveryVerdict.SpillBodyMissing => RemoteSpillUndeliverableException.MissingBodyReason,
        DeliveryVerdict.ModalBlocked =>
            "input was withheld before it was typed: a dialog blocked the composer or the screen could not be read",
        _ => "delivered",
    };

    private static readonly TimeSpan CompactReceiptWindow = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan LookAfterRestart = TimeSpan.FromMinutes(2);

    private TimeSpan InterruptedAttemptAge =>
        TimeSpan.FromSeconds(
            Math.Max(0, _verification.TranscriptConfirmTimeoutSeconds)
            + Math.Max(0, _verification.PostFailureConfirmGraceSeconds)
            + Math.Max(0, _verification.UnobservableBaselineConfirmClockToleranceSeconds));

    private TimeSpan InterruptedAttemptWindow =>
        TimeSpan.FromMinutes(Math.Max(0, _verification.InterruptedAttemptWindowMinutes));

    private static void ClearAttemptVerdict(SessionQueuedMessage message)
    {
        message.DeliveryVerdict = null;
        message.DeliveryVerdictAt = null;
    }

    /// <summary>
    /// Screen-only <see cref="DeliveryVerdict.Delivered"/> has no UserPrompt. Clearing the spill
    /// there drops the bytes before the recipient accepts them, and the retry cannot rewrite them.
    /// </summary>
    private static bool AcceptedByCompleteUserPrompt(DeliveryOutcome outcome) =>
        outcome.ConfirmedBy == DeliveryConfirmedBy.Transcript;

    private void LogCheckTranscriptConfirmation(SessionQueuedMessage message, bool hasCompleteUserPrompt)
    {
        if (!hasCompleteUserPrompt || message.Origin != QueuedMessageOrigin.Check
            || !PromptSubmissionMatch.RequiresTextMatch(message.Body))
            return;

        if (message.SourceTaskId is not Guid taskId
            && !AgentTaskCheckService.TryParseCheckConversationKey(message.ConversationKey, out taskId))
            return;

        _logger.LogInformation(
            "Check delivery for task {TaskId} to session {SessionId} (queue {QueueId}) confirmed by a complete {TranscriptKind} record",
            taskId, message.AgentSessionId, message.Id, TranscriptKinds.UserPrompt);
    }

    private static void StampAttemptVerdict(
        IEnumerable<SessionQueuedMessage> run, DeliveryVerdict verdict, DateTime at,
        bool releaseSpillBody = false)
    {
        foreach (var message in run)
        {
            message.DeliveryVerdict = verdict;
            message.DeliveryVerdictAt = at;
            // The one-line channel reference is itself the confirming UserPrompt. The head
            // row still has to keep the composed batch after that stamp.
            if (releaseSpillBody
                && !string.Equals(
                    message.Body,
                    TypedBodySpill.ClaudeChannelReference(message.Id),
                    StringComparison.Ordinal))
                message.RemoteSpillBody = null;
        }
    }

    /// <summary>
    /// What the session's transcript looked like the instant before we typed. <see cref="Observable"/>
    /// is the CARD-0055 observability gate: with no stored entry at all the transcript is either not
    /// bound yet (a fresh session's launch note is queued before its JSONL exists — CARD-0006) or
    /// binding failed, and there is no ground truth to confirm against. Degrade to the legacy
    /// screen-only verdict there; never fail a delivery for want of a signal.
    ///
    /// <see cref="MaxSequence"/> is the confirmation floor. Stored sequences are ARRIVAL-ordered and
    /// rebased past the session max (the 2026-08-08 backfill bullet), so anything ingested after
    /// this moment sits strictly above it — backfill reordering can neither fake nor hide a match.
    /// </summary>
    private readonly record struct TranscriptBaseline(
        bool Observable, long MaxSequence, DateTime? Generation = null, DateTime? CapturedAt = null);

    private async Task<TranscriptBaseline> CaptureTranscriptBaselineAsync(Guid sessionId, CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
        return await CaptureTranscriptBaselineAsync(store, sessionId, ct);
    }

    private async Task<TranscriptBaseline> CaptureTranscriptBaselineAsync(
        ISessionMessageQueueStore store, Guid sessionId, CancellationToken ct)
    {
        var max = await store.MaxTranscriptSequenceAsync(sessionId, ct);
        var launch = await store.RequireSessionUntrackedAsync(sessionId, ct);
        var noteKey = StandingResumeNote.Key(launch.StartedAt);
        var resumeNote = launch.AgentKind == AgentKind.ClaudeCode && launch.StandingAgentId is not null
            && await store.PendingSystemActionExistsAsync(sessionId, noteKey, ct);
        return new TranscriptBaseline(max is not null || resumeNote, max ?? 0, launch.StartedAt, UtcNow());
    }

    private static bool IsCompactCommand(AgentKind? kind, string body) =>
        kind == AgentKind.ClaudeCode && body.StartsWith('/')
        && FirstCommandToken(body) == ProviderContractCatalog.For(kind.Value).RefocusCompact.Command;

    // CARD-2809: Mode:Now has no row. Without one nothing would wait for the boundary of a /compact that outlasts the
    // confirm window, and the next message would be typed into the compaction. Keep the attempt as the queue does.
    // CARD-2821: the same for a message whose Enter was withheld. It may still stand in the box.
    private async Task KeepUnfinishedAsync(
        Guid sessionId, string body, QueuedMessageOrigin origin, TranscriptBaseline baseline, bool waits, bool parks)
    {
        var ct = CancellationToken.None; // The caller may be gone.
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
        var started = baseline.CapturedAt ?? UtcNow();
        store.Add(new SessionQueuedMessage
        {
            Id = Guid.NewGuid(),
            AgentSessionId = sessionId,
            Body = body,
            Status = waits ? QueuedMessageStatus.Pending : QueuedMessageStatus.Sent,
            Sequence = await store.NextQueueSequenceAsync(sessionId, ct),
            CreatedAt = started,
            SentAt = waits ? null : started,
            DeliveryVerdict = waits ? DeliveryVerdict.NoTranscriptRecord : null,
            DeliveryVerdictAt = waits ? UtcNow() : null,
            Origin = origin,
            DeliveryAttempts = parks ? MaxAttempts : 1,
            LastDeliveryStartedAt = started,
            LastDeliveryGeneration = baseline.Generation,
            LastDeliveryBaselineSequence = baseline.Observable ? baseline.MaxSequence : null,
        });
        await store.SaveAsync(ct);
        if (parks) await PageLostDeliveriesAsync(sessionId, ct);
        else if (waits) await ReportHeldByDraftAsync(sessionId, started);
        await PublishQueueChangedAsync(await GetQueueAsync(sessionId, ct), ct);
    }

    // Unlike an echoed command, a boundary carries no body. Exclude backfill as well as
    // earlier sequence numbers, and never transfer a receipt between process generations.
    private async Task<bool> HasCompactReceiptAsync(Guid sessionId, TranscriptBaseline baseline, CancellationToken ct)
    {
        if (baseline.Generation is not { } generation || baseline.CapturedAt is not { } since)
            return false;
        await using var scope = _scopeFactory.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>()
            .HasManualCompactReceiptAsync(sessionId, generation, baseline.MaxSequence, since, ct)
            && await ClaudeBoxHoldsDraftAsync(sessionId, ct) == false
            && await ComposerStaysEmptyAsync(AgentKind.ClaudeCode, sessionId, ct);
    }

    // Inject text into the session terminal and submit it, reusing the runtime's input path (which also
    // kicks off manual-turn tracking). The body and the submitting carriage return are sent as two
    // separate writes with a short pause between — NOT concatenated. Claude Code's TUI treats text and a
    // trailing CR arriving in a single write as a bracketed paste and folds the CR into a literal newline,
    // so the message lands in the composer but never submits. A delayed, separate CR is the same path
    // RunnerTerminalSession.SendLineAsync uses for prompts, and it submits reliably.
    //
    // For Claude sessions the gap between the two writes is also the VERIFICATION window: the rendered
    // screen must show evidence of the typed body (ComposerDeliveryEvidence — the contract pinned by
    // ClaudeComposerRenderCanaryTests) before the Enter is sent. A wedged terminal leaves no
    // fingerprint, and crucially the Enter is withheld so the message is never lost into a dead
    // composer.
    //
    // What happens AFTER the Enter is CARD-0055's subject. "The output sequence advanced" used to be
    // the delivery verdict, and it is satisfied by any redraw — a spinner, a status line, the composer
    // re-rendering the text it is STILL HOLDING. Measured consequences (session cefed08a): one note
    // marked Sent at 15:16:20Z did not reach Claude until 17:00:09Z, when the NEXT delivery's Enter
    // pushed it in; the next note's own Enter submitted that STALE body, a new UserPrompt record duly
    // appeared with the wrong text, and its own body died with the composer — never in the transcript
    // at all. So a record ARRIVING is not confirmation either: the record's TEXT must be ours.
    //
    // <paramref name="stampedBaseline"/> is the floor the caller already captured and persisted on
    // the message rows before typing; passing it through keeps the stored baseline and the one this
    // confirm loop reads identical. Callers with nothing to persist (Now-mode) pass none.

    private static Task<RunnerTaskLaunch?> TaskLaunchForAsync(
        ISessionMessageQueueStore store, SessionQueuedMessage message, CancellationToken ct) =>
        message.ExecutionTaskId is { } taskId
            ? store.FindTaskLaunchAsync(taskId, message.AgentSessionId, ct)
            : Task.FromResult<RunnerTaskLaunch?>(null);

    private async Task<DeliveryOutcome> DeliverAsync(
        Guid sessionId, string body, CancellationToken ct, TranscriptBaseline? stampedBaseline = null,
        PtyDeliveryCeilings? ceilings = null, DateTime? firstInputDeadlineAt = null,
        // CARD-0650 D-7: the watchdog's direct send disables both overlay arms (S6 proactive Esc,
        // S5 Esc-and-retype). Every existing caller keeps the default.
        bool overlayRecovery = true, PointerAttempt? pointerAttempt = null, bool resumeNote = false, bool correction = false,
        RunnerTaskLaunch? taskLaunch = null)
    {
        if (pointerAttempt is not null || correction) overlayRecovery = false;
        // Line endings are normalized to LF before anything touches the PTY. Measured against real
        // Claude (probe runs 2026-07-31): a \n in written input is ALWAYS a literal newline in the
        // composer, while a \r MID-body acts as Enter and SUBMITS the fragment before it — and
        // current conhost builds strip the bracketed-paste markers from written input, so the wrap
        // alone cannot protect a CR-carrying body. CRLF bodies (Windows/Telegram sources) would
        // fragment exactly like the 2026-07-29 live miss. Shared with every other typing path via
        // PtyInputEncoding (SendLineAsync callers were the 2026-08-08 miss).
        var trimmed = Antiphon.Agents.Pty.PtyInputEncoding.NormalizeBody(body);

        // CARD-2488: carry the withhold's own name, so "Claude dialog snapshot unavailable" (a read
        // that failed) stays distinguishable from "Claude dialog blocks input" (an observed modal).
        if (await ModalBlockReasonAsync(sessionId, ct) is { } heldBy)
            return DeliveryOutcome.Of(DeliveryVerdict.ModalBlocked, heldBy);

        // CARD-0137 S3 / L0: refuse Forbidden bodies before a byte is typed. Codex `/usage` is the
        // founding case — typing it opens a picker whose highlighted option redeems the account's
        // one usage-limit reset, and CARD-0055's confirm loop would re-press Enter into that picker.
        // Matching is the first whitespace-delimited token so `/usage --json` is refused too.
        // Belt-and-braces for rows already in the queue when the EnqueueAsync pre-check lands, and
        // for any future caller that reaches DeliverAsync without going through EnqueueAsync.
        var kind = await TryGetSessionKindAsync(sessionId, ct);
        if (kind is { } refusedKind && TryGetForbiddenReason(refusedKind, trimmed, out var forbiddenReason))
        {
            _logger.LogError(
                "Refusing forbidden body '{Token}' for {Kind} session {SessionId}: {Reason}",
                FirstCommandToken(trimmed), refusedKind, sessionId, forbiddenReason);
            return DeliveryOutcome.Of(DeliveryVerdict.ForbiddenBody, forbiddenReason);
        }

        // Size gate. Above the measured-safe ceiling the pty drops whole 1024-byte chunks of the
        // body and reports success — and because a surviving head or tail is enough for it, the
        // composer-evidence check below certifies the splice as Delivered. That is exactly how a
        // 5 203-char brief and a 5 368-char report reached their readers as coherent-looking
        // fragments on 2026-08-10.
        //
        // The gate is NOT a guarantee that a body under it arrives whole: on 2026-08-11 four
        // bodies of 1 366-2 320 chars arrived as their final 1024-byte chunk alone, passing
        // straight through here without a word. We still deliver —
        // refusing would strand the message with no path forward — but never silently: the caller
        // paths that produce multi-KB bodies (delegation briefs and reports) now spill to a file
        // instead, so anything still arriving here is a case we have not yet given a file path to.
        // Measured in UTF-8 BYTES, because that is the unit loss is measured in (CARD-0027). This
        // used to compare string.Length against PtyInlineSafeChars (4 000 CHARACTERS), which left
        // everything from ~1 KB to 4 KB typed, clipped and silent — the window that swallowed four
        // briefs on 2026-08-11 without raising a thing.
        //
        // WHERE the threshold sits is the pty's business, not ours (CARD-0037): on the inbox conhost
        // it is one 1 024-byte read chunk, on the shipped modern pseudoconsole it is the 86 400-byte
        // single write measured whole. The tripwire is not removed on the modern backend, only
        // moved — anything past the measured envelope is past all evidence, and a delivery nobody
        // has ever watched arrive is exactly what this exists to name. CARD-0025 spills at the
        // call sites, so this arm is the backstop for a write failure (or a future typer). A
        // successful spill must not reach here.
        // CARD-0161: caller threads per-session ceilings; fall back to process-wide for tests.
        ceilings ??= Ceilings;
        await using (var inputScope = _scopeFactory.CreateAsyncScope())
        {
            var inputStore = inputScope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
            var inputPolicyJson = await inputStore.FindSpecialistPolicyByBodyAsync(sessionId, trimmed, ct);
            if (SpecialistInputPolicy.Read(inputPolicyJson) is { } policy)
            {
                var inputSession = await inputStore.RequireSessionUntrackedAsync(sessionId, ct);
                policy.RequireSession(inputSession);
                policy.Fit(trimmed, inputSession.AgentKind, ceilings.Backend);
                ceilings = ceilings with { SingleWriteMaxBytes = policy.MaxUtf8Bytes };
            }
        }
        var bodyBytes = System.Text.Encoding.UTF8.GetByteCount(trimmed);
        if (bodyBytes > ceilings.SingleWriteMaxBytes)
        {
            _logger.LogError(
                "Delivering an OVERSIZED body to session {SessionId}: {Bytes:N0} UTF-8 bytes is past "
                + "the {Limit:N0}-byte single write measured whole on {Backend}. Beyond it we have no "
                + "evidence the body survives, and the recipient cannot tell. Give this path a spill file.",
                sessionId, bodyBytes, ceilings.SingleWriteMaxBytes, ceilings.Backend);
            await RecordOversizeAsync(sessionId, bodyBytes, ceilings, ct);
        }

        // Commands with no transcript receipt get one Enter to avoid selecting a picker item.
        // Claude /compact has a manual boundary receipt even when it omits the typed echo.
        if (kind is { } localKind
            && TryGetLocalCommandFact(localKind, trimmed, out var localFact)
            && !localFact.WritesUserPrompt && !IsCompactCommand(kind, trimmed))
        {
            var typed = await TypeLocalCommandAsync(sessionId, trimmed, ct);
            if (CompletedLocalCommand(typed))
                return DeliveryOutcome.Delivered;
            return DeliveryOutcome.Of(DeliveryVerdict.LocalCommandNotAccepted);
        }

        var verify = _verification.Enabled && await IsVerifiedDeliverySessionAsync(sessionId, ct);
        AgentSessionLiveSnapshot before = default!;
        if (verify)
        {
            if (await _runtime.TryGetLiveSnapshotAsync(sessionId, ct) is { } snapshot)
                before = snapshot;
            else
            {
                // The screen is unobservable (snapshot endpoint down, adopted-but-resyncing, …).
                // That is an observability failure, not a terminal failure — deliver blind rather
                // than wrongly declare the session wedged (the echo-probe lesson).
                _logger.LogDebug(
                    "Delivery to session {SessionId} is unverifiable (no live snapshot); sending blind", sessionId);
                verify = false;
            }
        }

        // The confirmation floor, captured BEFORE a byte is written: everything ingested from here
        // on sits above it. CARD-0164: observability no longer gates WHETHER we enter the confirm
        // loop — an unobservable baseline runs a wall-clock-floored variant that looks for the
        // FIRST matching UserPrompt, with the screen-only verdict retained only as the deadline
        // fallback (bind-failed sessions still degrade-Delivered rather than hard-failing).
        var fullInline = correction || resumeNote || await RequiresCompleteSpecialistPromptAsync(sessionId, trimmed, ct);
        var baseline = pointerAttempt is not null || fullInline || (verify && _verification.TranscriptConfirmEnabled)
            ? stampedBaseline ?? await CaptureTranscriptBaselineAsync(sessionId, ct)
            : default;
        var confirmTranscript = fullInline || (verify && _verification.TranscriptConfirmEnabled);
        // Captured BEFORE the body write — same shape as BootConfirmClockTolerance (CARD-0056).
        DateTime? unobservableConfirmFrom = null;
        if (confirmTranscript && !baseline.Observable)
        {
            unobservableConfirmFrom = UtcNow() - TimeSpan.FromSeconds(
                Math.Max(0, _verification.UnobservableBaselineConfirmClockToleranceSeconds));
            _logger.LogDebug(
                "Delivery to session {SessionId} has no transcript entries yet (unbound or "
                + "pre-first-turn); confirming via the first matching UserPrompt after {ConfirmFrom:o}, "
                + "with screen-advance as the deadline fallback",
                sessionId, unobservableConfirmFrom);
        }

        // Multi-line bodies MUST travel as one bracketed paste (\e[200~..\e[201~): ConPTY chunks
        // large writes at arbitrary boundaries, and without the markers the TUI's paste heuristic
        // fragments the body at line breaks — live miss 2026-07-29, where a 2.4 KB calendar message
        // reached the agent as only its final fragment. The markers delimit the paste regardless of
        // read chunking; the submitting CR below stays a separate, unbracketed write.
        // CARD-0137 S6: proactive detector. Match measured overlay fragments against the
        // pre-send snapshot. A generic "looks like a modal" match is refused (CARD-0047).
        // At most one Esc per delivery — if this arm fires, S5 must not send another.
        var overlayDismissed = false;
        if (!overlayRecovery && kind is { } guardKind)
        {
            // CARD-0650 D-7: no Esc arm, so a detected overlay is a modal refusal before any byte.
            var guardScreen = verify ? before.RenderedScreen
                : await _runtime.TryGetLiveSnapshotAsync(sessionId, ct) is { } guardSnap ? guardSnap.RenderedScreen : null;
            if (guardScreen is not null && ShowsTerminalOverlay(guardKind, guardScreen))
            {
                _logger.LogWarning(
                    "Refusing a no-Escape delivery to session {SessionId}: a terminal overlay or question popup is showing",
                    sessionId);
                return DeliveryOutcome.Of(DeliveryVerdict.ModalBlocked, "terminal-overlay");
            }
        }
        if (overlayRecovery && verify && kind is { } overlayKind)
        {
            // CARD-0241 S4: the question popup's body is the answer. Do not Esc — DetectFragments
            // for Grok stays /usage-only so S6 cannot dismiss a live question.
            if (GrokQuestionPopup.IsPresent(before.RenderedScreen))
            {
                _logger.LogDebug(
                    "Question popup present on session {SessionId}; withholding Esc so the typed body is the answer",
                    sessionId);
            }
            else
            {
                var overlay = ProviderContractCatalog.For(overlayKind).TerminalOverlay;
                if (overlay.DetectFragments.Count > 0
                    && overlay.DetectFragments.Any(f =>
                        ComposerDeliveryEvidence.FragmentIsVisible(before.RenderedScreen, f)))
                {
                    try
                    {
                        overlayDismissed = await TryDismissOverlayAsync(sessionId, overlayKind, ct);
                    }
                    catch (Exception ex) when (IsPreBodyPhoneHomeUnavailable(ex))
                    {
                        // This proactive Esc precedes the body's first write. Use the same refusal
                        // outcome as an unsent body so immediate callers restore the old attempt or
                        // remove their provisional row. In-flight errors and cancellation still escape.
                        return new DeliveryOutcome(DeliveryVerdict.BackendUnreachable,
                            UnavailabilityCode: PhoneHomeProblemTypes.Unavailable);
                    }
                    if (overlayDismissed && await _runtime.TryGetLiveSnapshotAsync(sessionId, ct) is { } afterDismiss)
                        before = afterDismiss;
                }
            }
        }

        var payload = Antiphon.Agents.Pty.PtyInputEncoding.WrapIfMultiline(trimmed);
        if (firstInputDeadlineAt <= UtcNow()) throw new OptionalBriefExpiredException();
        if (pointerAttempt is not null) PointerMilestone(sessionId, pointerAttempt, "write-start", trimmed.Length);
        try
        {
            await _runtime.SendInputAsync(sessionId, payload, ct, taskLaunch: taskLaunch, correction: correction);
        }
        catch (ProviderDialogInputRefusedException ex)
        {
            return DeliveryOutcome.Of(DeliveryVerdict.ModalBlocked, ex.Reason);
        }
        catch (RunnerSpillWriteException)
        {
            // The runner issued this code inside its spill writer, before SendInputAsync.
            return new DeliveryOutcome(DeliveryVerdict.BackendUnreachable,
                SpillWriteFailedBeforeInput: true);
        }
        // CARD-0693: an unreachable body write is refundable even after an overlay Esc: no body
        // byte has left. Once the body leaves, an unreachable Enter or re-Enter must keep the
        // attempt and its floor so the next flush can recover without typing the body again.
        catch (Exception ex) when (IsHerdrUnreachable(ex))
        {
            return new DeliveryOutcome(DeliveryVerdict.BackendUnreachable,
                UnavailabilityCode: IsPreBodyPhoneHomeUnavailable(ex) ? PhoneHomeProblemTypes.Unavailable : null);
        }
        catch (RemoteSpillUndeliverableException)
        {
            return DeliveryOutcome.Of(DeliveryVerdict.SpillBodyMissing);
        }

        var submitting = false;
        try
        {
            if (pointerAttempt is not null)
            {
                PointerMilestone(sessionId, pointerAttempt, "write-return", trimmed.Length);
                return await SubmitConsumedPointerAsync(sessionId, trimmed, pointerAttempt, ceilings, firstInputDeadlineAt, ct);
            }
            var shown = verify ? await WaitForComposerEvidenceAsync(sessionId, before.RenderedScreen, trimmed, ct) : true;
            // CARD-2821: only Claude's box can be read later to finish the attempt; elsewhere a second typing could follow.
            bool Unread() => shown is null && kind == AgentKind.ClaudeCode;
            if (shown != true)
            {
                // CARD-0137 S5: reactive overlay recovery. One-shot, idle-gated Esc-and-retype.
                // The Esc is gated on working == false AFTER a fresh CatchUpTranscriptAsync pull —
                // a session parked on a tool-permission modal is mid-turn, so working is true and
                // no Esc is sent. Re-typing is legal here: Enter was withheld, so nothing submitted.
                if (overlayRecovery
                    && !overlayDismissed
                    && !Unread()
                    && kind is { } recoverKind
                    && await TryDismissOverlayAsync(sessionId, recoverKind, ct))
                {
                    if (await _runtime.TryGetLiveSnapshotAsync(sessionId, ct) is { } recoveredSnap)
                        before = recoveredSnap;
                    try
                    {
                        await _runtime.SendInputAsync(sessionId, payload, ct, taskLaunch: taskLaunch);
                    }
                    catch (RemoteSpillUndeliverableException)
                    {
                        return DeliveryOutcome.Of(DeliveryVerdict.SpillBodyMissing);
                    }
                    shown = await WaitForComposerEvidenceAsync(
                        sessionId, before.RenderedScreen, trimmed, ct);
                    if (shown == true)
                    {
                        _logger.LogInformation(
                            "Overlay recovery restored composer evidence for session {SessionId} after one Esc",
                            sessionId);
                    }
                }

                if (Unread())
                {
                    _logger.LogWarning(
                        "Submit Enter for session {SessionId} was withheld: the screen could not be read after the body was "
                        + "typed; the body keeps custody and a later pass presses Enter only", sessionId);
                    return new DeliveryOutcome(DeliveryVerdict.NoComposerEvidence,
                        ConditionalInputOutcomes.ObservationUnknown, SubmitWithheld: true);
                }

                if (shown != true)
                {
                    _logger.LogWarning(
                        "Delivery verification failed for session {SessionId}: body ({Length} chars) produced no "
                        + "composer evidence within {Timeout}s — submit Enter withheld",
                        sessionId, trimmed.Length, _verification.EvidenceTimeoutSeconds);
                    return DeliveryOutcome.Of(DeliveryVerdict.NoComposerEvidence);
                }
            }

            var submitBaseline = verify
                ? await SettlePostEvidenceAsync(sessionId, ct)
                : default;

            await Task.Delay(TimeSpan.FromMilliseconds(20), _timeProvider, ct);
            // CARD-0693: the body already left, so an unreachable runner here is not a refund (see
            // the body write above): it propagates and the attempt keeps its floor.
            submitting = true;
            await _runtime.SendInputAsync(sessionId, "\r", ct, taskLaunch: taskLaunch, correction: correction);

            if (confirmTranscript)
            {
                return await WaitForTranscriptConfirmAsync(
                    sessionId, trimmed, baseline, submitBaseline.Sequence, submitBaseline.Screen, kind,
                    ct, ceilings, unobservableConfirmFrom, firstInputDeadlineAt, resumeNote: resumeNote, correction: correction);
            }

            // TranscriptConfirmEnabled off: legacy screen-only path (unchanged).
            if (submitBaseline.Sequence is { } advanceFrom
                && !await WaitForSequenceAdvanceAsync(sessionId, advanceFrom, ct))
            {
                _logger.LogWarning(
                    "Delivery verification failed for session {SessionId}: submit Enter produced no output "
                    + "within {Timeout}s",
                    sessionId, _verification.PostSubmitAdvanceTimeoutSeconds);
                return DeliveryOutcome.Of(DeliveryVerdict.NoSubmitOutput);
            }

            return DeliveryOutcome.Delivered;
        }
        catch (ProviderDialogInputRefusedException ex) when (submitting && (SubmitRefusalKeepsCustody(ex.Reason)
            // CARD-2822: a person's key overtook the Enter. The body stands in the box, in front of their text.
            || ex.Reason == ConditionalInputOutcomes.StaleObservation
                && (_runtime.IsPersonTyping(sessionId) || _runtime.PersonsTextAge(sessionId) < PersonsTextLimit)))
        {
            // CARD-2488: the submitting Enter (or a confirm-loop re-Enter) was refused because the
            // dialog could not be observed (a failed or slow runner read) or a dialog now covers
            // the composer. The refused write sent zero bytes and the typed body is still in the
            // composer, so this is not a missing composer, and a kill would only throw the body
            // away. Callers with rows keep the attempt Sent with no verdict; recovery settles it
            // from the transcript or presses Enter only once the composer reads again.
            _logger.LogWarning(
                "Submit Enter for session {SessionId} was withheld ({Reason}) after the body was typed; "
                + "the body keeps custody and a later pass presses Enter only",
                sessionId, ex.Reason);
            var held = ex.Reason == ConditionalInputOutcomes.StaleObservation;
            return new DeliveryOutcome(DeliveryVerdict.NoComposerEvidence, ex.Reason, SubmitWithheld: !held, HeldByDraft: held);
        }
        catch (ProviderDialogInputRefusedException ex)
        {
            _logger.LogWarning(
                "Submit Enter for session {SessionId} was refused ({Reason}) after the body was typed; "
                + "the next pass reads the composer before any re-type",
                sessionId, ex.Reason);
            // A refused first Enter, and a confirm-loop re-Enter whose sequence has not
            // moved past the pre-Enter baseline, can still leave the body unsubmitted.
            // A StaleObservation re-Enter after that sequence moved stays in the confirm
            // loop and does not reach here. The body has custody even when the refused
            // write wrote zero bytes. Never Esc or retype it; a refund keeps it a typed attempt (CARD-2742).
            return DeliveryOutcome.Of(DeliveryVerdict.NoComposerEvidence);
        }
        catch (Exception ex) when (IsPreBodyPhoneHomeUnavailable(ex))
        {
            // The body already reached the transport. A later unavailable Enter is uncertainty,
            // never the unchanged-state admission refusal used for a body that did not leave.
            throw new PhoneHomeTransportException(PhoneHomeProblemTypes.ConnectionClosedInFlight,
                "The message body was written but submission is uncertain; retained attempt evidence must be reconciled.");
        }
    }

    /// <summary>
    /// CARD-0055's confirm loop, and the only thing that may now produce <c>Delivered</c> on a
    /// transcript-observable Claude session: poll for an eligible transcript row past
    /// <paramref name="baseline"/> whose text carries our FULL body, re-pressing Enter every
    /// <c>ReEnterIntervalSeconds</c> until <c>SubmitAttempts</c> is spent.
    ///
    /// Identity without completeness parks the delivery and stops the loop immediately: the
    /// record is written once, waiting will not grow it, and another Enter would submit
    /// whatever is now in the composer — not repair the splice.
    ///
    /// The retry is Enter-only. On a working turn an empty Enter can force queued input,
    /// so only a correction still visible in Claude's composer permits another Enter.
    ///
    /// Both measured shapes resolve here: a swallowed Enter gets a re-press that submits the body
    /// still held in the composer, and a stale-body submit produces a record whose text FAILS the
    /// match, so the re-press submits ours and the next record matches.
    /// </summary>
    private async Task<DeliveryOutcome> WaitForTranscriptConfirmAsync(
        Guid sessionId, string body, TranscriptBaseline baseline, long? sequenceBeforeSubmit,
        string screenBeforeSubmit, AgentKind? kind, CancellationToken ct,
        PtyDeliveryCeilings? ceilings = null, DateTime? unobservableConfirmFrom = null,
        DateTime? firstInputDeadlineAt = null, PointerAttempt? pointerAttempt = null, bool resumeNote = false, bool correction = false,
        bool onlyIntoText = false)
    {
        var strong = PromptSubmissionMatch.RequiresTextMatch(body);
        var fullInline = correction || resumeNote || await RequiresCompleteSpecialistPromptAsync(sessionId, body, ct);
        var userPromptOnly = fullInline && !(correction && kind == AgentKind.ClaudeCode);
        var compact = !fullInline && IsCompactCommand(kind, body);
        var observable = baseline.Observable;
        var deadline = UtcNow() + TimeSpan.FromSeconds(_verification.TranscriptConfirmTimeoutSeconds);
        if (fullInline && firstInputDeadlineAt is { } inputDeadline && inputDeadline < deadline)
            deadline = inputDeadline;
        var reEnterAfter = TimeSpan.FromSeconds(Math.Max(0, _verification.ReEnterIntervalSeconds));
        var firstEnter = UtcNow();
        var lastEnter = firstEnter;
        var entersSent = 1; // the caller's submitting Enter
        var enterRefused = false;
        var heldByDraft = false;
        string? expectedComposer = null;
        var canRetry = !correction || CanRetryEnter(kind, screenBeforeSubmit, body, correction, out expectedComposer);
        var sawSequenceAdvance = false;
        var sawPositiveSubmit = false;
        var workingLatched = false;
        DateTime? emptiedSince = null;
        var emptiedSettle = TimeSpan.FromMilliseconds(
            Math.Clamp(_verification.PostEvidenceSettleMs, 0, 3_000));
        // The kind's screen evidence (docs/agent-kinds.md "Codex boundary", group F). Grok has no
        // integration member here and judges submit from the composer as it always has.
        var evidence = DeliveryEvidenceFor(kind);
        var judgesFromComposer = kind == AgentKind.Grok || evidence.JudgesSubmitFromComposer;
        // CARD-0164: pull cadence for the unobservable branch — CatchUpTranscriptAsync, never
        // SyncTranscriptAsync (turn-boundary flush re-enters the queue under the caller's lock).
        var pullEvery = TimeSpan.FromMilliseconds(Math.Max(1000, _verification.PollIntervalMs));
        var lastPull = DateTime.MinValue;

        // CARD-2399. "Sequence advanced" is the flag already set by this loop, or a fresh
        // metadata read whose LastSequence is past the pre-Enter baseline. A metadata miss
        // while the flag is still false is not advanced.
        async Task<bool> ConfirmSequenceAdvancedAsync()
        {
            if (sawSequenceAdvance)
                return true;
            if (sequenceBeforeSubmit is not long from)
                return false;
            if (await _runtime.TryGetLiveMetadataAsync(sessionId, ct) is not { } meta
                || meta.LastSequence <= from)
                return false;
            sawSequenceAdvance = true;
            return true;
        }

        while (true)
        {
            if (compact && await HasCompactReceiptAsync(sessionId, baseline, ct))
                return DeliveryOutcome.Confirmed(DeliveryConfirmedBy.Transcript, TranscriptKinds.CompactBoundary);
            var match = compact ? TranscriptConfirm.None : pointerAttempt is not null
                ? await ReadPointerReceiptAsync(sessionId, body, pointerAttempt, ct)
                : observable
                ? await TryFindConfirmingRecordAsync(sessionId, body, baseline.MaxSequence, ct, userPromptOnly, kind)
                : await TryFindUnobservableConfirmingRecordAsync(
                    sessionId, body, unobservableConfirmFrom ?? DateTime.MinValue, ct, userPromptOnly, kind);
            if (match.Identity)
            {
                if (!match.Complete)
                {
                    var difference = DeliveryOutcome.Difference(body, match.Text);
                    _logger.LogWarning(
                        "Delivery to session {SessionId} reached a {TranscriptKind} record past sequence "
                        + "{Baseline} after {Enters} Enter(s) but {Reason} "
                        + "(sent {Sent} normalized chars, recorded {Recorded})",
                        sessionId, match.Kind, observable ? baseline.MaxSequence : 0, entersSent,
                        Describe(difference.Verdict), difference.SentLength, difference.RecordedLength);
                    return difference;
                }

                _logger.LogDebug(
                    "Delivery to session {SessionId} confirmed by a {TranscriptKind} record past sequence "
                    + "{Baseline} after {Enters} Enter(s) ({Strength} match{Unobs})",
                    sessionId, match.Kind, observable ? baseline.MaxSequence : 0, entersSent,
                    strong ? "text" : "weak",
                    observable ? "" : ", unobservable-baseline");
                if (pointerAttempt is not null) PointerMilestone(sessionId, pointerAttempt, "complete-receipt");
                return DeliveryOutcome.Confirmed(DeliveryConfirmedBy.Transcript, match.Kind) with
                {
                    HasCompleteUserPrompt = match.HasCompleteUserPrompt,
                };
            }

            // Kept only as a wedge signal for the log on the observable path; on the unobservable
            // path it ALSO decides the deadline fallback (CARD-0164: screen advance → degraded
            // Delivered, exactly today's claim, made no sooner).
            if (!sawSequenceAdvance
                && sequenceBeforeSubmit is { } from
                && await _runtime.TryGetLiveMetadataAsync(sessionId, ct) is { } meta
                && meta.LastSequence > from)
            {
                sawSequenceAdvance = true;
            }

            if (judgesFromComposer)
            {
                if (await _runtime.TryGetLiveSnapshotAsync(sessionId, ct) is { } snapshot)
                {
                    var screenNow = snapshot.RenderedScreen;
                    if (evidence.IsWorking(screenNow))
                    {
                        workingLatched = true;
                        sawPositiveSubmit = true;
                    }
                    else if (!workingLatched)
                    {
                        // CARD-0299 / CARD-0342: do not latch emptied-composer on a single poll.
                        // A mid-redraw empty/ghost/MCP-spinner frame used to suppress every
                        // re-Enter and take degraded Sent at 30s while the durable last frame
                        // still held the body. Grok has no measured Working indicator; sequence
                        // advance stays diagnostic and cannot make this true.
                        if (SubmitEvidence.IsEmptiedComposer(screenBeforeSubmit, screenNow, body))
                        {
                            emptiedSince ??= UtcNow();
                            sawPositiveSubmit = UtcNow() - emptiedSince.Value >= emptiedSettle;
                        }
                        else
                        {
                            emptiedSince = null;
                            sawPositiveSubmit = false;
                        }
                    }
                }
            }
            else if (!observable && kind == AgentKind.ClaudeCode)
            {
                // CARD-2742 S3: without a transcript, a redraw is a submit only once the box no longer
                // holds the draft. Recomputed every poll (no latch); an unreadable box keeps the advance rule.
                sawPositiveSubmit = sawSequenceAdvance && await ClaudeBoxHoldsDraftAsync(sessionId, ct) != true;
            }
            else if (!sawPositiveSubmit)
            {
                // Claude retains the existing advance-based screen fallback. The baseline is
                // now settled before Enter, so that proof is strictly stronger than a raw redraw.
                sawPositiveSubmit = sawSequenceAdvance;
            }

            if (UtcNow() >= deadline)
            {
                // CARD-2785: the terminal was out of reach, so no missing record or redraw speaks against the
                // prompt. The attempt keeps its row, floor and session; only the screen verdict below stands.
                if (enterRefused && (observable || fullInline || pointerAttempt is not null || !sawPositiveSubmit))
                    throw new InputDeliveryUncertainException(sessionId);
                if (pointerAttempt is not null)
                {
                    // A redraw/Working/empty composer is not a pointer receipt. Preserve
                    // uncertainty unless the same complete idle body still permits the
                    // bounded no-submit recovery; never take the generic screen fallback.
                    var pointer = await ObservePointerAsync(sessionId, body, pointerAttempt, ct);
                    if (pointer.Receipt.Complete)
                        return DeliveryOutcome.Confirmed(DeliveryConfirmedBy.Transcript, pointer.Receipt.Kind);
                    if (pointer.Receipt.Identity)
                        return DeliveryOutcome.Difference(body, pointer.Receipt.Text);
                    return DeliveryOutcome.Of(pointer.CompleteComposer && !sawPositiveSubmit
                        ? DeliveryVerdict.NoSubmitOutput : DeliveryVerdict.NoComposerEvidence);
                }
                // CARD-2849: nobody has looked for a person's text since the last Enter, or at all when this host stood still.
                heldByDraft |= !correction && await ReadPersonsTextAsync(sessionId, kind, body, ct) == PersonsText.Stands;
                if (heldByDraft && (observable || fullInline || compact || !sawPositiveSubmit))
                    return DeliveryOutcome.Of(DeliveryVerdict.NoTranscriptRecord) with { HeldByDraft = true };
                // CARD-2836: a terminal that hangs shows the message in its box as before.
                if (kind != AgentKind.ClaudeCode && (observable || fullInline || !sawPositiveSubmit)
                    && await _runtime.TryGetLiveSnapshotAsync(sessionId, ct) is { RenderedScreen: var lastScreen }
                    && MayBeDialog(kind, screenBeforeSubmit, lastScreen, body))
                    return DeliveryOutcome.Of(DeliveryVerdict.NoTranscriptRecord) with { NoBox = true };
                if (fullInline || compact)
                    return DeliveryOutcome.Of(DeliveryVerdict.NoTranscriptRecord);
                if (!observable)
                {
                    // CARD-0299: the durable last frame is the deadline's ground truth. A
                    // transient empty snapshot must not have certified Sent if the body is
                    // still standing in the composer. Working-indicator stays immediate
                    // positive — do not unlatch it when the body is also still echoed.
                    if (judgesFromComposer
                        && !workingLatched
                        && await _runtime.TryGetLiveSnapshotAsync(sessionId, ct) is { } deadlineSnap
                        && ComposerDeliveryEvidence.HeadFragmentIsVisible(
                            deadlineSnap.RenderedScreen, body))
                    {
                        _logger.LogWarning(
                            "Delivery verification failed for session {SessionId}: submit Enter produced no "
                            + "output within {Timeout}s after {Enters} Enter(s); the body is still visible "
                            + "in the composer (unobservable baseline)",
                            sessionId, _verification.TranscriptConfirmTimeoutSeconds, entersSent);
                        return DeliveryOutcome.Of(DeliveryVerdict.NoSubmitOutput);
                    }

                    // NoTranscriptRecord is deliberately NOT produced here: its post-verdict grace
                    // would re-pull what this loop already pulled, and its meaning presupposes a
                    // bound transcript the session may not have.
                    if (sawPositiveSubmit)
                    {
                        _logger.LogWarning(
                            "Delivery to session {SessionId} confirmed by degraded screen-only verdict "
                            + "after {Timeout}s with no transcript row (bind-failed / pre-first-turn "
                            + "fallback); {Enters} Enter(s) sent",
                            sessionId, _verification.TranscriptConfirmTimeoutSeconds, entersSent);
                        return DeliveryOutcome.Confirmed(DeliveryConfirmedBy.Screen) with { ScreenEnters = entersSent };
                    }

                    _logger.LogWarning(
                        "Delivery verification failed for session {SessionId}: submit Enter produced no "
                        + "output within {Timeout}s after {Enters} Enter(s) and no transcript row "
                        + "arrived (unobservable baseline)",
                        sessionId, _verification.TranscriptConfirmTimeoutSeconds, entersSent);
                    return DeliveryOutcome.Of(DeliveryVerdict.NoSubmitOutput);
                }

                _logger.LogWarning(
                    "Delivery verification failed for session {SessionId}: the body ({Length} chars) never "
                    + "became a UserPrompt record past sequence {Baseline} within {Timeout}s after {Enters} "
                    + "Enter(s); screen output {Advanced} in that window",
                    sessionId, body.Length, baseline.MaxSequence,
                    _verification.TranscriptConfirmTimeoutSeconds, entersSent,
                    sawSequenceAdvance ? "DID advance (the terminal redrew but nothing was submitted)" : "never advanced");
                return DeliveryOutcome.Of(DeliveryVerdict.NoTranscriptRecord);
            }

            // Full-inline Check evidence must survive a dropped live transcript stream on
            // warm sessions too. CatchUp preserves native file order and never re-enters flush.
            if ((pointerAttempt is not null || fullInline || !observable) && UtcNow() - lastPull >= pullEvery)
            {
                await PullDeliveryEvidenceAsync(sessionId, resumeNote, ct);
                lastPull = UtcNow();
            }

            // Re-press when the submit may have been swallowed. On the unobservable path, once
            // sequence has advanced the screen already shows a submit happened — further Enters
            // cannot help transcript confirmation (and would break the measured empty-composer
            // contract only if something else stood in the composer). Ordinary messages keep
            // their observable retry schedule even after a redraw.
            var mayReEnter = canRetry && entersSent < _verification.SubmitAttempts
                && UtcNow() - lastEnter >= reEnterAfter
                && (observable || compact || !sawPositiveSubmit);
            // CARD-2822: an Enter now would submit what a person is typing. A correction and a pointer have their own
            // checks: they get another Enter only while the box holds the whole of them and nothing else.
            // CARD-2849: any other key can have opened a dialog that is not drawn yet. A later pass presses Enter then.
            // Claude's runner refuses an Enter into a dialog itself.
            if (mayReEnter && !correction && pointerAttempt is null
                && (kind != AgentKind.ClaudeCode && _runtime.LastPersonsKeyAt(sessionId) >= firstEnter
                    || await ReadPersonsTextAsync(sessionId, kind, body, ct) == PersonsText.Stands))
            {
                mayReEnter = false;
                heldByDraft = true;
            }
            // The first Enter may have sent a person's text alone. An empty box needs no other one, and a dialog must not get it.
            if (mayReEnter && onlyIntoText && !(await _runtime.TryGetLiveSnapshotAsync(sessionId, ct) is { } box
                && BoxHoldsText(kind, box.RenderedScreen, body)))
                mayReEnter = false;
            if (mayReEnter)
            {
                await using var receiptScope = _scopeFactory.CreateAsyncScope();
                var receiptFence = await ObserveResumeReceiptFenceAsync(
                    receiptScope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>(), sessionId, ct);
                if (!receiptFence.Ready || receiptFence.Confirmed)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(_verification.PollIntervalMs), _timeProvider, ct);
                    continue;
                }
                if (pointerAttempt is not null
                    && !(await ObservePointerAsync(sessionId, body, pointerAttempt, ct)).CompleteComposer)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(_verification.PollIntervalMs), _timeProvider, ct);
                    continue;
                }
                if (pointerAttempt is not null) PointerMilestone(sessionId, pointerAttempt, "re-enter");
                // CARD-0161 B4: withhold re-press Enter while herdr reports blocked (CARD-0141
                // hazard — a keystroke into a permission picker). entersSent not incremented.
                // Shared by the unobservable loop by construction (CARD-0164 decision 11).
                if (ceilings?.Backend == DeliveryBackend.HerdrPane
                    && await _runtime.TryGetLiveMetadataAsync(sessionId, ct) is { } live
                    && (string.Equals(live.AgentStatus, "blocked", StringComparison.OrdinalIgnoreCase)
                        || Herdr.IsPendingUnreachable(live.Pending)))
                {
                    _logger.LogInformation(
                        "Withholding confirm-loop Enter for herdr session {SessionId}: agent_status={Status} pending={Pending}",
                        sessionId, live.AgentStatus, live.Pending);
                }
                // CARD-2836: the message's own turn can have opened a dialog. On the empty box an Enter is Grok's "send now" for
                // a prompt that waits there, and ends the turn (CARD-2825). Claude's write is refused by the runner itself.
                else if (kind == AgentKind.ClaudeCode || await _runtime.TryGetLiveSnapshotAsync(sessionId, ct) is { } shown
                    && StillInBox(kind, screenBeforeSubmit, shown.RenderedScreen, body))
                {
                    _logger.LogInformation(
                        "No transcript record yet for session {SessionId}; trying Enter again (attempt {Attempt} of {Max})",
                        sessionId, entersSent + 1, _verification.SubmitAttempts);
                    // CARD-0693: never the attempt's first write (the caller's Enter went first), so
                    // an unreachable runner propagates rather than refunding the attempt.
                    // CARD-2399: a StaleObservation after the sequence moved wrote zero bytes.
                    // Stay in the loop, do not spend SubmitAttempts on it, and wait out the
                    // re-Enter interval before another press. Every other refusal, including a
                    // stale refusal whose sequence has not moved, still leaves this method.
                    try
                    {
                        await _runtime.SendInputAsync(sessionId, "\r", ct, correction: correction,
                            expectedComposer: expectedComposer);
                        entersSent++;
                        lastEnter = UtcNow();
                        enterRefused = heldByDraft = false;
                    }
                    catch (ServiceUnavailableException ex) when (Herdr.IsUnreachable(ex))
                    {
                        // CARD-2785: a pty session's runner says this only before the first byte, so the first
                        // Enter may still produce the record, and this one is not spent. Herdr can close its
                        // connection after the request was sent: that proves nothing.
                        var session = await receiptScope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>()
                            .FindSessionUntrackedAsync(sessionId, ct);
                        if (session?.SessionBackend != SessionBackend.PtyHost)
                            throw;
                        enterRefused = true;
                        lastEnter = UtcNow();
                    }
                    catch (ProviderDialogInputRefusedException) when (correction)
                    {
                        // Keep polling for the receipt without pressing Enter again.
                        canRetry = false;
                    }
                    catch (ProviderDialogInputRefusedException ex)
                        when (ex.Reason == ConditionalInputOutcomes.StaleObservation)
                    {
                        if (!await ConfirmSequenceAdvancedAsync())
                            throw;
                        lastEnter = UtcNow();
                    }
                }
            }

            await Task.Delay(TimeSpan.FromMilliseconds(_verification.PollIntervalMs), _timeProvider, ct);
        }
    }

    /// <summary>
    /// CARD-0164: unobservable-baseline confirm — any UserPrompt/QueuedUserPrompt whose
    /// <c>Timestamp</c> is at/after <paramref name="confirmFrom"/> may confirm. Sequence floor is
    /// effectively 0; the wall clock is the floor (resume-history / backfill safety). Null
    /// timestamps are never evidence.
    /// </summary>
    private async Task<TranscriptConfirm> TryFindUnobservableConfirmingRecordAsync(
        Guid sessionId, string body, DateTime confirmFrom, CancellationToken ct, bool requireCompleteUserPrompt = false, AgentKind? provider = null)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
        return await TryFindUnobservableConfirmingRecordAsync(store, sessionId, body, confirmFrom, ct, requireCompleteUserPrompt, provider);
    }

    private static async Task<TranscriptConfirm> TryFindUnobservableConfirmingRecordAsync(
        ISessionMessageQueueStore store, Guid sessionId, string body, DateTime confirmFrom, CancellationToken ct, bool requireCompleteUserPrompt = false, AgentKind? provider = null)
    {
        var fullInline = requireCompleteUserPrompt || await RequiresCompleteSpecialistPromptAsync(store, sessionId, body, ct);
        var channelPrompt = await RequiresSubmittedChannelPromptAsync(store, sessionId, body, ct);
        var candidates = await store.ListUnobservableConfirmCandidatesAsync(
            sessionId, confirmFrom, fullInline || channelPrompt, ct);
        return SelectTranscriptConfirm(body, candidates, fullInline, provider);
    }

    /// <summary>
    /// CARD-0164 B4: Mode:Now has no queued message row, so the messageIds-gated
    /// <see cref="GraceConfirmAsync"/> never runs. This is the same pull-and-recheck for a bare
    /// body — <see cref="PostFailureConfirmGraceSeconds"/>, same floors as the confirm loop.
    /// Only turns a failure into success on positive evidence; never the reverse.
    /// </summary>
    private async Task<DeliveryOutcome> TryGraceConfirmModeNowAsync(
        Guid sessionId, string body, AgentKind kind, TranscriptBaseline baseline, DateTime? unobservableConfirmFrom,
        CancellationToken ct)
    {
        var grace = TimeSpan.FromSeconds(Math.Max(0, _verification.PostFailureConfirmGraceSeconds));
        if (!_verification.TranscriptConfirmEnabled || grace <= TimeSpan.Zero)
            return DeliveryOutcome.Of(DeliveryVerdict.NoSubmitOutput);

        var deadline = UtcNow() + grace;
        while (true)
        {
            await _runtime.CatchUpTranscriptAsync(sessionId, ct);
            if (IsCompactCommand(kind, body) && await HasCompactReceiptAsync(sessionId, baseline, ct))
                return DeliveryOutcome.Confirmed(DeliveryConfirmedBy.Transcript, TranscriptKinds.CompactBoundary);
            var match = IsCompactCommand(kind, body) ? TranscriptConfirm.None : baseline.Observable
                ? await TryFindConfirmingRecordAsync(sessionId, body, baseline.MaxSequence, ct, provider: kind)
                : await TryFindUnobservableConfirmingRecordAsync(
                    sessionId, body, unobservableConfirmFrom ?? DateTime.MinValue, ct, provider: kind);
            if (match.Identity)
            {
                if (!match.Complete)
                    return DeliveryOutcome.Difference(body, match.Text);
                return DeliveryOutcome.Confirmed(DeliveryConfirmedBy.Transcript, match.Kind);
            }

            if (UtcNow() >= deadline)
                return DeliveryOutcome.Of(DeliveryVerdict.NoSubmitOutput);

            await Task.Delay(
                TimeSpan.FromMilliseconds(Math.Max(1000, _verification.PollIntervalMs)), _timeProvider, ct);
        }
    }

    /// <summary>
    /// Keep looking for the confirming record for a short window after the verdict, and return the
    /// ids that turned out to have landed.
    ///
    /// <para>This is the SAME evidence <see cref="LateConfirmAttemptedMessagesAsync"/> requires —
    /// a text match against a real stored baseline — just consulted before the kill instead of on
    /// the next flush. It can only ever turn a failure into a success, never the reverse, and the
    /// text-match restriction means a body too short to identify (an auto-continue) is never
    /// grace-confirmed: those take the ordinary failure path exactly as before.</para>
    /// </summary>
    private async Task<(HashSet<Guid> Confirmed, HashSet<Guid> Truncated, HashSet<Guid> ConfirmedChannel)>
        GraceConfirmAsync(Guid sessionId, IReadOnlyList<Guid> messageIds, CancellationToken ct)
    {
        var confirmed = new HashSet<Guid>();
        var truncated = new HashSet<Guid>();
        var confirmedChannel = new HashSet<Guid>();
        var grace = TimeSpan.FromSeconds(Math.Max(0, _verification.PostFailureConfirmGraceSeconds));
        if (grace <= TimeSpan.Zero)
            return (confirmed, truncated, confirmedChannel);
        var resumeNote = await HasResumeReceiptObligationAsync(sessionId, ct);
        if (!_verification.TranscriptConfirmEnabled && !resumeNote)
            return (confirmed, truncated, confirmedChannel);

        var deadline = UtcNow() + grace;
        while (true)
        {
            // PULL the runner's own transcript before every check. This is the whole point: the
            // live event stream is not a reliable clock, and on the measured failure the records
            // sat unstored for 45s and only appeared when the session ended — i.e. the kill was
            // what produced the evidence that the kill was wrong. Waiting longer does not fix that
            // (90s was tried and still lost by 1.2s); asking the runner does.
            await PullDeliveryEvidenceAsync(sessionId, resumeNote, ct);

            await using (var scope = _scopeFactory.CreateAsyncScope())
            {
                var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
                var outstanding = (await store.ListTrackedMessagesAsync(sessionId, messageIds, ct))
                    .Where(m => !confirmed.Contains(m.Id) && !truncated.Contains(m.Id))
                    .ToList();

                foreach (var message in outstanding)
                {
                    var late = await LateConfirmAttemptedMessagesAsync(store, sessionId, [message], ct);
                    if (late.Confirmed > 0)
                        confirmed.Add(message.Id);
                    else if (late.Truncated > 0)
                        truncated.Add(message.Id);
                    confirmedChannel.UnionWith(late.ConfirmedChannelMessageIds);
                }
            }

            if (confirmed.Count + truncated.Count == messageIds.Count)
                return (confirmed, truncated, confirmedChannel);

            if (UtcNow() >= deadline)
            {
                // Said out loud: the next thing that happens may be a kill, and if the record turns
                // up seconds later then the window — not the delivery — is what was wrong.
                _logger.LogWarning(
                    "Post-failure grace of {Grace}s expired for session {SessionId} with {Confirmed} of "
                    + "{Total} message(s) confirmed ({Different} with different text); proceeding to the failure path",
                    grace.TotalSeconds, sessionId, confirmed.Count, messageIds.Count, truncated.Count);
                return (confirmed, truncated, confirmedChannel);
            }

            // Deliberately slower than PollIntervalMs: each iteration fetches a whole transcript
            // over HTTP, and the thing being waited on is a runner round trip, not a DB commit.
            await Task.Delay(
                TimeSpan.FromMilliseconds(Math.Max(1000, _verification.PollIntervalMs)), _timeProvider, ct);
        }
    }

    /// <summary>
    /// CARD-1247: route the reply for a Channel row the post-failure grace just late-confirmed.
    /// Every caller of <see cref="HandleDeliveryFailureAsync"/> holds the per-session queue lock,
    /// and the dispatch can await the outbound broker (direct publication, loss notices), so it is
    /// handed off rather than awaited (Review d0f3fd63 F1): the lock owner's work ends at the grace's
    /// committed Sent row and its immutable source ids. The dispatcher selects those sources'
    /// completed prompt windows, never a newer turn. Its atomic source claim protects publication. A failure
    /// is logged and changes no verdict; the correlation stays open for the next live trigger.
    /// </summary>
    private void DispatchLateConfirmedChannelReplies(Guid sessionId, IReadOnlyCollection<Guid> messageIds)
    {
        var confirmedIds = messageIds.ToArray();
        var dispatch = Task.Run(() => DispatchLateConfirmedChannelRepliesAsync(sessionId, confirmedIds));
        _lateConfirmDispatches.TryAdd(dispatch, 0);
        _ = dispatch.ContinueWith(
            done => _lateConfirmDispatches.TryRemove(done, out _), TaskScheduler.Default);
    }

    private async Task DispatchLateConfirmedChannelRepliesAsync(Guid sessionId, IReadOnlyCollection<Guid> messageIds)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var channelReplies = scope.ServiceProvider.GetService<ChannelReplyDispatcher>();
            if (channelReplies is null)
                return;
            // Not the lock owner's token: that caller may return (and its request end) first.
            var stopping = scope.ServiceProvider.GetService<IHostApplicationLifetime>()?.ApplicationStopping
                ?? CancellationToken.None;
            if (LateConfirmDispatchStartingAsync is { } starting)
                await starting(stopping);
            await channelReplies.OnLateConfirmedAsync(sessionId, messageIds, stopping);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Reply dispatch for a grace late-confirmed Channel row on session {SessionId} failed; "
                + "the delivery verdict stands and the reply stays owed to the next turn-end trigger",
                sessionId);
        }
    }

    /// <summary>Test seam: completes when every grace late-confirm reply dispatch handed off so far has.</summary>
    internal Task LateConfirmDispatchesSettledAsync() => Task.WhenAll(_lateConfirmDispatches.Keys);

    internal Func<CancellationToken, Task>? LateConfirmDispatchStartingAsync { get; set; }

    // A fresh scope per poll: this runs outside any caller's DbContext and must see rows the
    // transcript ingestion path is committing from its own scope, concurrently.
    private async Task<TranscriptConfirm> TryFindConfirmingRecordAsync(
        Guid sessionId, string body, long baselineSequence, CancellationToken ct, bool requireCompleteUserPrompt = false, AgentKind? provider = null)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
        return await TryFindConfirmingRecordAsync(store, sessionId, body, baselineSequence, ct, requireCompleteUserPrompt, provider);
    }

    private static async Task<TranscriptConfirm> TryFindConfirmingRecordAsync(
        ISessionMessageQueueStore store, Guid sessionId, string body, long baselineSequence, CancellationToken ct, bool requireCompleteUserPrompt = false, AgentKind? provider = null)
    {
        var fullInline = requireCompleteUserPrompt || await RequiresCompleteSpecialistPromptAsync(store, sessionId, body, ct);
        var channelPrompt = await RequiresSubmittedChannelPromptAsync(store, sessionId, body, ct);
        // CARD-0241: a completed ask_user_question update is a ToolResult whose
        // text contains the typed option. CARD-0292's QueueEnqueue/Dequeue/Remove
        // stay excluded — opposite policy, do not copy.
        var candidates = await store.ListConfirmCandidatesAsync(
            sessionId, baselineSequence, fullInline || channelPrompt, ct);
        return SelectTranscriptConfirm(body, candidates, fullInline, provider);
    }

    private static TranscriptConfirm SelectTranscriptConfirm(
        string body, List<TranscriptCandidateRow> candidates, bool fullInline, AgentKind? provider)
    {
        // Ordinary candidates include Claude's queued_command. A refinement still needs
        // the entire marked body, and a tool answer can never be its receipt.
        if (!fullInline && body.StartsWith("[antiphon-task:", StringComparison.Ordinal))
            fullInline = IsRefinementBody(body);
        var selected = TranscriptConfirm.None;
        foreach (var candidate in candidates)
        {
            if (fullInline && candidate.Kind == TranscriptKinds.ToolResult) continue;
            // Keep the first complete match for delivery and diagnostics. Only a complete
            // UserPrompt in this same result set can also substantiate the Check log.
            if (selected.Complete && candidate.Kind != TranscriptKinds.UserPrompt)
                continue;

            // Older runners stored the frame. Only Claude prompt records are eligible, never a tool answer.
            var text = provider == AgentKind.ClaudeCode && candidate.Kind is (TranscriptKinds.UserPrompt or TranscriptKinds.QueuedUserPrompt)
                ? ClaudePaste.Unwrap(candidate.Text, body) : candidate.Text;
            var match = TranscriptConfirm.Classify(body, text, candidate.Kind, fullInline);
            if (match.Complete)
            {
                if (!selected.Complete)
                    selected = match;
                if (match.Kind == TranscriptKinds.UserPrompt)
                    return selected with { HasCompleteUserPrompt = true };
            }
            else if (match.Identity && !selected.Identity)
                selected = match;
        }

        return selected;
    }

    /// <summary>Null when the last look at the deadline could not read the screen: that is no evidence either way.</summary>
    private async Task<bool?> WaitForComposerEvidenceAsync(
        Guid sessionId, string screenBefore, string body, CancellationToken ct)
    {
        var deadline = UtcNow() + TimeSpan.FromSeconds(_verification.EvidenceTimeoutSeconds);
        while (true)
        {
            var after = await _runtime.TryGetLiveSnapshotAsync(sessionId, ct);
            if (after is not null && ComposerDeliveryEvidence.IsVisible(screenBefore, after.RenderedScreen, body))
                return true;

            if (UtcNow() >= deadline)
                return after is null ? null : false;

            await Task.Delay(TimeSpan.FromMilliseconds(_verification.PollIntervalMs), _timeProvider, ct);
        }
    }

    private async Task<bool> WaitForSequenceAdvanceAsync(
        Guid sessionId, long baseline, CancellationToken ct, int? timeoutSeconds = null)
    {
        var seconds = timeoutSeconds ?? _verification.PostSubmitAdvanceTimeoutSeconds;
        var deadline = UtcNow() + TimeSpan.FromSeconds(Math.Max(1, seconds));
        while (true)
        {
            if (await _runtime.TryGetLiveMetadataAsync(sessionId, ct) is { } meta && meta.LastSequence > baseline)
                return true;

            if (UtcNow() >= deadline)
                return false;

            await Task.Delay(TimeSpan.FromMilliseconds(_verification.PollIntervalMs), _timeProvider, ct);
        }
    }

    private readonly record struct SubmitBaseline(long? Sequence, string Screen);

    /// <summary>
    /// Lets the composer's final render frames finish before taking the output mark that the
    /// following Enter must beat. The bounded settle is intentionally shared by every verified
    /// provider; Codex is the measured case, but no provider benefits from crediting its body's
    /// own redraw to the submit key.
    /// </summary>
    private async Task<SubmitBaseline> SettlePostEvidenceAsync(Guid sessionId, CancellationToken ct)
    {
        var settleFor = TimeSpan.FromMilliseconds(Math.Clamp(_verification.PostEvidenceSettleMs, 0, 3_000));
        var deadline = UtcNow() + TimeSpan.FromSeconds(3);
        var lastChange = UtcNow();
        long? lastSequence = null;
        var screen = string.Empty;

        while (true)
        {
            if (await _runtime.TryGetLiveSnapshotAsync(sessionId, ct) is { } snapshot)
                screen = snapshot.RenderedScreen;

            if (await _runtime.TryGetLiveMetadataAsync(sessionId, ct) is not { } metadata)
                return new SubmitBaseline(null, screen);

            if (lastSequence != metadata.LastSequence)
            {
                lastSequence = metadata.LastSequence;
                lastChange = UtcNow();
            }

            var now = UtcNow();
            if (now - lastChange >= settleFor || now >= deadline)
                return new SubmitBaseline(lastSequence, screen);

            var remaining = deadline - now;
            var pollFor = TimeSpan.FromMilliseconds(Math.Max(1, _verification.PollIntervalMs));
            await Task.Delay(remaining < pollFor ? remaining : pollFor, _timeProvider, ct);
        }
    }

    /// <summary>
    /// CARD-0312 S1: arm the boot-reply watch off a delivery that reached the transcript. This is
    /// rung 5 being stamped by rung 4 — the first point at which "our bytes became a prompt" is
    /// ground truth, so it is the only honest place to start waiting for an answer.
    ///
    /// <para>The delivery-verified gate lives inside <c>BootReplyWatch.TryArmAsync</c>, not here,
    /// so this path and the sweep cannot disagree about which kinds are watchable at all.</para>
    ///
    /// <para>Never fatal: the arm is a convenience over the sweep, which re-derives an unarmed
    /// watch from the same predicate on its next tick.</para>
    /// </summary>
    private async Task ArmBootReplyWatchAsync(ISessionMessageQueueStore store, Guid sessionId, CancellationToken ct)
    {
        try
        {
            await BootReplyWatch.TryArmAsync(
                store.BootReplies, sessionId, _delegationSettings.BootModelWaitDeadlineMinutes, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(
                ex, "Could not arm the boot-reply watch on session {SessionId}", sessionId);
        }
    }

    private async Task<bool> IsVerifiedDeliverySessionAsync(Guid sessionId, CancellationToken ct)
    {
        // Claude, Grok and Codex all echo the composer's content on the rendered screen (Grok
        // measured 1.0.5, CARD-0080 S1: typed and pasted bodies render, no placeholder collapse at
        // 4.4 KB; Codex measured 0.147.0, CARD-0099 S1: a typed body renders and Enter on an empty
        // composer submits nothing) and all three have a structured transcript for CARD-0055's
        // confirm to poll — Grok's rows come from its ACP updates.jsonl (CARD-0080 S2), Codex's
        // from its rollout JSONL (CARD-0099 S1). OpenCode/Raw sessions deliver blind.
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
        var kind = await store.FindSessionKindOrNullAsync(sessionId, ct);
        return kind is { } k
            && ProviderContractCatalog.For(k).DeliveryVerification.State
                == AgentTuiCapabilityState.Supported;
    }

    /// <summary>
    /// CARD-0024: identity matched but the stored UserPrompt does not contain the full body.
    /// The submit happened — re-typing would double-send, killing would abort a live turn —
    /// so park immediately, report the difference,
    /// and leave the session alone. Deduped on the message id so a later late-confirm of the
    /// same splice does not raise a second row.
    /// </summary>
    private async Task HandleDifferentPromptAsync(
        Guid sessionId,
        IReadOnlyList<Guid>? messageIds,
        DeliveryOutcome difference,
        CancellationToken ct)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
            var agent = await store.FindAgentByPersistentSessionAsync(sessionId.ToString("D"), ct);

            if (messageIds is { Count: > 0 })
            {
                var messages = await store.ListTrackedMessagesAsync(sessionId, messageIds, ct);
                foreach (var message in messages)
                {
                    if (message.Status == QueuedMessageStatus.Sent)
                    {
                        message.Status = QueuedMessageStatus.Pending;
                        message.SentAt = null;
                    }

                    message.DeliveryAttempts = Math.Max(message.DeliveryAttempts, MaxAttempts);
                    message.DeliveryVerdict = difference.Verdict;
                    message.DeliveryVerdictAt = UtcNow();
                }
            }

            var incident = difference.Verdict == DeliveryVerdict.Truncated
                ? AgentIncidentKind.TruncatedTerminalDelivery : AgentIncidentKind.MismatchedTerminalDelivery;
            await SaveAndReportAsync(store, new ReportableDelivery(sessionId, agent?.Id,
                difference.Verdict, messageIds, incident,
                SentLength: difference.SentLength, RecordedLength: difference.RecordedLength), ct);

            if (agent is not null)
                await _eventBus.PublishToAllAsync("AgentChanged", new AgentChangedEventDto(agent.Id), ct);

            await PublishQueueChangedAsync(await GetQueueAsync(sessionId, ct), ct);

            _logger.LogWarning(
                "Delivery to session {SessionId} failed because {Reason} (sent {Sent} normalized chars, "
                + "recorded {Recorded}); agent={AgentName}, parked={Parked}, killed=false",
                sessionId, Describe(difference.Verdict), difference.SentLength, difference.RecordedLength, agent?.Name ?? "<none>",
                messageIds is { Count: > 0 });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Failed to handle a different submitted prompt for session {SessionId}", sessionId);
        }
    }

    /// <summary>
    /// CARD-0137 S3 / L0: a body whose first token is in this kind's
    /// <see cref="LocalCommandContract.Forbidden"/> map. Nothing was typed — retrying is
    /// pointless — so park immediately, raise <see cref="AgentIncidentKind.ForbiddenTerminalBody"/>
    /// at Error (never Critical), and never kill.
    /// </summary>
    private async Task HandleForbiddenBodyAsync(
        Guid sessionId,
        IReadOnlyList<Guid>? messageIds,
        string body,
        string? reason,
        CancellationToken ct)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
            var agent = await store.FindAgentByPersistentSessionAsync(sessionId.ToString("D"), ct);

            if (messageIds is { Count: > 0 })
            {
                var messages = await store.ListTrackedMessagesAsync(sessionId, messageIds, ct);
                foreach (var message in messages)
                {
                    if (message.Status == QueuedMessageStatus.Sent)
                    {
                        message.Status = QueuedMessageStatus.Pending;
                        message.SentAt = null;
                    }

                    message.DeliveryAttempts = Math.Max(message.DeliveryAttempts, MaxAttempts);
                    message.DeliveryVerdict = DeliveryVerdict.ForbiddenBody;
                    message.DeliveryVerdictAt = UtcNow();
                }
            }

            var token = FirstCommandToken(body);
            var detailReason = string.IsNullOrWhiteSpace(reason)
                ? "this body is forbidden for this agent kind"
                : reason;

            await SaveAndReportAsync(store, new ReportableDelivery(sessionId, agent?.Id,
                DeliveryVerdict.ForbiddenBody, messageIds, AgentIncidentKind.ForbiddenTerminalBody,
                ForbiddenToken: token, ForbiddenReason: detailReason), ct);

            if (agent is not null)
                await _eventBus.PublishToAllAsync("AgentChanged", new AgentChangedEventDto(agent.Id), ct);

            await PublishQueueChangedAsync(await GetQueueAsync(sessionId, ct), ct);

            _logger.LogWarning(
                "Delivery to session {SessionId} refused forbidden body '{Token}'; agent={AgentName}, "
                + "parked={Parked}, killed=false, reason={Reason}",
                sessionId, token, agent?.Name ?? "<none>",
                messageIds is { Count: > 0 }, detailReason);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Failed to handle forbidden body for session {SessionId}", sessionId);
        }
    }

    // Verification failed: return the message to the queue (never silently lose it), record an
    // incident against the owning agent (which also raises an alert), and for always-on agents kill
    // the wedged session — the supervisor's ladder restarts it (resuming the SAME session row, so
    // the reverted message redelivers via the stranded-queue watchdog), and the kill guarantees a
    // fresh composer so redelivery cannot double-type.
    //
    // CARD-0055 adds two brakes to that kill. A session that is now WORKING is evidence the submit
    // may have succeeded with the matcher blind — killing it would abort a live turn to settle a
    // bookkeeping doubt, so it is left alone and the next turn-end flush late-confirms the message.
    // The guard covers every verdict, not just NoTranscriptRecord, and costs no wedge recovery: a
    // session that reads working already blocks every QUEUED delivery, so the only deliveries that
    // can reach one are human-initiated (Now-mode / send-now), where killing is plainly wrong.
    // And a message that has hit MaxDeliveryAttempts PARKS: still Pending and visible in the queue
    // UI, but no automatic path types it again, and the incident escalates to Critical when the
    // agent is channel-bound, because a parked channel reply is a human waiting on a dead line.
    //
    // CARD-0103 adds a THIRD brake, narrower than both: a NoComposerEvidence verdict on a session
    // that has never produced a transcript row, inside PreFirstTurnNoEvidenceGraceMinutes of the
    // message being enqueued, refunds the attempt, withholds the kill and reports ONE Warning. That
    // is not a wedged session, it is a Claude TUI that is painted but not yet draining stdin — a
    // state measured at 48-200 seconds under load, i.e. wide enough to swallow the whole 3-attempt
    // budget in ~2.5 minutes and park a brief in a session that was healthy the entire time. The
    // refund only ever applies to that triple condition; "started working and then stalled" keeps
    // CARD-0055's behaviour exactly, because that session HAS a baseline.
    private async Task<DateTime?> CaptureSessionGenerationAsync(Guid sessionId, CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
        var generation = await store.FindSessionStartedAtAsync(sessionId, ct);
        return generation is { } value ? SessionGeneration.Normalize(value) : null;
    }

    internal async Task<(DateTime? Generation, RunnerTaskLaunch? TaskLaunch)> CaptureDeliveryTargetAsync(
        Guid sessionId, Guid? executionTaskId, CancellationToken ct)
    {
        if (executionTaskId is not Guid taskId)
            return (await CaptureSessionGenerationAsync(sessionId, ct), null);

        // The task can retain its session binding after the session row is gone.
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
        var target = await store.FindDeliveryTargetAsync(sessionId, taskId, ct);

        return (target.StartedAt is { } startedAt ? SessionGeneration.Normalize(startedAt) : null,
            target.Attempt is int attempt ? new RunnerTaskLaunch(taskId, attempt) : null);
    }

    private static bool IsAutoCompact(SessionQueuedMessage message) =>
        message.Origin == QueuedMessageOrigin.Supervision
        && message.SourceTaskSupervisionNoticeId == null;

    // Internal for controlled failure-handoff coverage: a missing captured token must never
    // be replaced with the row's current generation here, even though new Enter-only calls capture it.
    // CARD-2746: the handler records incidents and never pages a queued row; the page pass that
    // follows it decides, for every row of the session, whether an automatic retry is still owed.
    internal async Task HandleDeliveryFailureAsync(
        Guid sessionId, IReadOnlyList<Guid>? messageIds, DeliveryVerdict verdict, CancellationToken ct,
        DateTime? capturedGeneration = null, bool enterOnlyRecovery = false, bool pointerConsumed = false,
        bool heldByDraft = false, bool mayHaveArrived = false, long? frozenCounter = null)
    {
        await HandleDeliveryFailureCoreAsync(sessionId, messageIds, verdict, ct, capturedGeneration,
            enterOnlyRecovery, pointerConsumed, heldByDraft, mayHaveArrived, frozenCounter);
        if (messageIds is { Count: > 0 })
            await PageLostDeliveriesAsync(sessionId, ct);
    }

    private async Task HandleDeliveryFailureCoreAsync(
        Guid sessionId, IReadOnlyList<Guid>? messageIds, DeliveryVerdict verdict, CancellationToken ct,
        DateTime? capturedGeneration, bool enterOnlyRecovery, bool pointerConsumed, bool heldByDraft,
        bool mayHaveArrived, long? frozenCounter)
    {
        CompletionDeliveryFailed();
        if (messageIds is { Count: > 0 })
        {
            await using var rulesScope = _scopeFactory.CreateAsyncScope();
            var rules = rulesScope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
            if (await rules.AnyRulesRefreshAmongAsync(messageIds, ct))
                return; // Rules deadlines own failure; never kill an established session here.
        }
        try
        {
            // Last look for the evidence before anything destructive happens. A NoTranscriptRecord
            // verdict says our ingestion had not caught up inside the confirm window, which is NOT
            // the same claim as "the submit failed" — and the difference is a session's life. See
            // DeliveryVerificationSettings.PostFailureConfirmGraceSeconds for the measured miss.
            // A truncated classification during grace is handled (park + incident), not confirmed:
            // it must not fall through as NoTranscriptRecord and kill the session.
            HashSet<Guid> lateConfirmed = [];
            HashSet<Guid> lateTruncated = [];
            HashSet<Guid> lateConfirmedChannel = [];
            if ((verdict == DeliveryVerdict.NoTranscriptRecord
                    || (verdict == DeliveryVerdict.NoSubmitOutput && await HasResumeReceiptObligationAsync(sessionId, ct)))
                && messageIds is { Count: > 0 })
                (lateConfirmed, lateTruncated, lateConfirmedChannel) = await GraceConfirmAsync(sessionId, messageIds, ct);
            // CARD-1247: the grace pull stores the turn with no turn-end routing, so a Channel row it
            // promotes to Sent was invisible to every earlier dispatch. Mirror the CARD-0313
            // re-dispatch on the turn-end path, bound to the confirmed sources rather than the latest turn.
            // Handed off before any return below, and never awaited under the caller's lock.
            if (lateConfirmedChannel.Count > 0)
                DispatchLateConfirmedChannelReplies(sessionId, lateConfirmedChannel);
            if (messageIds is { Count: > 0 }
                && lateConfirmed.Count + lateTruncated.Count == messageIds.Count)
            {
                if (lateTruncated.Count == 0)
                {
                    _logger.LogInformation(
                        "Delivery to session {SessionId} verified late: all {Count} message(s) reached the "
                        + "transcript within the post-failure grace window. No incident, and the session is "
                        + "NOT restarted — it took the message correctly, our ingestion was just behind",
                        sessionId, messageIds.Count);
                }
                else
                {
                    _logger.LogWarning(
                        "Delivery to session {SessionId} parked {Different} message(s) with different text "
                        + "during the post-failure grace window ({Confirmed} confirmed). The session is "
                        + "NOT restarted — the submit happened",
                        sessionId, lateTruncated.Count, lateConfirmed.Count);
                }
                await PublishQueueChangedAsync(await GetQueueAsync(sessionId, ct), ct);
                return;
            }

            if (verdict is DeliveryVerdict.NoTranscriptRecord or DeliveryVerdict.NoSubmitOutput
                && await DeferResumeAbsenceAsync(sessionId, messageIds, verdict, ct))
                return;

            await using var scope = _scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();

            var agent = await store.FindAgentByPersistentSessionAsync(sessionId.ToString("D"), ct);

            // Revert the whole failed batch (null = Now-mode, nothing persisted to revert), minus
            // anything the grace window just proved landed. The attempt metadata deliberately
            // survives the revert — it is the retry brake.
            var parked = 0;
            var canceledSupervision = 0;
            var capReachedCompact = false;
            var allSupervision = false;
            var refunded = 0;
            var preFirstTurn = false;
            var persistBlind = false;
            AgentSessionRuntime.TranscriptPersistFailure? persistFailure = null;
            DateTime? refundOldestCreatedAt = null;
            List<SessionQueuedMessage> messages = [];
            var failureSession = await store.FindSessionUntrackedAsync(sessionId, ct);
            var sessionEnded = DeliveryFailurePage.SessionEnded(failureSession);
            if (messageIds is { Count: > 0 })
            {
                messages = await store.ListTrackedMessagesAsync(sessionId, messageIds, ct);
                messages = messages
                    .Where(m => !lateConfirmed.Contains(m.Id) && !lateTruncated.Contains(m.Id))
                    .ToList();

                // Keep the original Sent attempt and its clock while Claude compacts. Only the command itself still
                // in the box speaks against it: a person may type a draft meanwhile (CARD-2809).
                if (verdict == DeliveryVerdict.NoTranscriptRecord && messages is [var command]
                    && IsCompactCommand(failureSession?.AgentKind, command.Body)
                    && !await ClaudeBoxHoldsAsync(sessionId, command.Body, ct)) return;

                if (failureSession is { } pointerSession)
                {
                    var pointers = messages.Where(m => IsCodexPointer(pointerSession.AgentKind, m)).ToList();
                    if (pointers.Count > 0 && (verdict == DeliveryVerdict.NoComposerEvidence
                        || (verdict == DeliveryVerdict.NoSubmitOutput && (!pointerConsumed
                            || capturedGeneration is not { } accepted
                            || !SessionGeneration.Equal(accepted, pointerSession.StartedAt)
                            || await ReadWorkingAsync(store, sessionId, ct)))))
                    {
                        if (verdict == DeliveryVerdict.NoComposerEvidence)
                            foreach (var pointer in pointers)
                                BootPromptDeliveryHistory.RecordComposerFailure(store.BootHistory, pointer, UtcNow(), refunded: false);
                        await DeferPointersAsync(store, sessionId, pointers, ct);
                        return;
                    }
                }

                if (verdict == DeliveryVerdict.NoSubmitOutput
                    && await TryHandleBootWedgeAsync(sessionId, messages, agent, store, scope, ct, pointerConsumed))
                {
                    await PublishQueueChangedAsync(await GetQueueAsync(sessionId, ct), ct);
                    return;
                }

                var reverting = messages.Where(m => m.Status == QueuedMessageStatus.Sent).ToList();
                // CARD-0561: capture SentAt before the revert nulls it — persistBlind compares
                // the mark against the attempt, not the reverted row.
                var sentAtById = reverting.ToDictionary(m => m.Id, m => m.SentAt);
                var verdictAt = UtcNow();
                foreach (var message in messages)
                {
                    message.DeliveryVerdict = verdict;
                    message.DeliveryVerdictAt = verdictAt;
                }

                foreach (var message in reverting)
                {
                    message.Status = QueuedMessageStatus.Pending;
                    message.SentAt = null;
                }

                // CARD-0103: the attempt is REFUNDED on the same revert, for one shape only. The
                // stamp-before-type crash-safety is untouched — a crash still leaves the attempt
                // charged, because only an OBSERVED verdict can reach here — and the counter stays
                // the honest thing every DeliveryAttempts < MaxAttempts predicate reads.
                //
                // Why it is safe on this verdict and no other: NoComposerEvidence means nothing was
                // submitted, though the body may have rendered; the next pass reads the composer
                // before any re-type (CARD-2742). Why it is right: a session with zero transcript
                // rows at type time has not taken a single turn yet, and a Claude TUI that is painted but not yet draining
                // stdin was measured deaf for 48-200 seconds (2026-08-20) — long enough to spend all
                // three attempts on a session that is perfectly healthy and merely still waking.
                // A session that DID start working and then stalled has a non-null baseline and is
                // deliberately left to CARD-0055's original design.
                // CARD-2822: beside a person's text no attempt is refunded. It says that the message was typed.
                if (verdict == DeliveryVerdict.NoComposerEvidence && !heldByDraft)
                {
                    var grace = TimeSpan.FromMinutes(
                        Math.Max(0, _verification.PreFirstTurnNoEvidenceGraceMinutes));
                    var now = UtcNow();
                    foreach (var message in reverting)
                    {
                        var refund = message.LastDeliveryBaselineSequence is null
                            && message.DeliveryAttempts > 0 && now - message.CreatedAt < grace;
                        BootPromptDeliveryHistory.RecordComposerFailure(store.BootHistory, message, now, refund);
                        if (!refund) continue;

                        message.DeliveryAttempts--;
                        refunded++;
                        refundOldestCreatedAt = refundOldestCreatedAt is { } oldest && oldest < message.CreatedAt
                            ? oldest
                            : message.CreatedAt;
                    }

                    // All-or-nothing for the kill and the incident: a mixed run (one pre-first-turn
                    // row batched with one that is past its grace) is not the shape this covers, and
                    // the destructive default is the safer place to land.
                    preFirstTurn = reverting.Count > 0 && refunded == reverting.Count;
                }

                // CARD-0561: NoTranscriptRecord means "no UserPrompt row", and a UserPrompt row
                // cannot exist when this session's transcript store has been refusing rows. That is
                // a blind matcher, not a dead session: withhold the kill, refund the attempt, and
                // let the stranded sweep retry once persistence recovers. Same refund shape as
                // CARD-0103; same all-or-nothing rule for the kill.
                var clockTolerance = TimeSpan.FromSeconds(30);
                if (verdict == DeliveryVerdict.NoTranscriptRecord
                    && !heldByDraft && !mayHaveArrived
                    && reverting.Count > 0
                    && _runtime.TryGetTranscriptPersistFailure(sessionId, out var failure)
                    && reverting.All(m =>
                        sentAtById.TryGetValue(m.Id, out var sent)
                        && sent is { } sentAt
                        && failure.LastFailedAtUtc >= sentAt - clockTolerance))
                {
                    persistBlind = true;
                    persistFailure = failure;
                    foreach (var message in reverting)
                    {
                        if (message.DeliveryAttempts > 0)
                            message.DeliveryAttempts--;
                        refunded++;
                        refundOldestCreatedAt = refundOldestCreatedAt is { } oldest && oldest < message.CreatedAt
                            ? oldest
                            : message.CreatedAt;
                    }
                }

                allSupervision = messages.Count > 0
                    && messages.All(m => m.Origin == QueuedMessageOrigin.Supervision);
                foreach (var message in messages.Where(m => IsAutoCompact(m) && m.DeliveryAttempts >= MaxAttempts))
                {
                    // Cancel-not-park (CARD-0082): parking exists for human-owed content. An
                    // auto-compact that spent its attempts is dropped; a later sweep re-derives.
                    message.Status = QueuedMessageStatus.Canceled;
                    message.CanceledAt = UtcNow();
                    canceledSupervision++;
                    capReachedCompact = true;
                }

                if (sessionEnded)
                {
                    foreach (var message in messages.Where(IsAutoCompact))
                    {
                        if (message.Status == QueuedMessageStatus.Canceled)
                            continue;
                        message.Status = QueuedMessageStatus.Canceled;
                        message.CanceledAt = UtcNow();
                        canceledSupervision++;
                    }
                }

                parked = messages.Count(m => !IsAutoCompact(m) && m.DeliveryAttempts >= MaxAttempts);
            }

            // CARD-2849: a person can also begin while the grace above waits for the record. Their keys count here and not
            // Claude's box, because a row does not always hold the text that was typed for it.
            heldByDraft |= agent is { AlwaysOn: true } && _runtime.PersonsTextAge(sessionId) is not null
                && await ReadPersonsTextAsync(sessionId, failureSession?.AgentKind,
                    messages.Count > 0 ? ReconstructRunBody(messages) : string.Empty, ct) == PersonsText.Stands;
            var kind = allSupervision && canceledSupervision > 0
                ? AgentIncidentKind.AutoCompactFailed : AgentIncidentKind.DeliveryVerificationFailed;
            var failedRun = new ReportableDelivery(sessionId, agent?.Id, verdict,
                messages.Select(m => m.Id).ToArray(), kind, Parked: parked > 0, CompactAtCap: capReachedCompact,
                RefundedSince: preFirstTurn || persistBlind ? refundOldestCreatedAt : null,
                Blind: persistFailure, EnterOnly: enterOnlyRecovery, AlwaysOn: agent?.AlwaysOn == true,
                HeldByDraftSince: heldByDraft ? messages.Min(m => (DateTime?)(m.LastDeliveryStartedAt ?? m.CreatedAt)) : null,
                MayHaveArrived: mayHaveArrived);
            var auditId = await SaveVerdictAsync(store, failedRun, ct);

            // Asked before the kill decision AND before the incident text is written, so both tell
            // the same story. Never kill over a Supervision compact — the session may be the
            // operator's own live conversation (CARD-0056 re-adoption).
            var busy = failureSession?.AgentKind == AgentKind.Grok && await ShowsBusyGrokAsync(sessionId, ct);
            // CARD-2835: the grace above took its time, so the terminal is asked once more.
            var frozen = frozenCounter is { } counter
                && await _runtime.TryGetLiveMetadataAsync(sessionId, ct) is { Pending: null } live && live.LastSequence == counter;
            var working = await ReadWorkingAsync(store, sessionId, ct) || busy && !frozen;
            // CARD-0103 withholds the always-on kill for the refunded shape too: the fresh composer
            // a kill buys is worthless against a TUI that has not started reading, and killing and
            // relaunching straight back into the same race is CARD-0047's restart loop by another
            // route. The message stays Pending and the 60s stranded sweep retries it.
            // CARD-2488: ModalBlocked withheld input before a byte was typed (an open dialog or an
            // unreadable snapshot); a kill cannot clear either, so it never kills.
            // CARD-2822: with an Enter held back for a person's text, the missing record accuses nobody.
            var kill = agent is { AlwaysOn: true } && !working && !allSupervision && !preFirstTurn && !persistBlind && (!heldByDraft || frozen)
                && verdict is not (DeliveryVerdict.ForbiddenBody
                    or DeliveryVerdict.LocalCommandNotAccepted
                    or DeliveryVerdict.BackendUnreachable
                    or DeliveryVerdict.ModalBlocked);

            await TryReportAsync(auditId, failedRun with { Frozen = frozen }, ct, working: working, restart: kill);

            if (agent is not null)
            {
                await _eventBus.PublishToAllAsync("AgentChanged", new AgentChangedEventDto(agent.Id), ct);
                if (kill)
                {
                    if (capturedGeneration is not { } generation)
                    {
                        _logger.LogWarning(
                            "Delivery to session {SessionId} failed verification but the attempt retained no generation; declining the recovery kill.",
                            sessionId);
                        if (agent is not null)
                        {
                            var supervisor = scope.ServiceProvider.GetRequiredService<AgentSupervisorService>();
                            await supervisor.RecordIncidentAsync(
                                agent.Id, sessionId, AgentIncidentKind.DeliveryVerificationFailed,
                                AlertSeverity.Warning,
                                "Destructive recovery was declined: this delivery attempt retained no accepted generation.",
                                raiseAlert: messages.Count == 0, ct: ct);
                            await store.SaveAsync(ct);
                        }
                    }
                    else
                    {
                        var sessions = scope.ServiceProvider.GetRequiredService<AgentSessionService>();
                        await sessions.KillGenerationAsync(
                            sessionId, generation, SessionTerminationSource.SystemRequest, ct);
                    }
                }
            }

            _logger.LogWarning(
                "Delivery to session {SessionId} failed verification ({Verdict}); agent={AgentName}, "
                + "alwaysOn={AlwaysOn}, working={Working}, killed={Killed}, parked={Parked}, "
                + "canceledSupervision={CanceledSupervision}, refundedAttempts={Refunded}",
                sessionId, verdict, agent?.Name ?? "<none>", agent?.AlwaysOn ?? false, working, kill,
                parked, canceledSupervision, refunded);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Failed to handle delivery verification failure for session {SessionId}", sessionId);
        }
    }

    /// <summary>
    /// CARD-0299 S2: a cold delegate's first delivery returned NoSubmitOutput. Cancel the
    /// queue row (CARD-0117: Pending on a dead session is a stranded retry), kill, and relaunch
    /// once. Returns true when the conjunction matched and this method owned the failure.
    /// Mode:Now has no row and never reaches here.
    ///
    /// <para><b>CARD-0312 S4 generalised the KIND, and nothing else.</b> The trigger was
    /// <c>AgentKind.Codex</c> because that is where the shape was measured (3 of 55 sessions,
    /// 5.5%), but "the composer holds the brief and Enter produced no output" is not a Codex fact
    /// — it is a fact about a TUI, and Grok's swallowed Enter produces the identical row. The gate
    /// is now "the kind's delivery is transcript-verified", i.e. exactly the kinds whose
    /// <c>NoSubmitOutput</c> verdict means anything. Everything downstream — the cancel, the
    /// incident, the kill, <c>RelaunchWedgedAsync</c>, <c>FailWedgedAtLimitAsync</c>, the limit and
    /// the durable counter — is untouched, and Codex's outcome is byte-identical (the MCP-boot
    /// clause stays Codex-only because <c>CodexMcpBoot</c> is a Codex screen fact).</para>
    ///
    /// <para><b>This is not the boot-REPLY watch.</b> That one (CARD-0312/CARD-0353) fires when
    /// the brief DID become a prompt and the model never answered; this one fires when the brief
    /// never became a prompt at all. Mutually exclusive by construction, and deliberately so —
    /// the third overlapping mechanism is what CARD-0312's plan forbids.</para>
    /// </summary>
    private async Task<bool> TryHandleBootWedgeAsync(
        Guid sessionId,
        List<SessionQueuedMessage> messages,
        Agent? agent,
        ISessionMessageQueueStore store,
        IServiceScope scope,
        CancellationToken ct, bool pointerConsumed = false)
    {
        if (messages.Count == 0
            || messages.Any(m => m.Origin != QueuedMessageOrigin.Delegation
                || m.DeliveryAttempts != 1
                || m.LastDeliveryBaselineSequence is not null))
            return false;

        var session = await store.FindSessionTrackedAsync(sessionId, ct);
        if (session is not { Status: SessionStatus.Running })
            return false;
        var scopedPointer = messages.Any(m => IsCodexPointer(session.AgentKind, m));
        if (scopedPointer && (!pointerConsumed || messages.Any(m => DeliveryGenerationChanged(m,
                SessionGeneration.Normalize(session.StartedAt))))) return false;
        if (ProviderContractCatalog.For(session.AgentKind).DeliveryVerification.State
            != AgentTuiCapabilityState.Supported)
        {
            return false;
        }

        var task = await store.FindLatestDispatchedTaskAsync(sessionId, ct);
        if (task is null)
            return false;

        var dispatcher = scope.ServiceProvider.GetService<AgentTaskDispatcher>();
        if (dispatcher is null)
            return false;

        ReportableDelivery failure;
        Guid? auditId;
        var pending = scope.ServiceProvider.GetService<BootWedgeRelaunchState>();
        pending?.Mark(task.Id);
        // CARD-2463 Review f6f28f14 D-1: the skip-set entry is cleared however this ends. One
        // left behind by a throw makes FailDeadSessionTasksAsync skip the task until a restart.
        try
        {
            // Only the wedged process can supply the hint. Keep the classification for replay,
            // then finish recovery before an incident write can stall or be interrupted.
            var snapshot = await _runtime.TryGetLiveSnapshotAsync(sessionId, ct);
            failure = new ReportableDelivery(sessionId, agent?.Id, DeliveryVerdict.NoSubmitOutput,
                messages.Select(m => m.Id).ToArray(), AgentIncidentKind.BootWedged, ConsumedPointer: scopedPointer,
                BootHint: snapshot is null ? null : DeliveryEvidenceFor(session.AgentKind).BootWedgeHint(snapshot.RenderedScreen));
            var now = UtcNow();
            foreach (var message in messages)
            {
                message.Status = QueuedMessageStatus.Canceled;
                message.CanceledAt = now;
            }
            auditId = await SaveVerdictAsync(store, failure, ct);

            var sessions = scope.ServiceProvider.GetRequiredService<AgentSessionService>();
            try
            {
                await sessions.KillAsync(sessionId, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Could not kill boot-wedged session {SessionId}", sessionId);
            }

            var limit = Math.Max(0, _delegationSettings.BootWedgeRelaunchLimit);
            if (task.BootWedgeRelaunchCount >= limit)
                await dispatcher.FailWedgedAtLimitAsync(task.Id, sessionId, ct);
            else
                await dispatcher.RelaunchWedgedAsync(task.Id, sessionId, ct);
        }
        finally
        {
            pending?.Forget(task.Id);
        }

        await TryReportAsync(auditId, failure, ct);
        return true;
    }

    /// <summary>
    /// CARD-0281: Channel and Scheduled rows stay Pending behind a terminal provider-capacity
    /// recovery (WallModelPaused / WallParked / NeedsHuman / UnknownExhausted / WallUnparsed)
    /// newer than the last UserPrompt. Supervision and Ui still deliver — an operator's
    /// typed /login or a human resume is what un-sticks it.
    /// </summary>
    private async Task<List<SessionQueuedMessage>> ApplyCapacityHoldAsync(
        ISessionMessageQueueStore store, Guid sessionId, List<SessionQueuedMessage> pending, CancellationToken ct)
    {
        var held = pending
            .Where(m => m.Origin is QueuedMessageOrigin.Channel or QueuedMessageOrigin.Scheduled)
            .ToList();
        if (held.Count == 0)
            return pending;

        if (!await store.HasTerminalCapacityHoldAsync(sessionId, ct))
            return pending;

        if (_capacityRecovery is { IsEnabled: true })
        {
            var wait = await store.FindOpenCapacityWaitAsync(sessionId, ct);
            if (wait is not null)
            {
                var grant = await store.FindProviderStateAsync(wait.ExecutionKind, ct);
                if (grant is { GrantedWaitId: { } grantedId, GrantedActionKey: { } grantedKey }
                    && grantedId == wait.Id
                    && grantedKey == wait.ActionKey)
                {
                    var chosen = held
                        .Where(m => m.CapacityRecoveryActionKey == grantedKey
                            || m.CapacityRecoveryActionKey == null)
                        .OrderBy(m => m.CreatedAt)
                        .ThenBy(m => m.Sequence)
                        .FirstOrDefault();
                    if (chosen is not null && chosen.CapacityRecoveryActionKey is null)
                    {
                        chosen.CapacityRecoveryActionKey = grantedKey;
                        chosen.CapacityWaitId = wait.Id;
                        chosen.CapacityWaitVersion = wait.Version;
                        wait.SelectedMessageId = chosen.Id;
                        await store.SaveAsync(ct);
                    }
                }
            }
        }

        var selectedKeys = held
            .Where(m => !string.IsNullOrEmpty(m.CapacityRecoveryActionKey))
            .Select(m => m.CapacityRecoveryActionKey!)
            .Distinct()
            .ToList();
        var selected = new List<SessionQueuedMessage>();
        if (selectedKeys.Count > 0)
        {
            var waits = await store.ListActiveWaitsByActionKeysAsync(selectedKeys, ct);
            var granted = waits.Select(w => w.ActionKey).ToHashSet(StringComparer.Ordinal);
            selected = held
                .Where(m => m.CapacityRecoveryActionKey is { } key && granted.Contains(key))
                .OrderBy(m => m.Sequence)
                .ToList();
        }

        var stamped = false;
        foreach (var message in held)
        {
            if (selected.Any(s => s.Id == message.Id))
                continue;
            if (string.IsNullOrEmpty(message.NoteHeader))
            {
                message.NoteHeader = "Held";
                stamped = true;
            }
        }

        if (stamped)
        {
            await store.SaveAsync(ct);
            _logger.LogWarning(
                "Holding {Count} Channel/Scheduled queue row(s) on session {SessionId}: "
                + "terminal provider-capacity recovery is in effect",
                held.Count - selected.Count, sessionId);
        }

        var others = pending
            .Where(m => m.Origin is not (QueuedMessageOrigin.Channel or QueuedMessageOrigin.Scheduled))
            .ToList();
        if (selected.Count == 0)
            return others;
        others.AddRange(selected);
        return others;
    }

    // Internal so the agent list/detail can surface the SAME working signal on agent cards —
    // "Working" on a card must mean mid-turn right now, not merely "session started".
    private Task<bool> ReadWorkingAsync(ISessionMessageQueueStore store, Guid sessionId, CancellationToken ct) =>
        _states is { Enabled: true } ? _states.IsWorkingAsync(sessionId, ct) : store.IsWorkingAsync(sessionId, ct, FallbackCaller("SessionMessageQueueService.cs", "ReadWorkingAsync"));

    /// <summary>
    /// CARD-1403 S0: the static working read's call site as a tag-safe <c>file.member</c> suffix, so
    /// the diagnostics counter attributes the cache-bypassing reads (D-5) without a SQL text.
    /// </summary>
    internal static string FallbackCaller(string file, string member)
    {
        var name = file[(file.LastIndexOfAny(['/', '\\']) + 1)..];
        if (name.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) name = name[..^3];
        var source = DbCommandMetrics.TagSegment(name);
        var caller = DbCommandMetrics.TagSegment(member);
        return source[..Math.Min(source.Length, 20)] + "." + caller[..Math.Min(caller.Length, 20)];
    }

    /// <param name="maxAttempts">
    /// The parking threshold, passed in rather than read here so the flag is decided by the SAME
    /// setting the attention projection reads (CARD-0035 slice 4). Parking is not a status: a parked
    /// message is Pending like any other, and a queue that could not say so showed CARD-0055's
    /// parked messages as ordinary pending ones — visible, and silently never going anywhere.
    /// </param>
    private Task<SessionQueueDto> BuildQueueDtoAsync(
        ISessionMessageQueueStore store, Guid sessionId, int maxAttempts, CancellationToken ct) =>
        BuildQueueDtoAsync(store, sessionId, maxAttempts, 0, PendingNotePageDefault, null, ct);

    private async Task<SessionQueueDto> BuildQueueDtoAsync(
        ISessionMessageQueueStore store, Guid sessionId, int maxAttempts, long since, int limit,
        string? knownWithhold, CancellationToken ct, bool look = false)
    {
        since = Math.Max(0, since);
        limit = Math.Clamp(limit <= 0 ? PendingNotePageDefault : limit, 1, PendingNotePageMax);
        var candidates = await store.ListQueueCandidatesAsync(sessionId, since, limit + 1, maxAttempts, ct);
        // Match pending-note paging: always return the first row so a large body cannot
        // prevent progress, then bound both row count and subsequent UTF-8 body bytes.
        var messages = new List<QueuedMessageDto>();
        var bytes = 0;
        foreach (var message in candidates)
        {
            var size = System.Text.Encoding.UTF8.GetByteCount(message.Body);
            if (messages.Count == limit || messages.Count > 0 && (long)bytes + size > PendingNotePageMaxBytes)
                break;
            messages.Add(message);
            bytes += size;
        }
        messages = await WithParkedTextAsync(store, messages, look, ct);
        var working = await ReadWorkingAsync(store, sessionId, ct);
        var reason = knownWithhold ?? (await ReadDialogWithholdAsync(store, sessionId, includeOverflow: true, ct))?.Text;
        var modalBlocked = reason is not null;

        var dtos = modalBlocked
            ? messages.Select(m => m with { ModalBlocked = true, WithholdReason = reason }).ToList()
            : messages;
        return new SessionQueueDto(
            sessionId,
            dtos,
            working,
            ModalBlocked: modalBlocked,
            ModalBlockedReason: reason,
            Since: since,
            NextSince: messages.Count == 0 ? since : messages[^1].Sequence,
            Truncated: candidates.Count > messages.Count);
    }

    internal async Task<bool> IsModalBlockedAsync(Guid sessionId, CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
        return await IsModalBlockedLockedAsync(store, sessionId, ct);
    }

    internal async Task<bool> IsModalBlockedLockedAsync(ISessionMessageQueueStore store, Guid sessionId, CancellationToken ct) =>
        await ModalBlockReasonAsync(store, sessionId, ct) is not null;

    private async Task<string?> ModalBlockReasonAsync(ISessionMessageQueueStore store, Guid sessionId, CancellationToken ct) =>
        (await ReadDialogWithholdAsync(store, sessionId, includeOverflow: false, ct))?.Text;

    private async Task<string?> ModalBlockReasonAsync(Guid sessionId, CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        return await ModalBlockReasonAsync(
            scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>(), sessionId, ct);
    }

    private async Task<AgentSession> RequireSessionAsync(Guid sessionId, CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
        return await store.FindSessionUntrackedAsync(sessionId, ct)
            ?? throw new NotFoundException(nameof(AgentSession), sessionId);
    }

    private async Task RequireImmediateAdmissionAsync(AgentSession session, CancellationToken ct)
    {
        if (!await _runtime.IsLiveOrUnknownAsync(session, ct))
            throw new ConflictException($"Agent session '{session.Id}' is not live; cannot send now.");
        // An active remote Starting row still gets the transport refusal before terminal readiness.
        await _runtime.EnsureInputTransportAvailableAsync(session, ct);
        if (session.Status != SessionStatus.Running)
            throw new ConflictException($"Agent session '{session.Id}' is still starting; its terminal is not ready for input yet.");
    }

    private async Task<AgentKind?> TryGetSessionKindAsync(Guid sessionId, CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
        return await store.FindSessionKindOrNullAsync(sessionId, ct);
    }

    /// <summary>
    /// First whitespace-delimited token of <paramref name="body"/>, used to match
    /// <see cref="LocalCommandContract.Forbidden"/> and <see cref="LocalCommandContract.Commands"/>.
    /// <c>/usage --json</c> matches <c>/usage</c>; <c>/compact Focus the summary…</c> matches
    /// <c>/compact</c>.
    /// </summary>
    private static string FirstCommandToken(string body)
    {
        var trimmed = body.AsSpan().Trim();
        if (trimmed.IsEmpty)
            return "";
        var end = 0;
        while (end < trimmed.Length && !char.IsWhiteSpace(trimmed[end]))
            end++;
        return trimmed[..end].ToString();
    }

    /// <summary>
    /// Per-kind body rule (CARD-0137 / CARD-0057). Exposed so a schedule can refuse a Grok-forbidden
    /// body at create rather than at 09:00.
    /// </summary>
    public static bool TryGetForbiddenReason(AgentKind kind, string body, out string reason)
    {
        reason = "";
        var token = FirstCommandToken(body);
        if (token.Length == 0)
            return false;
        return ProviderContractCatalog.For(kind).LocalCommands.Forbidden.TryGetValue(token, out reason!);
    }

    /// <summary>
    /// CARD-0137: send the kind's measured dismiss key at most once, only when a fresh transcript
    /// pull says the session is idle. Returns false (and types nothing) when the contract is not
    /// Supported, recovery is disabled, or the session is working — the permission-dialog guard.
    /// </summary>
    private async Task<bool> TryDismissOverlayAsync(Guid sessionId, AgentKind kind, CancellationToken ct)
    {
        var overlay = ProviderContractCatalog.For(kind).TerminalOverlay;
        if (!_verification.OverlayRecoveryEnabled
            || overlay.State != AgentTuiCapabilityState.Supported
            || string.IsNullOrEmpty(overlay.DismissKey))
        {
            return false;
        }

        await using var receiptScope = _scopeFactory.CreateAsyncScope();
        var receiptFence = await ObserveResumeReceiptFenceAsync(
            receiptScope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>(), sessionId, ct);
        if (!receiptFence.Ready || receiptFence.Confirmed) return false;
        if (receiptFence.Note is null)
            await _runtime.CatchUpTranscriptAsync(sessionId, ct);
        var snapshot = await _runtime.TryGetLiveSnapshotAsync(sessionId, ct);
        if (snapshot is not null && GrokQuestionPopup.IsPresent(snapshot.RenderedScreen))
        {
            _logger.LogInformation(
                "Overlay dismiss withheld for session {SessionId}: Grok question popup is present (answer, do not Esc)",
                sessionId);
            return false;
        }
        // CARD-2825: an Esc cancelled a turn in Grok 1.0.5.
        if (kind == AgentKind.Grok && GrokComposerScreen.IsBusy(snapshot?.RenderedScreen))
            return false;

        await using (var scope = _scopeFactory.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
            if (await ReadWorkingAsync(store, sessionId, ct))
            {
                _logger.LogInformation(
                    "Overlay dismiss withheld for session {SessionId}: session is working after transcript pull",
                    sessionId);
                return false;
            }
        }

        // Only a matching RC menu gets the special dismissal intent. Clear-composer
        // recovery uses ordinary guarded input, which rechecks any intervening dialog.
        if (kind == AgentKind.ClaudeCode && overlay.DismissKey == "\u001b"
            && snapshot is not null && ClaudeRemoteControlMenu.AllowsDismiss(snapshot.RenderedScreen))
            await _runtime.DismissRemoteControlAsync(sessionId, ct);
        else
            await _runtime.SendInputAsync(sessionId, overlay.DismissKey, ct, trackManualTurn: false);
        var settle = TimeSpan.FromMilliseconds(Math.Max(0, _verification.OverlaySettleMs));
        if (settle > TimeSpan.Zero)
            await Task.Delay(settle, _timeProvider, ct);
        return true;
    }

    private static bool TryGetLocalCommandFact(AgentKind kind, string body, out LocalCommandFact fact)
    {
        fact = null!;
        var token = FirstCommandToken(body);
        if (token.Length == 0)
            return false;
        return ProviderContractCatalog.For(kind).LocalCommands.Commands.TryGetValue(token, out fact!);
    }

    private async Task PublishQueueChangedAsync(SessionQueueDto dto, CancellationToken ct)
    {
        EndParkedAnswer(dto.SessionId);
        try
        {
            await _eventBus.PublishToGroupAsync(
                AgentSessionGroups.Session(dto.SessionId), "SessionQueueChanged", dto, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to publish queue change for session {SessionId}", dto.SessionId);
        }
    }

    private async Task PublishFinishedAsync(Guid sessionId, CancellationToken ct)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
            var session = await store.FindFinishedLabelAsync(sessionId, ct);

            Guid? cardId = session?.CardId;
            Guid? boardId = session?.BoardId;
            var label = session?.Identifier;
            Guid? agentId = null;
            if (label is null)
            {
                var agent = await store.FindAgentByPersistentSessionAsync(sessionId.ToString("D"), ct);
                label = agent?.Name ?? "Agent";
                agentId = agent?.Id;
            }

            var payload = new { sessionId, cardId, boardId, agentId, label };
            _logger.LogInformation(
                "Broadcasting SessionFinished for session {SessionId} ({Label})", sessionId, label);
            // Broadcast to all clients only — connections joined to the session group are part of
            // Clients.All, so an additional group-scoped publish would deliver the event twice to
            // anyone with that session's terminal open (duplicate toasts). Handlers that care about
            // a specific session filter by payload.sessionId.
            await _eventBus.PublishToAllAsync("SessionFinished", payload, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to publish finished signal for session {SessionId}", sessionId);
        }
    }

    /// <summary>
    /// CARD-0143: type a local TUI command (e.g. Codex <c>/status</c>) into a live idle session
    /// without going through prompt delivery. Holds the per-session lock throughout so a poll
    /// cannot race a real message. Deliberately does NOT transcript-confirm, re-press Enter,
    /// call <c>HandleDeliveryFailureAsync</c>, or create a <c>SessionQueuedMessage</c> row —
    /// a local command writes no <c>UserPrompt</c>, so the normal path would time out and kill
    /// every always-on agent twice an hour.
    /// </summary>
    public async Task<LocalCommandPollResult> TryPollLocalCommandAsync(
        Guid sessionId, LocalCommandPoll poll, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(poll);
        if (string.IsNullOrWhiteSpace(poll.Command))
            throw new ArgumentException("Local-command poll requires a command body.", nameof(poll));

        var sem = GetLock(sessionId);
        await sem.WaitAsync(ct);
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();

            if (!await CanWriteResumeInputAsync(store, sessionId, ct))
                return new LocalCommandPollResult.Skipped("receipt readiness pending");
            if (!(await _runtime.ListSweepCandidatesAsync(includeUnknownRemote: false, ct)).IsConfirmedLive(sessionId))
                return new LocalCommandPollResult.Skipped("liveness unconfirmed");
            if (!await IsAcceptingInputAsync(sessionId, ct))
                return new LocalCommandPollResult.Skipped("not Running");
            if (await ReadWorkingAsync(store, sessionId, ct))
                return new LocalCommandPollResult.Skipped("working");
            if (await store.AnyPendingAsync(sessionId, ct))
            {
                return new LocalCommandPollResult.Skipped("pending messages");
            }
            // CARD-0650 D-7: an unconfirmed watchdog body may stand in the composer; no Esc, command or Enter on top.
            if (await ExpectationBodyBlocksCurrentGenerationAsync(store, sessionId, ct))
                return new LocalCommandPollResult.Skipped("unconfirmed expectation prompt");

            var forbidden = ProviderContractCatalog.For(poll.Kind).LocalCommands.Forbidden;
            foreach (var (body, reason) in forbidden)
            {
                if (string.Equals(body, poll.Command, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        $"Forbidden local-command poll body '{poll.Command}' for {poll.Kind}: {reason}");
                }
            }

            var settle = TimeSpan.FromMilliseconds(Math.Max(0, poll.OverlaySettleMs));
            if (poll.OpensOverlay)
            {
                await _runtime.SendInputAsync(sessionId, "\u001b", ct, trackManualTurn: false);
                if (settle > TimeSpan.Zero)
                    await Task.Delay(settle, _timeProvider, ct);
            }

            var typed = await TypeLocalCommandAsync(sessionId, poll.Command, ct, poll.PanelTimeoutSeconds);
            if (typed == LocalCommandTypeResult.NotAccepted)
                return new LocalCommandPollResult.NotAccepted();
            if (typed != LocalCommandTypeResult.Sent)
            {
                if (poll.OpensOverlay)
                    await _runtime.SendInputAsync(sessionId, "\u001b", ct, trackManualTurn: false);
                return new LocalCommandPollResult.PanelNotRendered();
            }

            foreach (var key in poll.Navigation)
            {
                if (string.IsNullOrEmpty(key))
                    continue;
                await _runtime.SendInputAsync(sessionId, key, ct, trackManualTurn: false);
                if (settle > TimeSpan.Zero)
                    await Task.Delay(settle, _timeProvider, ct);
            }

            var snapshot = await _runtime.GetBufferSnapshotAsync(sessionId, ct);

            if (poll.OpensOverlay)
                await _runtime.SendInputAsync(sessionId, "\u001b", ct, trackManualTurn: false);

            return new LocalCommandPollResult.Sent(snapshot.Buffer);
        }
        finally
        {
            sem.Release();
        }
    }

    /// <summary>
    /// Type a local TUI command and prove the composer took it. No transcript confirm (a local
    /// command may write no UserPrompt row), ONE Enter (CARD-0141: a re-press lands on a picker's
    /// highlighted option), no incidents, no kill. Callers own Esc-before/after, Navigation,
    /// buffer capture, and everything else.
    /// </summary>
    private async Task<LocalCommandTypeResult> TypeLocalCommandAsync(
        Guid sessionId, string command, CancellationToken ct, int? sequenceTimeoutSeconds = null)
    {
        if (!await CanWriteResumeInputAsync(sessionId, ct) || await IsModalBlockedAsync(sessionId, ct))
            return LocalCommandTypeResult.NotAccepted;

        if (await _runtime.TryGetLiveSnapshotAsync(sessionId, ct) is not { } before)
            return LocalCommandTypeResult.NotAccepted;

        await _runtime.SendInputAsync(sessionId, command, ct, trackManualTurn: false);

        if (await WaitForComposerEvidenceAsync(sessionId, before.RenderedScreen, command, ct) != true)
            return LocalCommandTypeResult.NotAccepted;

        long sequenceBefore = 0;
        if (await _runtime.TryGetLiveMetadataAsync(sessionId, ct) is { } metaBefore)
            sequenceBefore = metaBefore.LastSequence;

        await Task.Delay(TimeSpan.FromMilliseconds(20), _timeProvider, ct);
        await _runtime.SendInputAsync(sessionId, "\r", ct, trackManualTurn: false);

        if (!await WaitForSequenceAdvanceAsync(sessionId, sequenceBefore, ct, sequenceTimeoutSeconds))
            return LocalCommandTypeResult.NotAdvanced;

        return LocalCommandTypeResult.Sent;
    }

    /// <summary>
    /// Deliver the pending head while the caller already holds <see cref="GetLock"/>.
    /// <see cref="OnTurnEndAsync"/> takes that same lock and would deadlock here.
    /// </summary>
    internal async Task FlushPendingUnderHeldLockAsync(Guid sessionId, CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>();
        await DeliverNextLockedAsync(store, sessionId, ct);
    }

    internal SemaphoreSlim GetLock(Guid sessionId) =>
        _locks.GetOrAdd(sessionId, _ => new SemaphoreSlim(1, 1));

    private DateTime UtcNow() => _timeProvider.GetUtcNow().UtcDateTime;
}
