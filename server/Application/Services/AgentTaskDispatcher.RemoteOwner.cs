using System.Diagnostics.CodeAnalysis;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-2792. A session is judged by the runner that owns it. The dispatch tick is serial, so all the remote runners
/// of one pass are asked together under one short limit, and one that lets the limit pass is then left alone for a while.
/// </summary>
public sealed partial class AgentTaskDispatcher
{
    private static readonly TimeSpan OwnerAnswerLimit = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan SlowOwnerRest = TimeSpan.FromMinutes(1);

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

    /// <summary>The row records an end that the runner or an operator established, so nobody is asked.</summary>
    private bool EndIsProven(DeadSessionSnapshotRow? row) =>
        row is not null
        && (row.ExitCode is not null || row.ExitSignal is not null
            || row.FailureReason?.EndsWith(SessionEndProof.Runner, StringComparison.Ordinal) == true
            || row.RunnerId is not null
                && row.FailureReason?.StartsWith(RunnerRetireService.RetiredByOperator(row.RunnerId), StringComparison.Ordinal) == true
            // A disconnected runner is retired on silence alone, which says nothing about its processes.
            || _runners?.DrainState(row.RunnerId) is { RetiredAt: { } retired, RetireReason: not RunnerRetireService.IdleDisconnected }
                && retired.UtcDateTime >= row.StartedAt);

    /// <summary>
    /// The task stays open. A runner that is only away has its own rule (<see cref="RunnerAlarmCoordinator"/>): the
    /// attention feed names it, the caller gets a note, and its return settles the task here. That rule skips a runner
    /// that is retired or no longer configured, and waiting for one is useless, so its caller is told here, once.
    /// </summary>
    private async Task HoldForSilentOwnerAsync(AgentTask task, string runnerId, CancellationToken ct)
    {
        var shortId = DelegationReportFormatter.Short(task.Id);
        _logger.LogInformation(
            "Task {ShortId} is not failed: runner {RunnerId} does not say whether session {SessionId} still runs",
            shortId, runnerId, task.AgentSessionId);
        var retired = _runners?.DrainState(runnerId)?.RetiredAt is not null;
        if (_runners is null || !retired && _runners.KnownRunnerIds.Contains(runnerId)
            || task.ReplyTo != AgentTaskReplyTo.Session || task.ParentSessionId is not Guid parent
            || _deadSessions?.TellCallerOnce(task.AgentSessionId!.Value) != true)
            return;

        var header = $"[task {shortId} waits for runner {runnerId}]";
        try
        {
            await _queue.EnqueueAsync(parent, header + "\n"
                + $"Task {shortId} (\"{task.Title}\") cannot finish: runner '{runnerId}' "
                + (retired ? "is retired" : "is no longer configured")
                + $", so nobody can confirm whether the process of session {task.AgentSessionId:D} still runs. "
                + "The task was not failed, because the delegate may still be working there. It stays open until the runner is back. "
                + "If the runner does not come back, make sure on that host that the process is gone, then cancel the task "
                + $"(POST /api/agent-tasks/{task.Id:D}/cancel).",
                MessageSendMode.WhenIdle, ct, QueuedMessageOrigin.System, noteHeader: header);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not tell session {SessionId} that task {ShortId} waits for runner {RunnerId}",
                parent, shortId, runnerId);
        }
    }

    /// <summary>CARD-1161: monotonic time since the first pass that saw the task dead. A negative age withholds.</summary>
    private bool InDeadSessionGrace(Guid taskId, TimeSpan grace) =>
        _timeProvider.GetElapsedTime(_deadSessions!.Observe(taskId, _timeProvider.GetTimestamp())) < grace;
}
