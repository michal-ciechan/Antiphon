using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Services;

public sealed partial class AgentTaskDispatcher
{
    // CARD-2925. The sweep has the runner's final records and proof of exit. Claim this
    // dispatch under the same lock as settlement so a cancel or another sweep wins once.
    private async Task<bool> CanReplaceGrokStartAsync(
        AgentTask task, Guid agentId, DeadSessionSnapshotRow start, CancellationToken ct)
    {
        if (!await _store.Replies.TryLockSettlementAsync(task, ct)) return false;
        var session = await _store.LockSessionForUpdateUntrackedAsync(start.Id, ct);
        if (session is not { Status: SessionStatus.Failed, AgentKind: AgentKind.Grok, StandingAgentId: null,
                SessionBackend: SessionBackend.PtyHost, InteractiveLaunchCompletedAt: null, LaunchResumedAt: null }
            || session.StartedAt != start.StartedAt || session.TerminationSource != start.TerminationSource
            || session.LaunchBlock != start.LaunchBlock || session.RunnerId != RunnerRequestIntent.CanonicalRunnerId(task.RunnerId)
            || session.RunnerId is not null && (session.RunnerStoreId is null
                || _runners?.GetLiveStoreId(session.RunnerId) != session.RunnerStoreId)
            || await _store.LockAgentForUpdateAsync(agentId, ct) is not
                { IsPoolDelegate: true, AlwaysOn: false, Kind: AgentKind.Grok, Status: AgentStatus.Failed } agent
            || agent.PersistentSessionId != start.Id.ToString("D")
            || _runtime is null || _runtime.HasPendingTerminalInput(start.Id)
            || await _store.Tasks.SessionHasOtherOpenTaskAsync(start.Id, task.Id, ct))
            return false;

        // Receipt capture queues the rules read BEFORE readiness. Its presence is normal,
        // but even a single attempted write (including an uncertain one) forbids a retry.
        var rows = await _store.Tasks.DispatchMessagesAsync(start.Id, null, ct);
        return rows.Count == 0 || rows is [var row] && DispatchBriefEvidence.Pristine(row)
            && row.RulesCoveredByMessageId is null
            && (row.Origin == QueuedMessageOrigin.System && session.GrokRulesGeneration is Guid rules
                && row.RulesRefreshKey == $"launch:{rules:N}"
                || row.Origin == QueuedMessageOrigin.Delegation && row.ExecutionTaskId == task.Id);
    }

    private enum MissingBriefResult { Declined, InFlight, Unclear, Relaunched, Failed, Released }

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
            if (session.AgentKind == AgentKind.Grok
                || listing is not (DispatchRecoveryListing.Eligible or DispatchRecoveryListing.AwaitingInput)
                || !await _runtime.CatchUpForCeilingAsync(sessionId, generation, ct,
                    allowUnbound: listing == DispatchRecoveryListing.AwaitingInput))
            {
                if (!terminal) _admission?.SetTried(sessionId, task.Id, generation, false);
                return MissingBriefResult.Unclear;
            }
            // The handoff is a prerequisite for replacing a live dispatch. After settlement
            // there is no replacement, and the queue's durable attempt evidence survives restart.
            if (!terminal && _admission?.HasTried(sessionId, task.Id, generation) != true
                || await _store.Tasks.HasDispatchPromptAsync(sessionId, null, ct)
                || await _store.IsWorkingAsync(sessionId, ct))
                return MissingBriefResult.Declined;

            if (terminal && (await _store.GhostSeatHasOpenWorkAsync(agent.Id, sessionId, ct)
                || await _store.Tasks.HasPoolReservationAsync(agent.Id, ct)
                || await _store.SingleAgentUntrackedAsync(agent.Id, ct) is not { Status: AgentStatus.Idle } owner
                || !PoolDelegateRelease.CanRelease(owner) || owner.PersistentSessionId != agent.PersistentSessionId))
                return MissingBriefResult.Declined;

            var current = await _store.ReadAdmissionRevisionAsync(task.Id, task.ConcurrencyToken, task.Status, ct);
            if (current is null || current.Attempt != task.Attempt || current.AgentSessionId != sessionId
                || current.DispatchedAt != generation || current.AgentId != agent.Id
                || _runtime.HasPendingTerminalInput(sessionId))
                return MissingBriefResult.Declined;
            if (!_launchQueue.TryRegister(sessionId, generation))
                return MissingBriefResult.InFlight;

            if (!terminal) _bootWedgePending?.Mark(task.Id);
            try
            {
                try
                {
                    if (!await _sessions.KillGenerationAsync(sessionId, generation, SessionTerminationSource.SystemRequest, ct))
                        return MissingBriefResult.Unclear;
                }
                catch (Exception ex) when (RunnerDeadline.Expired(ex, ct))
                {
                    _logger.LogWarning("Runner {RunnerId} did not confirm the stop of session {SessionId}, deferring brief recovery",
                        session.RunnerId ?? PhoneHomeProtocol.LocalRunnerId, sessionId);
                    return MissingBriefResult.Unclear;
                }
                if (terminal)
                    return MissingBriefResult.Released;

                _admission?.RecordDelivered(sessionId, task.Id, generation);
                if (task.BootWedgeRelaunchCount == 0)
                {
                    await RelaunchWedgedAsync(task.Id, sessionId, ct, "missing brief");
                    return MissingBriefResult.Relaunched;
                }

                return await FailAndNotifyAsync(task, "Dispatch brief not delivered within five minutes after one relaunch. "
                    + "No input attempt or user prompt was recorded.", "missing dispatch brief", ct)
                    ? MissingBriefResult.Failed : MissingBriefResult.Declined;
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
