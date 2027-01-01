using System.Diagnostics.CodeAnalysis;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-2792. A session is judged by the runner that owns it. The dispatch tick is serial, so all the remote runners
/// of one pass are asked together under one short limit, and one that lets the limit pass is then left alone for a while.
/// </summary>
public sealed partial class AgentTaskDispatcher
{
    private static readonly TimeSpan OwnerAnswerLimit = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan SlowOwnerRest = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan SilenceBeforeNote = TimeSpan.FromMinutes(10);

    /// <summary>
    /// The runner and the state are both needed and neither degrades: without the runner there is no evidence gate, and
    /// without the state the grace would restart on every tick (the dispatcher is scoped).
    /// </summary>
    [MemberNotNullWhen(true, nameof(_runnerClient), nameof(_deadSessions))]
    private bool DeadSessionSweepArmed =>
        _runnerClient is not null && _deadSessions is not null && _settings.DeadSessionFailGraceMinutes > 0;

    /// <summary>What each runner lists. Null means it is silent or unknown, which proves nothing about its processes.</summary>
    private async Task<Dictionary<string, IReadOnlyList<SessionRunnerSessionDto>?>> AskOwnersAsync(
        IEnumerable<string> runnerIds, CancellationToken ct)
    {
        var ids = runnerIds.Distinct(StringComparer.Ordinal).ToArray();
        if (ids.Length == 0)
            return [];
        using var limit = new CancellationTokenSource(OwnerAnswerLimit, _timeProvider);
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        var answers = await Task.WhenAll(ids.Select(async id =>
        {
            if (_deadSessions?.SlowSince(id) is { } slow && _timeProvider.GetElapsedTime(slow) < SlowOwnerRest)
                return null;
            var sessions = await EarlierSessionGuard.AskAsync(_runners, id, bounded.Token, ct);
            if (sessions is null && limit.IsCancellationRequested)
                _deadSessions?.MarkSlow(id, _timeProvider.GetTimestamp());
            return sessions;
        }));
        return ids.Zip(answers).ToDictionary(pair => pair.First, pair => pair.Second, StringComparer.Ordinal);
    }

    private async Task<IReadOnlyList<SessionRunnerSessionDto>?> AskOwnerAsync(string runnerId, CancellationToken ct) =>
        (await AskOwnersAsync([runnerId], ct))[runnerId];

    private static bool RunnerConfirmedEnd(DeadSessionSnapshotRow row) =>
        row.ExitCode is not null || row.ExitSignal is not null
        || row.FailureReason?.EndsWith(SessionEndProof.Runner, StringComparison.Ordinal) == true;

    /// <summary>The row records an end that the runner or an operator established, so nobody is asked.</summary>
    private bool EndIsProven(DeadSessionSnapshotRow? row) =>
        row is not null
        && (RunnerConfirmedEnd(row)
            || row.RunnerId is not null
                && row.FailureReason?.StartsWith(RunnerRetireService.RetiredByOperator(row.RunnerId), StringComparison.Ordinal) == true
            // A disconnected runner is retired on silence alone, which says nothing about its processes.
            || _runners?.DrainState(row.RunnerId) is { RetiredAt: { } retired, RetireReason: not RunnerRetireService.IdleDisconnected }
                && retired.UtcDateTime >= row.StartedAt);

    /// <summary>CARD-2796: the runner lists exactly this process, and as ended. Another generation says nothing about it.</summary>
    private static bool ReportsExit(IReadOnlyList<SessionRunnerSessionDto>? answer, DeadSessionSnapshotRow row) =>
        answer?.Any(s => s.SessionId == row.Id && !EarlierSessionGuard.Lives(s)
            && s.AcceptedStartedAt is { } generation && SessionGeneration.Equal(generation, row.StartedAt)) == true;

    private async Task<AgentSessionRuntime.LastRecords> PullLastRecordsAsync(Guid sessionId, CancellationToken ct)
    {
        using var limit = new CancellationTokenSource(OwnerAnswerLimit, _timeProvider);
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        try
        {
            if (_runtime is not null && CatchUpOverride is null)
                return await _runtime.CatchUpLastRecordsAsync(sessionId, bounded.Token);
            await CatchUpTranscriptAsync(sessionId, bounded.Token);
            return AgentSessionRuntime.LastRecords.Read;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "The last records of session {SessionId} did not arrive", sessionId);
            return AgentSessionRuntime.LastRecords.Unread;
        }
    }

    /// <summary>
    /// The task stays open and its grace starts again. The caller is told once: at once when waiting cannot help (the
    /// process still runs, or the runner is retired, disabled or not configured), otherwise after a fixed silence. That
    /// does not lean on <see cref="RunnerAlarmCoordinator"/>, which knows neither a slow runner nor short outages.
    /// </summary>
    private async Task HoldForOwnerAsync(
        AgentTask task, string runnerId, bool living, CancellationToken ct, bool endReported = false, DateTime? generation = null)
    {
        if (_deadSessions is null)
            return;
        var shortId = DelegationReportFormatter.Short(task.Id);
        var sessionId = task.AgentSessionId!.Value;
        var began = _deadSessions.Hold(task.Id, sessionId, runnerId, living, _timeProvider.GetTimestamp(), out var hold,
            records: endReported, generation);
        // A silent launch comes here on every tick.
        _logger.Log(began ? LogLevel.Information : LogLevel.Debug,
            "Task {ShortId} is not failed: {Why} (session {SessionId})", shortId, hold.Why, sessionId);

        // A local launch has already waited its delivery grace. Do not start a second wait
        // or tell the caller the session ended as we would for missing final records.
        var desktop = runnerId == PhoneHomeProtocol.LocalRunnerId;
        var silentLaunch = desktop && !endReported && !living;
        var lost = living || desktop ? null
            : _runners?.DrainState(runnerId)?.RetiredAt is not null ? "is retired"
            : _runners?.KnownRunnerIds.Contains(runnerId) != true ? "is no longer configured"
            : _phoneHome?.IsRunnerBound(runnerId) == false ? "is disabled in the configuration" : null;
        if (!silentLaunch && !living && lost is null && _timeProvider.GetElapsedTime(hold.Since) < SilenceBeforeNote
            || task.ReplyTo != AgentTaskReplyTo.Session || task.ParentSessionId is not Guid parent
            || _deadSessions.CallerTold(sessionId, living, generation, endReported))
            return;

        var cancel = $"cancel the task (POST /api/agent-tasks/{task.Id:D}/cancel)";
        var header = SystemNoteMarks.RunnerWaitHeader(shortId, desktop ? "the desktop runner" : $"runner {runnerId}");
        try
        {
            await _queue.EnqueueAsync(parent, header + "\n" + (living
                ? $"Task {shortId} (\"{task.Title}\"): session {sessionId:D} is recorded as ended, but {hold.Why}. "
                    + "The task was not failed, because the delegate may still be working there. Its report still settles the task. "
                    + $"If you do not want to wait for it, {cancel}; that also stops the process."
                : silentLaunch ? $"Task {shortId} (\"{task.Title}\") is still starting because {hold.Why}. "
                    + $"Session {sessionId:D} may be running. The task stays open until the runner answers. "
                    + $"Only after confirming that the process is gone, {cancel}."
                : desktop ? $"Task {shortId} (\"{task.Title}\") cannot finish: the process of session {sessionId:D} on the desktop has "
                    + "ended, but the local runner cannot read its last records. "
                    + "The task was not failed, because its report may be among them. It stays open until they are read. "
                    + $"If you do not want to wait for them, look at the work in {task.WorktreePath ?? task.WorkingDirectory}, then {cancel}. "
                    + $"If the work is not done, POST /api/agent-tasks/{task.Id:D}/retry runs it again after that."
                : endReported ? $"Task {shortId} (\"{task.Title}\") cannot finish: runner '{runnerId}' reports that the process of "
                    + $"session {sessionId:D} has ended, but it does not deliver its last records. "
                    + "The task was not failed, because its report may be among them. It stays open until they are read. "
                    + $"If you do not want to wait for them, {cancel}."
                : $"Task {shortId} (\"{task.Title}\") cannot finish: runner '{runnerId}' {lost ?? "has not answered for a while"}, "
                    + $"so nobody can confirm whether the process of session {sessionId:D} still runs. "
                    + "The task was not failed, because the delegate may still be working there. It stays open until the runner answers. "
                    + $"If the runner does not come back, make sure on that host that the process is gone, then {cancel}."),
                MessageSendMode.WhenIdle, ct, QueuedMessageOrigin.System, noteHeader: header,
                // The queue asks the caller's own runner only after it stored the note, and that question can fail.
                onCreated: _ => _deadSessions.MarkCallerTold(sessionId, living, generation, endReported));
        }
        catch (NotFoundException ex) when (ex.EntityName == nameof(AgentSession))
        {
            _logger.LogDebug(ex, "Task {ShortId} has no caller session left to tell", shortId);
            _deadSessions.MarkCallerTold(sessionId, living, generation, endReported);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || RunnerDeadline.Expired(ex, ct))
        {
            _logger.LogWarning(ex, "Could not {What} session {SessionId} the note that task {ShortId} waits for runner {RunnerId}",
                _deadSessions.CallerTold(sessionId, living, generation, endReported) ? "deliver yet to" : "store for", parent, shortId, runnerId);
        }
    }

    /// <summary>CARD-1161: monotonic time since the first pass that saw the task dead. A negative age withholds.</summary>
    private bool InDeadSessionGrace(Guid taskId, DateTime? generation, TimeSpan grace) =>
        _timeProvider.GetElapsedTime(_deadSessions!.Observe(taskId, generation, _timeProvider.GetTimestamp())) < grace;
}
