using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

public sealed partial class AgentTaskDispatcher
{
    private enum MissingBriefResult { Declined, InFlight, Unclear, Relaunched, Failed, Released, CaughtUp, Held }

    // A fresh dispatch writes the same instant to DispatchedAt and StartedAt. Reuse and
    // resume cannot establish that identity. A launch owner still doing readiness wins.
    private async Task<MissingBriefResult> RecoverMissingBriefAsync(
        AgentTask task, Agent agent, Guid sessionId, DateTime generation, CancellationToken ct)
    {
        var terminal = task.Status is AgentTaskStatus.Failed or AgentTaskStatus.Canceled;
        if (agent.AlwaysOn || agent.Status != (terminal ? AgentStatus.Idle : AgentStatus.Running)
            || agent.PersistentSessionId != sessionId.ToString("D")
            || task.RepliedAt is not null || task.ReleasedSeatAnswerId is not null || _runtime is null)
            return MissingBriefResult.Declined;

        var gate = _queue.GetLock(sessionId);
        await gate.WaitAsync(ct);
        try
        {
            var session = await _store.FindSessionUntrackedSingleAsync(sessionId, ct);
            if (session is not { Status: SessionStatus.Running, EndedAt: null, StandingAgentId: null }
                || session.StartedAt != generation || session.SessionBackend == SessionBackend.Herdr
                || session.AgentKind != task.AgentKind || session.AgentKind != agent.Kind
                || session.DefinitionName == GitHubReviewWorker.Definition
                || session.RunnerId != RunnerRequestIntent.CanonicalRunnerId(task.RunnerId)
                || session.RunnerId is not null && (session.RunnerStoreId is null
                    || _runners?.GetLiveStoreId(session.RunnerId) != session.RunnerStoreId)
                || !terminal && await _store.Tasks.SessionHasOtherOpenTaskAsync(sessionId, task.Id, ct))
                return MissingBriefResult.Declined;

            var rows = await _store.Tasks.DispatchMessagesAsync(sessionId, null, ct);
            if (rows is [var brief] && (brief.Status == QueuedMessageStatus.Sent || brief.DeliveryAttempts >= _maxDeliveryAttempts))
                return MissingBriefResult.Declined;
            if (rows.Count > 1 || rows.Count == 1 && (!DispatchBriefEvidence.Pristine(rows[0])
                || rows[0].Origin != QueuedMessageOrigin.Delegation || rows[0].ExecutionTaskId != task.Id
                || rows[0].CreatedAt < generation || rows[0].RulesCoveredByMessageId is not null))
                return MissingBriefResult.Unclear;

            var listing = await ReadDispatchRecoveryListingAsync(sessionId, session.RunnerId, generation, null, ct);
            if (listing == DispatchRecoveryListing.InFlight)
                return MissingBriefResult.InFlight;
            var canPull = session.AgentKind != AgentKind.Grok
                && listing is DispatchRecoveryListing.Eligible or DispatchRecoveryListing.AwaitingInput;
            // A stored prompt already rules out the unused-seat stop. The ghost sweep
            // can use a successful pull even when the provider reports no reader progress.
            var used = canPull && task.Status == AgentTaskStatus.Failed
                && await _store.Tasks.HasDispatchPromptAsync(sessionId, null, ct);
            if (!canPull || !await _runtime.CatchUpForCeilingAsync(sessionId, generation, ct,
                    allowUnbound: listing == DispatchRecoveryListing.AwaitingInput,
                    allowHistoryWithoutReadiness: used))
            {
                if (!terminal) _admission?.SetTried(sessionId, task.Id, generation, false);
                return terminal && canPull ? MissingBriefResult.Held : MissingBriefResult.Unclear;
            }
            // The handoff is a prerequisite for replacing a live dispatch. After settlement
            // there is no replacement, and the queue's durable attempt evidence survives restart.
            if (!terminal && _admission?.HasTried(sessionId, task.Id, generation) != true
                || used || await _store.Tasks.HasDispatchPromptAsync(sessionId, null, ct)
                || await _store.IsWorkingAsync(sessionId, ct))
                return terminal ? MissingBriefResult.CaughtUp : MissingBriefResult.Declined;

            if (terminal && (await _store.GhostSeatHasOpenWorkAsync(agent.Id, sessionId, ct)
                || await _store.Tasks.HasPoolReservationAsync(agent.Id, ct)
                || await _store.SingleAgentUntrackedAsync(agent.Id, ct) is not { Status: AgentStatus.Idle } owner
                || !PoolDelegateRelease.CanRelease(owner) || owner.PersistentSessionId != agent.PersistentSessionId))
                return MissingBriefResult.Held;

            var current = await _store.ReadAdmissionRevisionAsync(task.Id, task.ConcurrencyToken, task.Status, ct);
            if (current is null || current.Attempt != task.Attempt || current.AgentSessionId != sessionId
                || current.DispatchedAt != generation || current.AgentId != agent.Id
                || _runtime.HasPendingTerminalInput(sessionId))
                return terminal ? MissingBriefResult.Held : MissingBriefResult.Declined;
            if (!_launchQueue.TryRegister(sessionId, generation))
                return MissingBriefResult.InFlight;

            if (!terminal) _bootWedgePending?.Mark(task.Id);
            try
            {
                if (!await _sessions.KillGenerationAsync(sessionId, generation, SessionTerminationSource.SystemRequest, ct))
                    return terminal ? MissingBriefResult.Held : MissingBriefResult.Unclear;
                if (terminal)
                    return MissingBriefResult.Released;

                _admission?.RecordDelivered(sessionId, task.Id, generation);
                if (task.BootWedgeRelaunchCount == 0)
                {
                    await RelaunchWedgedAsync(task.Id, sessionId, ct, "missing brief");
                    return MissingBriefResult.Relaunched;
                }

                await FailAndNotifyAsync(task, "Dispatch brief not delivered within five minutes after one relaunch. "
                    + "No input attempt or user prompt was recorded.", "missing dispatch brief", ct);
                return MissingBriefResult.Failed;
            }
            finally
            {
                if (!terminal) _bootWedgePending?.Forget(task.Id);
                _launchQueue.Unregister(sessionId);
            }
        }
        finally { gate.Release(); }
    }
}
