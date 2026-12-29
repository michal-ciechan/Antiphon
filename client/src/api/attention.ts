import { useQuery } from '@tanstack/react-query'
import { apiGet } from './client'
import type { AlertSeverity } from './agents'

/**
 * The "what needs a human" projection (CARD-0035): one fleet-global list of work that is stuck,
 * every row naming the condition that put it there and the evidence for it.
 *
 * <p>The property that makes it worth opening is a NON-membership rule, and it is enforced on the
 * server: a session that is mid-turn with a live transcript is never listed, however far past its
 * estimate it has run. Genuinely slow is not stuck. Nothing in this file may widen that — a client
 * that synthesised rows the server did not send would be re-deriving stuckness from a screen, which
 * is the exact thing this projection exists to stop.</p>
 */

/** The named conditions. Mirrors the server enum; the server serialises these as strings. */
export type AttentionKind =
  | 'ChannelOutboundDelivery'
  | 'RunnerUnavailable'
  | 'RepositoryChildJournalStale'
  | 'PoolDelegateUnreleased'
  | 'SessionStopStuck'
  | 'SessionUnowned'
  | 'ZombieCensusReport'
  | 'HostCleanupSummary'
  | 'HostCleanupDiskPressure'
  | 'HostCleanupHoldExpired'
  | 'WorktreeCleanupBacklog'
  /** A task is still open under a card that was closed or archived; it was not stopped (CARD-0738). */
  | 'CardClosedWhileWorking'
  | 'TaskInputUnreadable'
  | 'LandHeld'
  | 'LandNoProgress'
  | 'LandOutcomeUnconfirmed'
  | 'LandLegacyUnverified'
  /** The latest Clean finding has no reviewed commit and cannot approve landing. */
  | 'ReviewEvidenceUnbound'
  | 'DispatchWarningUnconfirmed'
  /** CARD-0547: settlement committed under the gate but could not save its record; held for recovery. */
  | 'CommitRecoveryPending'
  /** CARD-0535: a queued task has waited on a dispatcher hold past the warning age. */
  | 'DispatchHeld'
  | 'StandingContinuityDecision'
  | 'StandingAgentUnavailable'
  | 'HerdrSupervisionHeld'
  /** The delegate asked a question. Only a human answer moves this. */
  | 'BlockedQuestion'
  /** A queued message is parked: nothing will retry it (CARD-0055). The headline says why and what works now (CARD-2837). */
  | 'ParkedMessage'
  /** An open task whose session row is missing, Stopped, Failed, or already ended. */
  | 'DeadSession'
  /** Dispatched, past the grace, and the session has written not one transcript entry. */
  | 'NeverStarted'
  /**
   * Dispatched, past the delivery grace, the brief is still Pending, and the session is mid-turn.
   * The watchdog deferred this rather than fail-and-kill (CARD-0117).
   */
  | 'BriefUndelivered'
  /** The delegate reported and the report could not be tied back to the task. */
  | 'UncorrelatedReport'
  /** Well past the estimate AND idle at the prompt — "finished but never reported". */
  | 'PastExpectedIdle'
  /** The check budget ran out with the task still open. Nobody is watching it any more. */
  | 'ChecksSpent'
  /** The runner and the database disagree about a session (leaked, or unclaimed). */
  | 'SessionDisagreement'
  /** Error-or-worse incidents in the last 24h, collapsed per agent and kind. */
  | 'RecentCriticalIncident'
  /** Context, not an alarm: tasks that failed in the last 24h. */
  | 'RecentFailure'
  /**
   * Closing on a deadline that will FAIL the task: the role's hard wall-clock ceiling, or - while
   * the session is mid-turn - the phase-aware model-wait / local-execution deadline (CARD-0020).
   * Listed from 80% of the limit, so a reply, a check or a cancel are all still open.
   */
  | 'Overdue'
  /**
   * Working, rows still landing, none of them novel (CARD-0153). Detection only — steer it,
   * cancel it, or open the session; nothing automatic kills it.
   */
  | 'ProgressStalled'
  /** A card is parked until a human makes and records a decision. */
  | 'CardNeedsDecision'
  /**
   * A card has sat In Progress past the stale threshold with no open bound task, no live session
   * and no owning card session (CARD-0040). Detection only - nothing un-stalls it automatically.
   */
  | 'CardStalled'
  /**
   * Failed before dispatch, and nothing shows the caller has heard (CARD-0231). Counted, unlike
   * RecentFailure; disappears the moment a note is Sent/Dropped, a status poll, or a drawer read.
   */
  | 'FailureUnacknowledged'
  /**
   * The orchestrator did a cold source-read run with no dispatch (CARD-0247). Detection only —
   * Process group, Warning, never counted as Broken.
   */
  | 'OrchestratorInvestigation'
  /**
   * A declared orchestrator is launching from the checkout (or an unapproved/nested sibling)
   * rather than a dedicated workspace (CARD-0251). Detection only — never a gate.
   */
  | 'OrchestratorWorkspace'
  /**
   * An inbound channel message the Antiphon consumer group never consumed (CARD-0245).
   * Critical. Detection only — the gateway already acknowledged the chat if it could.
   */
  | 'InboundUnconsumed'
  /**
   * A caller-session Delegation or Check note still Pending past the delivery grace
   * (CARD-0267). Detection only — silence is not evidence the delegate is still running.
   */
  | 'CallerNoteUndelivered'
  /**
   * A current cardless start is still idle after grace because Details was not sent as a
   * prompt (CARD-0287). Detection only — Details stays standing metadata; nothing auto-sends
   * it. Only a fresh interactive launch qualifies; a resume or Herdr-attached empty shell
   * does not.
   */
  | 'CardlessDetailsNoPrompt'
  /**
   * A live session's latest composer-queue enqueue never became a prompt while the session reads
   * idle (CARD-0292) — input eaten by a blocking TUI modal. Detection only; an operator Esc or a
   * restart clears the modal.
   */
  | 'QueuedInputStuck'
  /**
   * A standing agent finished (or lost) its one job and nothing retired it (CARD-0239).
   * Detection only — stop it, or give it work. Nothing automatic will.
   */
  | 'AgentOutlivedTask'
  /**
   * The delegate already wrote the closing report line and the task row never left
   * Dispatched/Working (CARD-0288). Detection only — settlement should catch this up;
   * do not kill the session to unblock it.
   */
  | 'ReportUnsettled'
  /**
   * The delegate ended a turn without done/blocked/failed, was asked once, and is still
   * idle (CARD-0294). Detection only — it will Block if it stays that way; Reply is not
   * offered until then. Not ReportUnsettled (that kind is marker present, settlement missed).
   */
  | 'UnmarkedWaiting'
  /**
   * A model family is paused (CARD-0022): detected usage-limit hold, or a later manual hold.
   * Error. Dispatch skips queued work; new creates 409 model_disabled.
   */
  | 'ModelAvailabilityHold'
  /**
   * A complexity chain has no available candidate (CARD-0090). Error. One row per exhausted
   * list; disappears when the last blocked task resumes, reroutes or is cancelled.
   */
  | 'RoutingExhausted'
  /**
   * A schedule skipped, refused, failed, or is stuck at Claimed (CARD-0057). Warning.
   * Cleared by the next good fire or by disabling. SkippedLate is not this.
   */
  | 'ScheduleMisfired'
  /**
   * A boot prompt with no qualifying model reply since it, as the server decides (CARD-0312).
   * Detection only since CARD-1156: nothing acts on it automatically. A standing agent's row is
   * raised as Warning from the boot notice threshold and as Error from the operator threshold, both
   * computed from the current facts of the session. The row's evidence carries the prompt time, its
   * age and both due times.
   */
  | 'LivenessProbeFailed'
  /**
   * An import-origin card from a non-operator author that nobody has rated, still in
   * Backlog (CARD-0327). Warning. Rate it, move it, or archive it to clear.
   */
  | 'ImportedIssueNeedsReview'
  /**
   * A Delegation Capability was issued, rotated, or revoked (CARD-0398). Info on
   * issue/rotate, Warning on revoke. Recency 24 h.
   */
  | 'DelegationCapability'
  /**
   * CARD-0412: capacity recovery exhausted its three admitted attempts. Error, broken group.
   * Inspect the latest wall and continue manually.
   */
  | 'CapacityRecoveryExhausted'
  | 'StandingSpecialistHealth'
  /** CARD-0514: a remote-control management menu is blocking input. */
  | 'RemoteControlModal'
  /**
   * CARD-0079: a Check seat is inside an authorized silent-compaction recovery.
   * Warning while the episode is open, Error when it needs a decision.
   */
  | 'CompactionContinuationStalled'
  /**
   * CARD-1079: a phone-home runner seat occupies capacity while its bound task is
   * not Dispatched or Working. Warning at 30 minutes, Error at 180. Detection only.
   */
  | 'SeatIdle'
  /**
   * CARD-1079: a host's in-flight count exceeds Dispatched/Working and at least one
   * seat is idle. Warning at 30 minutes, Error at 180. Detection only.
   */
  | 'OccupancyDivergence'
  /**
   * CARD-1079: an occupying slot is an orphan. Warning immediately. Detection only.
   */
  | 'SlotOrphan'
  | 'ProviderInputWait'
  /**
   * CARD-1591: pending notes carry a withhold record, have no delivery attempt,
   * and were first withheld before the configured age. Warning. One row per
   * destination. Stopped and failed sessions are excluded. Detection only.
   * The record stays after the withhold ends, so a note that remains pending
   * for another reason can still raise this row.
   */
  | 'PendingNotesAged'
  /**
   * CARD-1610: a pooled Working session has no open task and its current turn is older
   * than the pool idle TTL. Warning. Detection only. The janitor does not kill the session.
   */
  | 'PooledSessionWorkingPastTtl'
  /**
   * CARD-1610: a Failed task still has a live or unconfirmed session. Warning.
   * Detection only. The seat stays until authoritative exit or a new owner.
   */
  | 'FailedTaskSessionHeld'
  | 'CeilingHold'
  /**
   * CARD-1677 S3: an allow-listed Linux runner's worktree volume is at or above the configured
   * used percentage (85) in a fresh host-stats sample. Warning. Report only: nothing is deleted.
   */
  | 'WorkspaceDiskLow'
  /**
   * CARD-2436: an operator reset force-retired a runner in the last 24 hours. Warning. The evidence names the
   * requester, the reason and each killed session with its age and server=known or server=absent.
   */
  | 'OperatorRunnerReset'
  /** The runner's open quarantines block new workspace slot leases. */
  | 'WorkspaceSlotPoolDegraded'
  /** A runner reports a workspace slot transition delayed for at least five minutes. */
  | 'WorkspaceSlotTransitionStuck'
  /**
   * CARD-2711: a maintained repository has a lock a stopped git maintenance step left, a maintenance.lock
   * older than a day, or too many loose objects, packs or loose refs. Warning. Nothing deletes a lock.
   */
  | 'RepositoryMaintenanceNeeded'
  /** CARD-2879: GitHub refuses to close or reopen a card's issue. Warning, one row for each card, until both agree. */
  | 'TrackerPushRefused'
  | 'CardPublicationReview'
  | 'BlockedRunnerSync'
  | 'BlockedReportCompleted'
  | 'BlockedAged'

/** Verbs the server already serves. The row names them so the client never infers them from kind. */
export type AttentionAction =
  | 'Reply'
  | 'Retry'
  | 'Cancel'
  | 'Escalate'
  | 'SendNow'
  | 'CancelMessage'
  | 'OpenDrawer'
  | 'KillSession'
  | 'OpenAgent'
  | 'OpenCard'
  /** CARD-0309: DELETE /api/model-availability/{kind}/{alias}. */
  | 'ClearHold'
  /** CARD-0294 S1: POST /api/agent-tasks/{id}/continue. */
  | 'Continue'
  | 'AbandonMessage'
  /** CARD-2879: POST /api/boards/{boardId}/tracker/sync. */
  | 'PushAgain'

export interface AttentionItemDto {
  /** CARD-0826: immutable receipt linked from cleanup attention, when present. */
  hostCleanupRunId?: string | null
  hostCleanupOwner?: string | null
  hostCleanupRefusal?: string | null
  hostCleanupHoldExpiryUtc?: string | null
  /** Full candidate class from the same dated snapshot as the census row's preview. */
  censusCandidates?: ZombieCensusCandidate[] | null
  conditionKey?: string | null
  landRequestId?: string | null
  landNotificationId?: string | null
  holdingTaskId?: string | null
  /**
   * CARD-0672 D-3: a DispatchHeld row's dominant hold class (lease, remoteprep, runner, cap, ...),
   * from the per-class wait ledger the row's evidence also carries. Absent on every other kind.
   */
  holdClass?: string | null
  kind: AttentionKind
  /** Critical = needs you now, Error = broken, Warning = suspect. The row's rank AND its group. */
  severity: AlertSeverity
  taskId: string | null
  sessionId: string | null
  agentId: string | null
  messageId: string | null
  cardId?: string | null
  boardId?: string | null
  modelKind?: string | null
  modelAlias?: string | null
  title: string
  /** One server-computed line naming the condition in this row's own numbers. */
  headline: string
  /** The derivation in text: incident message, failure reason, parked body, check digest tail. */
  evidence: string
  /** When the condition began, best-effort. The ordering key inside a severity band. */
  sinceUtc: string | null
  /** Rolled-up spend for the task and everything under it, when the row is task-scoped. */
  subtreeCostUsd: number | null
  actions: AttentionAction[]
}

export interface ZombieCensusCandidate {
  pid: number
  exe: string
  startUtc: string | null
  workingSetGb: number
  cpuDeltaPercent: number | null
  identityMethod: string
  sessionId: string | null
  dbStatus: string
  agentName: string
  class: string
  failedRules: string[]
  futureAction: string
  runnerClaimed: boolean
  treeKillPid: number
  isCandidate: boolean
}

export interface AttentionKindCountDto {
  kind: AttentionKind
  count: number
  criticalCount?: number
}

export interface AttentionDto {
  generatedAt: string
  /**
   * Whether the session runner answered this sweep. False means `SessionDisagreement` is ABSENT,
   * not empty — "nobody asked" is a weaker claim than "nothing disagrees", and the panel says so
   * rather than letting a down runner read as a clean bill of health.
   */
  runnerConsulted: boolean
  items: AttentionItemDto[]
  /**
   * Unfiltered count per kind (CARD-1085). Present on a `minSeverity` read, so the rows that the
   * floor hid are still visible as counts.
   */
  kindCounts?: AttentionKindCountDto[]
  parkedMessagesTruncated?: boolean
  parkedMessagesNextSkip?: number
}

export interface AttentionSummaryDto {
  open: number
  decisions: number
  generatedAt: string
}

export const attentionKeys = {
  all: ['attention'] as const,
  summary: ['attention', 'summary'] as const,
}

/**
 * The 15s poll matches `useAgentTasks`, and exists for the same reason: SignalR's `AgentTaskChanged`
 * already invalidates this key (`useSignalRInvalidation`), so the interval only covers a dropped
 * connection. CARD-0035 §D5 rules out a new SignalR event for this view — the conditions are
 * derived from state that already broadcasts.
 */
export function useAttention(enabled = true, parkedSkip = 0) {
  return useQuery({
    queryKey: parkedSkip === 0 ? attentionKeys.all : [...attentionKeys.all, 'parked', parkedSkip],
    queryFn: async () => {
      const controller = new AbortController()
      const timeout = setTimeout(() => {
        controller.abort(new DOMException('Attention request timed out', 'TimeoutError'))
      }, 30_000)
      try {
        const path = parkedSkip > 0 ? `/attention?parkedSkip=${parkedSkip}` : '/attention'
        return await apiGet<AttentionDto>(path, controller.signal)
      } finally {
        clearTimeout(timeout)
      }
    },
    // A queued invalidation or the next poll can refresh immediately after the deadline.
    retry: false,
    refetchInterval: 15_000,
    enabled,
  })
}
