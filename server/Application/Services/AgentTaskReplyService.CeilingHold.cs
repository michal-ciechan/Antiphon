using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;

namespace Antiphon.Server.Application.Services;

// Constructed by the API only after OperatorCredential.Require; never bound from a request.
internal sealed record CeilingOperatorAuthorization(string Actor);

public sealed partial class AgentTaskReplyService
{
    internal async Task<T> WithSessionSettlementAsync<T>(Guid sessionId, Func<Task<T>> action, CancellationToken ct,
        string entry = "ceiling")
    {
        // CARD-2720: record the holder so "settlement already in flight" names this ceiling decision.
        var gate = await EnterSettleAsync(sessionId, entry, ct);
        try { return await action(); }
        finally { ExitSettle(sessionId, gate); }
    }

    internal async Task<AgentTaskSummaryDto> AnswerCeilingAsync(Guid taskId, ReplyToAgentTaskRequest request,
        CeilingOperatorAuthorization? authority, CancellationToken ct)
    {
        if (request.CeilingAction is not { } action || !Enum.IsDefined(action)
            || request.EpisodeId is null || request.EpisodeId == Guid.Empty
            || request.Message is not null || request.Round is not null || request.Origin is not null
            || request.InterruptCurrentTurn || request.RequestId is not null || request.CeilingReason?.Length > 1000)
            throw new ValidationException("ceilingAction", "A ceiling decision requires an exclusive typed action and episode id.");
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IAgentTaskCeilingDecisionStore>();
        var queue = scope.ServiceProvider.GetRequiredService<SessionMessageQueueService>();
        var task = await store.TrackedTaskAsync(taskId, ct)
            ?? throw new NotFoundException(nameof(AgentTask), taskId);
        if (task.AgentSessionId is not { } sessionId)
            throw StaleCeilingEpisode();
        return await WithSessionSettlementAsync(sessionId, async () =>
        {
            var recipient = queue.GetLock(sessionId);
            await recipient.WaitAsync(ct);
            try
            {
                await store.ReloadAsync(task, ct);
                if (!CeilingHoldFacts.Active(task) || task.CeilingHoldEpisodeId != request.EpisodeId
                    || task.AgentSessionId != sessionId || task.CeilingHoldSessionStartedAt is not { } generation
                    || !await store.RunningGenerationExistsAsync(sessionId, generation, ct))
                    throw StaleCeilingEpisode();
                var now = UtcNow();
                var previous = task.NextCeilingMinutes;
                var paused = await TaskDeadlinePolicy.PauseAsync(store.Deadlines, task, now, ct);
                var next = CeilingHoldFacts.Rearm(task, action, request.ExtendMinutes, request.OperatorExtend,
                    authority is not null, request.CeilingReason, now, paused);
                task.NextCeilingMinutes = next;
                task.CeilingAcknowledgedAt = now;
                task.CeilingOperatorExtended = request.OperatorExtend;
                task.ConcurrencyToken = Guid.NewGuid();
                store.AddTaskEvent(NewEvent(task.Id, AgentTaskEventType.Warning,
                    "ceiling-decision " + JsonSerializer.Serialize(new { episode = request.EpisodeId,
                        task.Attempt, sessionId, generation, task.DispatchedAt, action = action.ToString(),
                        oldBound = previous, newBound = next, operatorExtend = request.OperatorExtend,
                        actor = authority?.Actor ?? "caller", reason = request.CeilingReason,
                        initialMinutes = task.ResolvedCeilingMinutes, initialSource = task.ResolvedCeilingSource }), now));
                if (!await store.TrySaveFencedAsync(task.Id, task.Attempt, sessionId, generation, ct)) throw StaleCeilingEpisode();
                // No queue input, workspace admission, report watermark or attempt is changed.
                await PublishAsync(task, ct);
                queue.SupervisionChanged(task.Id);
                var family = await store.FamilyAsync(task, ct);
                return await scope.ServiceProvider.GetRequiredService<AgentTaskService>().GetSummaryAsync(task, family);
            }
            finally { recipient.Release(); }
        }, ct, "ceiling-answer");
    }

    private static ConflictException StaleCeilingEpisode() =>
        new("The ceiling episode is no longer current. Reload the task before deciding.", "ceiling_episode_stale");
}
