using System.Runtime.CompilerServices;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Services;

public sealed partial class AttentionService
{
    private async Task<List<AttentionItemDto>> BuildRunnerSeatReleaseItemsAsync(DateTime since, CancellationToken ct)
    {
        // PostgreSQL timestamps have microsecond precision. Select a slightly wider candidate
        // window, then enforce the exact clock boundary in memory (including a single .NET tick).
        var candidatesSince = since.AddSeconds(-1);
        var parks = await _store.LoadSeatReleaseParksAsync(ct);
        var syncDebt = parks.Values.Where(p => p.SyncState is AgentTaskParkSyncState.Pending or AgentTaskParkSyncState.Held)
            .Select(p => p.RunnerSeatReleaseId!.Value).ToArray();
        var releases = await _store.ListSeatReleasesAsync(candidatesSince, syncDebt, ct);
        var taskIds = releases.Where(r => r.TaskId != null).Select(r => r.TaskId!.Value).Distinct().ToArray();
        var tasks = await _store.LoadReleaseTasksAsync(taskIds, ct);
        var cardIds = tasks.Values.Where(t => t.CardId != null).Select(t => t.CardId!.Value).Distinct().ToArray();
        var cards = await _store.LoadCardBoardsAsync(cardIds, ct);
        var items = new List<AttentionItemDto>();
        foreach (var release in releases)
        {
            var confirmed = TerminalRunnerSeatReleaseService.IsConfirmed(release);
            var park = parks.GetValueOrDefault(release.Id);
            var pendingSync = park?.SyncState is AgentTaskParkSyncState.Pending or AgentTaskParkSyncState.Held;
            if (confirmed && release.ConfirmedAt < since && !pendingSync) continue;
            var task = release.TaskId is Guid taskId ? tasks.GetValueOrDefault(taskId) : null;
            var card = task?.CardId is Guid cardId ? cards.GetValueOrDefault(cardId) : null;
            var reason = release.OutcomeCode ?? release.ReasonCode;
            var status = task is not null && task.Attempt == release.Attempt ? task.Status.ToString() : "unknown";
            // No Agent/AgentSession join: rowless custody is exactly what this debt describes.
            // Display only ledger coordinates/codes, never task text, transcript or native paths.
            items.Add(new(AttentionKind.SessionDisagreement, AlertSeverity.Warning,
                release.TaskId, release.SessionId, release.AgentId, null,
                $"Runner {release.RunnerId}: {release.SessionId:D}",
                confirmed ? pendingSync ? $"Runner seat released; source sync {park!.SyncState}: {park.SyncReasonCode}"
                    : "Runner seat released" : $"Runner seat release held: {reason}",
                $"runner={release.RunnerId}; store={release.RunnerStoreId:D}; session={release.SessionId:D}; " +
                $"generation={release.AcceptedStartedAt:O}; task={release.TaskId?.ToString("D") ?? "unknown"}; " +
                $"attempt={release.Attempt?.ToString() ?? "unknown"}; status={status}; " +
                $"reason={release.ReasonCode}; outcome={release.OutcomeCode ?? "Unresolved"}; confirmed={confirmed}" +
                (park is null ? "" : $"; park={park.Id:D}; sync={park.SyncState}; source={park.SyncSourceSha}; " +
                    $"syncReason={park.SyncReasonCode}; sourceReadyAt={park.SourceReadyAt:O}"),
                confirmed ? release.ConfirmedAt : release.CreatedAt, null,
                task is null ? [] : [AttentionAction.OpenDrawer],
                CardId: card?.Id, BoardId: card?.BoardId,
                ConditionKey: $"runner-seat-release:{release.Id:D}"));
        }
        return items;
    }

    private async Task<List<AttentionItemDto>> BuildSessionLeakItemsAsync(
        DateTime now, IReadOnlyList<SessionRunnerSessionDto>? localInventory,
        HashSet<Guid> remoteLive, HashSet<Guid> remoteUnknown, CancellationToken ct)
    {
        // A failed stop explains why a release/ownership leak persists. Keep that condition
        // first, then the more specific pool release condition, with all other evidence attached.
        var items = await BuildSessionStopStuckItemsAsync(now, localInventory, remoteLive, remoteUnknown, ct);
        items.AddRange(await BuildPoolDelegateUnreleasedItemsAsync(now, remoteLive, remoteUnknown, ct));
        items.AddRange(await BuildSessionUnownedItemsAsync(now, remoteLive, remoteUnknown, ct));
        return items.GroupBy(i => i.SessionId).Select(group => group.First() with
        {
            Evidence = string.Join("\n", group.Select((item, index) => index == 0 ? item.Evidence
                : $"Also {item.Kind}: {item.Headline} {item.Evidence}")),
        }).ToList();
    }

    // CARD-0691: these are read-time projections, never another cleanup path.
    private async Task<List<AttentionItemDto>> BuildPoolDelegateUnreleasedItemsAsync(
        DateTime now, HashSet<Guid> remoteLive, HashSet<Guid> remoteUnknown, CancellationToken ct)
    {
        var agents = await _store.ListUnreleasedPoolDelegatesAsync(ct);
        var pointers = agents.Select(a => (Agent: a, SessionId: ParseSessionId(a.PersistentSessionId)))
            .Where(a => a.SessionId.HasValue).ToList();
        var ids = pointers.Select(a => a.SessionId!.Value).Distinct().ToList();
        if (ids.Count == 0) return [];

        var sessions = await _store.LoadLivePoolSessionsAsync(ids, ct);
        var agentIds = agents.Select(a => a.Id).ToList();
        var tasks = (await _store.ListPoolAgentTasksAsync(agentIds, ct)).ToLookup(t => t.AgentId!.Value);
        var working = await _store.IsWorkingBatchAsync(ids, WorkingReadCaller(), ct);
        var cutoff = now.AddSeconds(-2d * Math.Max(0, _delegation.PoolReleaseGraceSeconds));
        var items = new List<AttentionItemDto>();
        foreach (var (agent, sessionId) in pointers)
        {
            if (!sessions.TryGetValue(sessionId!.Value, out var session)
                || !RemoteLeakConfirmed(session, remoteLive, remoteUnknown)
                || working.GetValueOrDefault(session.Id)) continue;
            var owned = tasks[agent.Id].ToList();
            if (owned.Any(t => t.SourceLandingOperationId != null || IsOpenLeakTask(t.Status))) continue;
            var newest = owned.Where(t => t.CompletedAt != null).MaxBy(t => t.CompletedAt);
            if (newest?.CompletedAt is not DateTime completed || completed >= cutoff) continue;
            items.Add(new AttentionItemDto(
                AttentionKind.PoolDelegateUnreleased, AlertSeverity.Error,
                newest.Id, session.Id, agent.Id, null, agent.Name,
                $"Pool delegate has not been released for {(now - completed).TotalMinutes:F1} minutes.",
                $"Task {newest.Id} settled {newest.Status} at {completed:O}; AgentKind={session.AgentKind}; "
                    + $"age={(now - completed).TotalSeconds:F0}s; runner={session.RunnerId ?? "local"}. "
                    + "No open task or warm-pool reservation owns this live session.",
                completed, null, [AttentionAction.OpenAgent, AttentionAction.OpenDrawer],
                ModelKind: session.AgentKind.ToString(), ConditionKey: $"pool-unreleased:{agent.Id:N}"));
        }
        return items;
    }

    internal async Task<List<AttentionItemDto>> BuildSessionUnownedItemsAsync(
        DateTime now, HashSet<Guid> remoteLive, HashSet<Guid> remoteUnknown, CancellationToken ct)
    {
        var cutoff = now.AddMinutes(-10);
        // StandingAgentId is historical; only a current agent pointer establishes agent ownership.
        var candidates = await _store.ListUnownedSessionCandidatesAsync(cutoff, ct);
        if (candidates.Count == 0) return [];
        // Pointers are strings; parse rather than assuming one GUID spelling/case.
        var owned = (await _store.ListSessionPointersAsync(ct))
            .Select(ParseSessionId).Where(id => id.HasValue).Select(id => id!.Value).ToHashSet();
        return candidates.Where(s => !owned.Contains(s.Id) && RemoteLeakConfirmed(s, remoteLive, remoteUnknown))
            .Select(s => new AttentionItemDto(
                AttentionKind.SessionUnowned, AlertSeverity.Warning, null, s.Id, null, null,
                $"Unowned session {s.Id.ToString("N")[..8]}",
                "Live session has no agent pointer, card or open task.",
                $"Session {s.Id}; AgentKind={s.AgentKind}; runner={s.RunnerId ?? "local"}; "
                    + $"started={s.StartedAt:O}; age={(now - s.StartedAt).TotalMinutes:F1} minutes."
                    + (s.StandingAgentId is Guid historicalId
                        ? $" historicalStandingAgentId={historicalId:D} (historical, not a current pointer)." : ""),
                s.StartedAt, null, [AttentionAction.OpenDrawer], ModelKind: s.AgentKind.ToString(),
                ConditionKey: $"session-unowned:{s.Id:N}")).ToList();
    }

    private async Task<List<AttentionItemDto>> BuildSessionStopStuckItemsAsync(
        DateTime now, IReadOnlyList<SessionRunnerSessionDto>? localInventory,
        HashSet<Guid> remoteLive, HashSet<Guid> remoteUnknown, CancellationToken ct)
    {
        var cutoff = now.AddMinutes(-5);
        // A pre-fix outage can leave many pending rows for one session. Keep the feed bounded
        // per session, with the complete inventory available through the operator route.
        var pending = await _store.LoadPendingReleaseDebtAsync(cutoff, ct);
        var pendingIds = pending.Keys.ToList();
        var sessions = await _store.LoadStopStuckSessionsAsync(cutoff, pendingIds, ct);
        if (sessions.Count == 0 && pendingIds.Count == 0) return [];
        var owners = (await _store.ListSessionPointerOwnersAsync(ct))
            .ToLookup(a => ParseSessionId(a.PersistentSessionId));
        var items = new List<AttentionItemDto>();
        foreach (var id in sessions.Keys.Concat(pendingIds).Distinct())
        {
            sessions.TryGetValue(id, out var session);
            var debt = pending.GetValueOrDefault(id);
            var owner = owners[id].FirstOrDefault();
            var liveness = session is null ? "unknown (no session row)"
                : session.RunnerId is not null
                    ? RemoteLeakConfirmed(session, remoteLive, remoteUnknown) ? "confirmed live (remote inventory)"
                        : _runnerDirectory is null || _runnerDirectory.RemoteInventoryPending(session.RunnerId)
                            || remoteUnknown.Contains(id) ? "unknown (remote inventory unavailable or stale)"
                            : "confirmed absent from remote live inventory"
                    : localInventory is null ? "unknown (local runner not consulted)"
                        : localInventory.Any(s => s.SessionId == id && s.Status == RunnerRunningStatus)
                            ? "confirmed live (local runner list)" : "not running in local runner list";
            var since = debt?.Oldest.CreatedAt ?? session!.LastSeenAt;
            if (session?.Status == SessionStatus.Stopping && session.LastSeenAt < since) since = session.LastSeenAt;
            const string intentsPath = "/api/session-runners/slots/release-intents";
            var intentEvidence = debt is null ? ""
                : $"{debt.Oldest.FailureReason}: {Excerpt(debt.Oldest.Message)}. "
                    + ReleaseGuidance(debt.Oldest, session, now, intentsPath)
                    + $"For all open intents for this session, GET {intentsPath}?sessionId={id:D}.";
            items.Add(new AttentionItemDto(
                AttentionKind.SessionStopStuck, AlertSeverity.Error, null, id, owner?.Id, null,
                $"Session {id.ToString("N")[..8]}",
                debt is null ? "Session has been Stopping for over five minutes."
                    : debt.Kills == debt.Count ? $"Deferred kill still pending ({debt.Count} intent(s))."
                    : $"Runner slot release still pending ({debt.Count} intent(s)).",
                $"Runner liveness: {liveness}; runner={session?.RunnerId ?? "local/unknown"}; "
                    + $"AgentKind={session?.AgentKind.ToString() ?? "unknown"}. "
                    + $"{Excerpt(session?.FailureReason)} "
                    + (session is null ? "" : session.Status == SessionStatus.Stopping && session.ExitSignal is null
                        ? "Antiphon stop requested; signal unknown; exit unobserved. "
                        : SessionExitPolicy.Describe(session.ExitCode, session.ExitSignal,
                            session.TerminationSource, SessionExitEvidence.ReadIntent(session.ExitStopIntentJson)) + ". ")
                    + intentEvidence,
                since, null, owner is null ? [AttentionAction.OpenDrawer] : [AttentionAction.OpenAgent, AttentionAction.OpenDrawer],
                ModelKind: session?.AgentKind.ToString(), ConditionKey: $"session-stop-stuck:{id:N}"));
        }
        return items;
    }

    private static string ReleaseGuidance(AgentIncident intent, AgentSession? session, DateTime now, string path)
    {
        var close = $"POST {path}/{intent.Id:D}/close with requester and evidence. ";
        if (!RunnerSlotIntentMarkers.IsResume(intent.FailureReason))
            return "After verifying the outcome, " + close;

        var info = $"Resume intent {intent.Id:D}. ";
        var fence = ResumeFence.Parse(intent.Id, intent.SessionId, intent.FailureReason, intent.CreatedAt);
        if (fence is null) return info + "Incomplete launch identity. Keep the workspace isolated and repair the binding. ";
        info += $"Original store {fence.StoreId:D}, generation {fence.Generation.Ticks}, retry deadline {fence.Deadline:O}. ";
        if (intent.FailureReason == fence.RetryMarker)
        {
            if (now < fence.Deadline) return info + "Automatic retry remains open. Do not close. ";
            if (session is null || session.StartedAt == fence.Generation)
                return info + "Keep isolated. Check launch ownership, runner binding and conflicting workspace admissions. ";
        }
        return info + "Before closing, verify the old generation is fenced and inactive or the store permanently isolated "
            + "with no process or in-flight launch able to write. Record the verification reference. " + close;
    }

    private async Task<List<AttentionItemDto>> BuildZombieCensusItemsAsync(CancellationToken ct)
    {
        var result = _censusState?.Latest;
        if (result is null) return [];
        var groups = result.Candidates.Where(r => r.IsCandidate && r.Class is ZombieCensusClass.PoolExpired
                or ZombieCensusClass.EndedButAlive or ZombieCensusClass.Unclaimed)
            .GroupBy(r => r.Class).ToList();
        var ids = groups.SelectMany(g => g).Where(r => r.SessionId.HasValue)
            .Select(r => r.SessionId!.Value).Distinct().ToList();
        var kinds = await _store.LoadSessionKindsAsync(ids, ct);
        return groups.Select(group =>
        {
            var modelKinds = group.Select(r => r.SessionId is Guid id ? kinds.GetValueOrDefault(id) : null).Distinct().ToList();
            return new AttentionItemDto(
                AttentionKind.ZombieCensusReport, AlertSeverity.Warning, null, null, null, null,
                $"Zombie census: {group.Key}", $"{group.Count()} {group.Key} candidate(s) in the last local OS census.",
                $"GeneratedAtUtc={result.GeneratedAtUtc:O}. "
                    + string.Join("; ", group.Take(5).Select(r => $"pid={r.Pid}/agent={r.AgentName}/session={r.SessionId?.ToString() ?? "unknown"}")),
                result.GeneratedAtUtc.UtcDateTime, null, [AttentionAction.OpenDrawer],
                ModelKind: modelKinds.Count == 1 ? modelKinds[0] : null,
                ConditionKey: $"zombie-census:{group.Key}", CensusCandidates: group.ToList());
        }).ToList();
    }

    private bool RemoteLeakConfirmed(AgentSession session, HashSet<Guid> live, HashSet<Guid> unknown) =>
        session.RunnerId is null || (_runnerDirectory is not null
            && !_runnerDirectory.RemoteInventoryPending(session.RunnerId)
            && !unknown.Contains(session.Id) && live.Contains(session.Id));

    private static Guid? ParseSessionId(string? value) => Guid.TryParse(value, out var id) ? id : null;

    /// <summary>
    /// CARD-1729 Phase 9: the tag-safe <c>file.member</c> caller the static
    /// <c>SessionMessageQueueService.IsWorkingBatchAsync</c> took from the partial that calls this, so the working
    /// read keeps its diagnostics attribution through <see cref="IAttentionStore.IsWorkingBatchAsync"/>.
    /// </summary>
    private static string WorkingReadCaller(
        [CallerFilePath] string callerFile = "", [CallerMemberName] string callerMember = "") =>
        SessionMessageQueueService.FallbackCaller(callerFile, callerMember);

    private static bool IsOpenLeakTask(AgentTaskStatus status) => status is AgentTaskStatus.Queued
        or AgentTaskStatus.Dispatched or AgentTaskStatus.Working or AgentTaskStatus.Blocked;
}
