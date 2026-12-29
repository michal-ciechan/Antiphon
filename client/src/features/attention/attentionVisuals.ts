import type { IconType } from 'react-icons'
import {
  TbAlertTriangle,
  TbClockExclamation,
  TbClockPause,
  TbEyeOff,
  TbGitCommit,
  TbHelpCircle,
  TbHourglassHigh,
  TbLink,
  TbMailExclamation,
  TbMessage,
  TbPlayerPlayFilled,
  TbPlugConnectedX,
  TbRepeat,
  TbSearch,
  TbSkull,
  TbUserOff,
  TbX,
  TbCalendarOff,
  TbFlag,
} from 'react-icons/tb'
import type { AlertSeverity } from '../../api/agents'
import type { AttentionItemDto, AttentionKind, AttentionKindCountDto } from '../../api/attention'

/**
 * Kind → how the row reads, and severity → which group it lands in. Pure and total: every
 * `AttentionKind` has an entry, enforced by the `Record` type and pinned by a test. A kind the
 * server sends before this client knows it is drawn by `visualOf` as a generic badge, so one new
 * kind cannot throw and blank the panel.
 */
export interface AttentionVisual {
  /** Two or three words. The badge, not the sentence — the headline carries the sentence. */
  label: string
  /** Semantic palette only (`taskVisuals.STATUS_COLOR` conventions); never the violet tier axis. */
  color: string
  icon: IconType
  /** What the condition means, for the badge tooltip. One line, plain. */
  hint: string
}

export const ATTENTION_VISUALS: Record<AttentionKind, AttentionVisual> = {
  ProviderInputWait: {
    label: 'Provider input', color: 'warning', icon: TbHelpCircle,
    hint: 'A current Claude dialog needs an authorized decision. Inspect the session; the existing task deadline still applies.',
  },
  PendingNotesAged: {
    label: 'Notes withheld', color: 'warning', icon: TbMailExclamation,
    hint: 'Pending notes are older than the configured age and still withheld. Detection only - open the queue. Nothing is flushed or sent.',
  },
  PooledSessionWorkingPastTtl: {
    label: 'Pool working', color: 'warning', icon: TbClockExclamation,
    hint: 'A pooled session is Working past the pool TTL with no open task. Detection only. The session is never killed.',
  },
  FailedTaskSessionHeld: {
    label: 'Failed seat held', color: 'warning', icon: TbClockPause,
    hint: 'A Failed task still has a live or unconfirmed session. Detection only. Open the task; nothing is killed.',
  },
  CeilingHold: {
    label: 'Ceiling decision', color: 'warning', icon: TbClockPause,
    hint: 'The delegate continues and still consumes capacity. Open the task to inspect its ceiling decision.',
  },
  OperatorRunnerReset: {
    label: 'Runner reset', color: 'warning', icon: TbPlugConnectedX,
    hint: 'An operator reset force-retired a runner and killed its live sessions in the last 24 hours. The evidence names each session, its age and whether the server knew it.',
  },
  WorkspaceSlotPoolDegraded: {
    label: 'Workspace pool degraded', color: 'warning', icon: TbAlertTriangle,
    hint: 'With open quarantines, the runner blocks new workspace slot leases if the count exceeds its limit or free space falls below the disk floor.',
  },
  WorkspaceSlotTransitionStuck: {
    label: 'Workspace slot delayed', color: 'warning', icon: TbClockPause,
    hint: 'The runner has spent at least five minutes leasing, releasing or re-homing a workspace slot. Check the runner status and release logs.',
  },
  RepositoryMaintenanceNeeded: {
    label: 'Git maintenance', color: 'warning', icon: TbGitCommit,
    hint: 'A repository needs git maintenance by hand: the headline names each lock to delete once no git process runs there, or the counts over their limits.',
  },
  WorkspaceDiskLow: {
    label: 'Worktree disk low', color: 'warning', icon: TbAlertTriangle,
    hint: 'The worktree volume of an allow-listed Linux runner crossed the configured used percentage in a fresh host sample. Report only - nothing is deleted.',
  },
  TaskInputUnreadable: {
    label: 'Input unreadable', color: 'warning', icon: TbEyeOff,
    hint: 'The delegate says it cannot read a caller refinement or reply. Open the task and session evidence.',
  },
  ChannelOutboundDelivery: {
    label: 'Outbound reply held', color: 'danger', icon: TbMailExclamation,
    hint: 'An agent reply could not be published safely. Inspect the delivery and conversion task evidence.',
  },
  RunnerUnavailable: {
    label: 'Runner unavailable', color: 'danger', icon: TbPlugConnectedX,
    hint: 'A phone-home runner has not been dispatch-eligible past the grace; its queued work waits.',
  },
  RepositoryChildJournalStale: {
    label: 'Repository fenced', color: 'danger', icon: TbGitCommit,
    hint: 'A dead child-journal record fences every land and dispatch in this repository; run the recovery command in the evidence.',
  },
  PoolDelegateUnreleased: {
    label: 'Pool release overdue', color: 'danger', icon: TbUserOff,
    hint: 'A live pool delegate has no open task and has not been released past twice the release grace.',
  },
  SessionStopStuck: {
    label: 'Stop unresolved', color: 'danger', icon: TbClockPause,
    hint: 'A session stop or deferred remote kill has remained unresolved for more than five minutes.',
  },
  SessionUnowned: {
    label: 'Unowned session', color: 'warning', icon: TbUserOff,
    hint: 'A live session has no agent pointer, card or open task. Inspect its evidence.',
  },
  ZombieCensusReport: {
    label: 'Census candidates', color: 'warning', icon: TbSearch,
    hint: 'Candidates from the last successful local process census. Check the generation time and evidence.',
  },
  HostCleanupSummary: {
    label: 'Host cleanup', color: 'warning', icon: TbSearch,
    hint: 'Open the daily host cleanup receipt to inspect scratch outcomes and inventory-only worktrees.',
  },
  HostCleanupDiskPressure: {
    label: 'Disk pressure', color: 'danger', icon: TbAlertTriangle,
    hint: 'A fresh host or runner sample crossed its configured storage budget. Pressure never widens cleanup authority.',
  },
  HostCleanupHoldExpired: {
    label: 'Cleanup hold expired', color: 'warning', icon: TbClockExclamation,
    hint: 'The hold remains active until an operator explicitly renews or disposes of it.',
  },
  WorktreeCleanupBacklog: {
    label: 'Worktree backlog', color: 'warning', icon: TbGitCommit,
    hint: 'Eligible worktrees remain inventory-only; the named existing owner decides retirement.',
  },
  CardClosedWhileWorking: {
    label: 'Card closed', color: 'warning', icon: TbAlertTriangle,
    hint: 'The card closed or was archived while this task was still working. Cancel it, or reopen the card.',
  },
  ReviewEvidenceUnbound: {
    label: 'Unbound Review', color: 'warning', icon: TbAlertTriangle,
    hint: 'A Clean Review without a reviewed commit cannot approve landing. Check the report and sync status. Request rebind if eligible or commission a fresh Review.',
  },
  LandHeld: { label: 'Land held', color: 'warning', icon: TbClockPause, hint: 'An existing writer or repository lease holds landing.' },
  LandNoProgress: { label: 'Land aged', color: 'warning', icon: TbClockExclamation, hint: 'An accepted land has made no forward progress.' },
  LandOutcomeUnconfirmed: { label: 'Land receipt missing', color: 'danger', icon: TbMailExclamation, hint: 'The caller has no complete matching UserPrompt receipt.' },
  LandLegacyUnverified: { label: 'Historical Land receipt unknown', color: 'gray', icon: TbMailExclamation, hint: 'Historical evidence only; no new delivery obligation is inferred.' },
  CommitRecoveryPending: {
    label: 'Commit recovery pending',
    color: 'danger',
    icon: TbGitCommit,
    hint: 'A gated commit exists but its settlement record was not saved; the task is held for the re-hand. The evidence has the git recipe and how to discard it.',
  },
  DispatchHeld: {
    label: 'Dispatch held',
    color: 'warning',
    icon: TbClockPause,
    hint: 'A queued task has waited on a dispatcher hold past the warning age.',
  },
  DispatchWarningUnconfirmed: { label: 'Dispatch receipt missing', color: 'danger', icon: TbMailExclamation, hint: 'The caller has no complete matching UserPrompt for a dispatch-base warning.' },
  StandingAgentUnavailable: {
    label: 'Agent unavailable', color: 'danger', icon: TbUserOff,
    hint: 'Open the agent and check the failure or boot hold before starting it.',
  },
  StandingContinuityDecision: {
    label: 'Conversation decision', color: 'danger', icon: TbHelpCircle,
    hint: 'Inspect the conversation, retry after repair, select owned history, or explicitly start fresh.',
  },
  HerdrSupervisionHeld: {
    label: 'Herdr retries paused',
    color: 'danger',
    icon: TbClockPause,
    hint: 'Inspect and fix the failed launches, then Retry and resume on the agent.',
  },
  BlockedRunnerSync: {
    label: 'Runner sync blocked', color: 'warning', icon: TbGitCommit,
    hint: 'Inspect the sync reason and the retained evidence before requesting a fresh report.',
  },
  BlockedReportCompleted: {
    label: 'Report completed', color: 'warning', icon: TbMessage,
    hint: 'The delegate reported completion. Inspect the task to resolve settlement.',
  },
  BlockedAged: {
    label: 'Long wait', color: 'warning', icon: TbClockPause,
    hint: 'The role ceiling pauses while Blocked. Age alone does not release a seat.',
  },
  BlockedQuestion: {
    label: 'Blocked',
    color: 'warning',
    icon: TbHelpCircle,
    hint: 'The delegate asked a question. Only an answer moves it — a retry throws its work away.',
  },
  ParkedMessage: {
    label: 'Parked message',
    color: 'danger',
    icon: TbMailExclamation,
    hint: 'A queued message was not confirmed. Nothing automatic will type it again.',
  },
  DeadSession: {
    label: 'Dead session',
    color: 'danger',
    icon: TbSkull,
    hint: 'The task is still open but its session is gone, stopped or failed.',
  },
  NeverStarted: {
    label: 'Never started',
    color: 'danger',
    icon: TbPlayerPlayFilled,
    hint: 'Dispatched, but the session has never written a single transcript entry.',
  },
  BriefUndelivered: {
    label: 'Brief waiting',
    color: 'warning',
    icon: TbHourglassHigh,
    hint: 'The brief is still queued while the session works on other work. The watchdog will not kill it.',
  },
  UncorrelatedReport: {
    label: 'Report lost',
    color: 'danger',
    icon: TbLink,
    hint: 'The delegate reported and the report could not be tied back to this task.',
  },
  PastExpectedIdle: {
    label: 'Idle past estimate',
    color: 'warning',
    icon: TbClockExclamation,
    hint: 'Well past its estimate AND idle at the prompt — usually finished but never reported.',
  },
  ChecksSpent: {
    label: 'Unwatched',
    color: 'warning',
    icon: TbEyeOff,
    hint: 'The check budget ran out with the task still open. Nothing is watching it now.',
  },
  SessionDisagreement: {
    label: 'Session disagreement',
    color: 'danger',
    icon: TbPlugConnectedX,
    hint: 'The runner and the database disagree about a session. The live process may be right.',
  },
  RecentCriticalIncident: {
    label: 'Incidents',
    color: 'danger',
    icon: TbAlertTriangle,
    hint: 'Error-or-worse incidents in the last 24h, collapsed per agent and kind.',
  },
  RecentFailure: {
    label: 'Failed today',
    color: 'gray',
    icon: TbX,
    hint: 'Settled as failed in the last 24h. Context, not an alarm.',
  },
  Overdue: {
    label: 'Overdue',
    color: 'warning',
    icon: TbHourglassHigh,
    hint: 'Closing on the deadline that will fail it - the role ceiling, or its current phase.',
  },
  ProgressStalled: {
    label: 'Stalled',
    color: 'warning',
    icon: TbRepeat,
    hint: 'Working, but nothing novel has landed for a while. Detection only — nothing is killed.',
  },
  CardNeedsDecision: {
    label: 'Needs decision',
    color: 'danger',
    icon: TbHelpCircle,
    hint: 'A card is parked on a decision only a person can make. Move it when you have decided.',
  },
  CardPublicationReview: {
    label: 'Card publication', color: 'warning', icon: TbGitCommit,
    hint: 'Check the published work, remaining scope, and verification before deciding whether to close this card.',
  },
  CardStalled: {
    label: 'Stalled card',
    color: 'warning',
    icon: TbClockPause,
    hint: 'In Progress with no open task and no live session. Move it, or start something.',
  },
  FailureUnacknowledged: {
    label: 'Failure unheard',
    color: 'danger',
    icon: TbAlertTriangle,
    hint: 'Failed before dispatch, and the completion note has not reached the caller.',
  },
  OrchestratorInvestigation: {
    label: 'Investigation',
    color: 'warning',
    icon: TbSearch,
    hint: 'The orchestrator read source files itself instead of dispatching. Detection only.',
  },
  OrchestratorWorkspace: {
    label: 'Workspace',
    color: 'warning',
    icon: TbFlag,
    hint: 'The orchestrator is running in the checkout. Detection only — the launch was not blocked.',
  },
  InboundUnconsumed: {
    label: 'Inbound waiting',
    color: 'danger',
    icon: TbMailExclamation,
    hint: 'A chat message was received but the service did not consume it. Detection only.',
  },
  CallerNoteUndelivered: {
    label: 'Caller note waiting',
    color: 'warning',
    icon: TbHourglassHigh,
    hint: 'The caller has not received the note. Silence is not evidence the delegate is still running.',
  },
  CardlessDetailsNoPrompt: {
    label: 'Details needs a prompt',
    color: 'warning',
    icon: TbMessage,
    hint: 'A cardless start is still idle because Details was not sent as a prompt. Send a message; nothing sends Details automatically.',
  },
  QueuedInputStuck: {
    label: 'Input swallowed',
    color: 'warning',
    icon: TbMailExclamation,
    hint: 'Input was accepted by the TUI and never became a prompt — usually a blocking modal. Detection only; Esc or restart clears it.',
  },
  AgentOutlivedTask: {
    label: 'Outlived its task',
    color: 'warning',
    icon: TbUserOff,
    hint: 'A standing agent finished (or lost) its one job and nothing retired it. Stop it, or give it work — nothing automatic will.',
  },
  ReportUnsettled: {
    label: 'Report unsettled',
    color: 'warning',
    icon: TbClockExclamation,
    hint: 'The delegate already wrote the closing report line; the task row never left Dispatched. Settlement should catch this up; do not kill the session to unblock it.',
  },
  UnmarkedWaiting: {
    label: 'Waiting unmarked',
    color: 'warning',
    icon: TbHourglassHigh,
    hint: 'The delegate ended a turn without done/blocked/failed and is idle. It will Block if it stays that way; do not read Herdr done as finished.',
  },
  ModelAvailabilityHold: {
    label: 'Model held',
    color: 'danger',
    icon: TbClockPause,
    hint: 'This model is paused — queued work skips it and new creates 409 model_disabled. Clear the hold, wait until it expires, or pick an available alias.',
  },
  RoutingExhausted: {
    label: 'Routing exhausted',
    color: 'danger',
    icon: TbAlertTriangle,
    hint: 'The complexity chain has no available candidate. A human decides: clear a hold, wait for a reset, or reroute. Do not pick a kind yourself from an agent.',
  },
  ScheduleMisfired: {
    label: 'Schedule misfire',
    color: 'warning',
    icon: TbCalendarOff,
    hint: 'A clock-driven schedule skipped, refused, failed, or is stuck at Claimed. Open the agent or card; the next good fire clears this.',
  },
  LivenessProbeFailed: {
    label: 'No reply to boot prompt',
    color: 'warning',
    icon: TbAlertTriangle,
    // CARD-1156: one tooltip serves the standing row and the legacy bootSeq rows. Both are detection
    // only, so it states no delivery verdict and names no automatic action. It states no clock reading
    // and no rule for keeping a severity: it names the two thresholds, and the evidence carries the times.
    hint: 'No qualifying model reply to the boot prompt has been seen; the server decides what qualifies. For a standing agent the row is raised as a Warning from the boot notice threshold and as an Error from the operator decision threshold, both computed from the current facts of the session, and the evidence on the row gives the prompt time, its age and both due times. Detection only: Antiphon reports this and takes no automatic action on it, and the session keeps running and keeps its seat. Open the agent or the session to inspect it, then reply through the session or keep waiting.',
  },
  ImportedIssueNeedsReview: {
    label: 'Needs review',
    color: 'warning',
    icon: TbFlag,
    hint: 'A GitHub import from someone who is not an operator has no human rating yet. Rate it to clear this.',
  },
  DelegationCapability: {
    label: 'Capability',
    color: 'gray',
    icon: TbFlag,
    hint: 'A named delegation capability was issued, rotated, or revoked. Revoke is the withdrawal; the token is never shown here.',
  },
  CapacityRecoveryExhausted: {
    label: 'Capacity retries paused',
    color: 'danger',
    icon: TbClockPause,
    hint: 'Inspect the latest wall and continue manually. Automatic capacity recovery will not retry this episode.',
  },
  StandingSpecialistHealth: {
    label: 'Check interpreter',
    color: 'warning',
    icon: TbClockPause,
    hint: 'Inspect candidate readiness and the latest Check attempt. Qualification alone does not resolve a service outage.',
  },
  RemoteControlModal: {
    label: 'RC menu blocks input',
    color: 'warning',
    icon: TbPlugConnectedX,
    hint: 'The remote-control management menu is on screen. Input conversion is unproven until it is dismissed.',
  },
  CompactionContinuationStalled: {
    label: 'Compaction continuation',
    color: 'warning',
    icon: TbClockExclamation,
    hint: 'An AlwaysOn Check seat stopped after a silent automatic compaction. Open the agent incident history. A new Check is allowed only after resume; the row clears on a whole caller receipt or an operator supersession.',
  },
  SeatIdle: {
    label: 'Idle seat',
    color: 'warning',
    icon: TbClockPause,
    hint: 'A runner seat still occupies capacity while its task is not working. Detection only - Reply, Cancel, or open the drawer. Nothing is stopped or released.',
  },
  OccupancyDivergence: {
    label: 'Seats above Working',
    color: 'warning',
    icon: TbHourglassHigh,
    hint: 'This host counts more in-flight work than Dispatched or Working tasks, and a seat is idle. Detection only - open the drawer. Nothing is reclaimed.',
  },
  SlotOrphan: {
    label: 'Orphan slot',
    color: 'warning',
    icon: TbUserOff,
    hint: 'An occupying slot is an orphan. Detection only - Reply, Cancel, or open the drawer. Nothing is released.',
  },
}

/**
 * CARD-2736. Three names for the red-tests line. The server already sends MasterCiFailed; this
 * client still has no entry for it, so the line stays "Unknown kind" until a suggestion is on.
 * The first id that is on wins, which is what "All suggestions" shows. Choose one.
 */
export const MASTER_CI_BADGES = {
  'master-ci-tests-red': {
    label: 'Tests red', color: 'danger', icon: TbX,
    hint: 'The latest finished test run on master failed. A later green run removes this line. Nothing here reruns it.',
  },
  'master-ci-named': {
    label: 'Master CI', color: 'danger', icon: TbX,
    hint: 'Master CI\'s latest finished run failed. The line below names the run. A later green run removes this line.',
  },
  'master-ci-github': {
    label: 'GitHub CI', color: 'danger', icon: TbX,
    hint: 'The GitHub test workflow on master failed. This is not the nightly qualification. A later green run removes this line.',
  },
} as const satisfies Record<string, AttentionVisual>

/** The suggested badge for this kind, or null when every CARD-2736 switch is off. */
export function masterCiBadge(kind: string, testsRed: boolean, named: boolean, github: boolean): AttentionVisual | null {
  if (kind !== 'MasterCiFailed') return null
  if (testsRed) return MASTER_CI_BADGES['master-ci-tests-red']
  if (named) return MASTER_CI_BADGES['master-ci-named']
  if (github) return MASTER_CI_BADGES['master-ci-github']
  return null
}

/**
 * CARD-2879. Two names for the line about a card whose issue GitHub would not close or open. The server does not send this
 * kind yet, so nothing in the app shows it. Choose one; the first that is on wins, which is what "All suggestions" shows.
 */
export const REFUSED_PUSH_KIND = 'TrackerPushRefused'
export const REFUSED_PUSH_ACTION = 'PushAgain'
const REFUSED_PUSH_HINT = 'Antiphon could not close or reopen the issue. Usually the token may not write there, or the repository is archived.'
export const REFUSED_PUSH_BADGES = {
  'push-not-on-github': { label: 'Not on GitHub', color: 'warning', icon: TbPlugConnectedX, hint: REFUSED_PUSH_HINT },
  'push-github-refused': { label: 'GitHub refused', color: 'warning', icon: TbPlugConnectedX, hint: REFUSED_PUSH_HINT },
} as const satisfies Record<string, AttentionVisual>

/** The suggested badge for this kind, or null when both CARD-2879 switches are off. */
export function refusedPushBadge(kind: string, notOnGitHub: boolean, refused: boolean): AttentionVisual | null {
  if (kind !== REFUSED_PUSH_KIND) return null
  if (notOnGitHub) return REFUSED_PUSH_BADGES['push-not-on-github']
  if (refused) return REFUSED_PUSH_BADGES['push-github-refused']
  return null
}

/** Drawn when the server sends a kind this build does not know. Never throw on a missing entry. */
const UNKNOWN_ATTENTION_VISUAL: AttentionVisual = {
  label: 'Unknown kind',
  color: 'gray',
  icon: TbHelpCircle,
  hint: 'The server sent an attention kind this client does not draw yet. Detection only - the row stays listed; open its evidence.',
}

export function visualOf(kind: string): AttentionVisual {
  if (Object.prototype.hasOwnProperty.call(ATTENTION_VISUALS, kind)) {
    return ATTENTION_VISUALS[kind as AttentionKind]
  }
  return UNKNOWN_ATTENTION_VISUAL
}

export type AttentionGroupKey = 'now' | 'broken' | 'suspect' | 'failures'

export interface AttentionGroup {
  key: AttentionGroupKey
  title: string
  /** What the whole group means, so a reader knows why these rows sit together. */
  hint: string
  /** Collapsed by default: context you go looking for, not something demanding an answer. */
  collapsed: boolean
}

/**
 * Four groups, in the order a human triages. Severity IS the rank — the server orders by it and then
 * by age — so the grouping only names bands that already exist rather than inventing a second scale.
 * `RecentFailure` is pulled out of Warning into its own collapsed group: a settled failure is
 * history, and history under a heading that says "suspect" would read as an open problem.
 */
export const ATTENTION_GROUPS: AttentionGroup[] = [
  {
    key: 'now',
    title: 'Needs you now',
    hint: 'Nothing moves these but a person',
    collapsed: false,
  },
  {
    key: 'broken',
    title: 'Broken',
    hint: 'Something failed and has not been picked up',
    collapsed: false,
  },
  {
    key: 'suspect',
    title: 'Suspect',
    hint: 'Worth a look — the right answer is often "leave it"',
    collapsed: false,
  },
  {
    key: 'failures',
    title: 'Recent failures',
    hint: 'Settled in the last 24h — context, not an alarm',
    collapsed: true,
  },
]

export function groupOf(item: AttentionItemDto): AttentionGroupKey {
  if (item.kind === 'RecentFailure' || item.kind === 'LandLegacyUnverified') return 'failures'
  return severityGroup(item.severity)
}

/**
 * The Home glance's three chips. Same four groups as the panel — `failures` is history, so it
 * stays off the landing screen the way `NeedsAttentionBadge` already excluded `RecentFailure`.
 * New kinds fall in through `groupOf`; this is not a second taxonomy.
 */
export type HomeAttentionBucket = 'blocked' | 'broken' | 'review' | 'hidden'

export function homeBucketOf(item: AttentionItemDto): HomeAttentionBucket {
  const group = groupOf(item)
  switch (group) {
    case 'now':
      return 'blocked'
    case 'broken':
      return 'broken'
    case 'suspect':
      return 'review'
    case 'failures':
      return 'hidden'
  }
}

/** Same open-total exclusions as `AttentionSummaryDto`: context, not an alarm. */
const CENSUS_CLOSED: ReadonlySet<AttentionKind> = new Set(['RecentFailure', 'LandLegacyUnverified'])

export function openAttentionCount(
  items: readonly AttentionItemDto[],
  kindCounts?: readonly AttentionKindCountDto[],
): number {
  if (kindCounts) {
    return kindCounts.reduce((sum, row) => (CENSUS_CLOSED.has(row.kind) ? sum : sum + row.count), 0)
  }
  return items.reduce((sum, item) => (CENSUS_CLOSED.has(item.kind) ? sum : sum + 1), 0)
}

export function homeBucketCounts(
  items: readonly AttentionItemDto[],
  kindCounts?: readonly AttentionKindCountDto[],
): {
  blocked: number
  broken: number
  review: number
} {
  const counts = undisplayedCounts(items, kindCounts)
  for (const item of items) {
    const bucket = homeBucketOf(item)
    if (bucket === 'hidden') continue
    counts[bucket] += 1
  }
  return counts
}

export function groupCensusCount(
  group: AttentionGroupKey,
  items: readonly AttentionItemDto[],
  kindCounts?: readonly AttentionKindCountDto[],
): number {
  const loaded = items.filter((item) => groupOf(item) === group).length
  if (!kindCounts || group === 'failures') return loaded
  return loaded + undisplayedCounts(items, kindCounts)[undisplayedGroupBucket(group)]
}

function undisplayedGroupBucket(group: AttentionGroupKey): 'blocked' | 'broken' | 'review' {
  if (group === 'now') return 'blocked'
  if (group === 'suspect') return 'review'
  return 'broken'
}

function undisplayedCounts(
  items: readonly AttentionItemDto[],
  kindCounts?: readonly AttentionKindCountDto[],
) {
  const counts = { blocked: 0, broken: 0, review: 0 }
  if (!kindCounts) return counts
  const loaded = new Map<AttentionKind, number>()
  let loadedParkedCritical = 0
  for (const item of items) {
    loaded.set(item.kind, (loaded.get(item.kind) ?? 0) + 1)
    if (item.kind === 'ParkedMessage' && item.severity === 'Critical') loadedParkedCritical += 1
  }
  for (const row of kindCounts) {
    if (CENSUS_CLOSED.has(row.kind)) continue
    const extra = row.count - (loaded.get(row.kind) ?? 0)
    if (extra <= 0) continue
    if (row.kind === 'ParkedMessage') {
      const critical = Math.min(extra, Math.max(0, (row.criticalCount ?? 0) - loadedParkedCritical))
      counts.blocked += critical
      counts.broken += extra - critical
    } else {
      counts[undisplayedBucket(row.kind, items)] += extra
    }
  }
  return counts
}

function undisplayedBucket(
  kind: AttentionKind,
  items: readonly AttentionItemDto[],
): 'blocked' | 'broken' | 'review' {
  const buckets = new Set<'blocked' | 'broken' | 'review'>()
  for (const item of items) {
    if (item.kind !== kind) continue
    const bucket = homeBucketOf(item)
    if (bucket !== 'hidden') buckets.add(bucket)
  }
  if (buckets.size === 1) return [...buckets][0]
  return 'broken'
}

function severityGroup(severity: AlertSeverity): AttentionGroupKey {
  if (severity === 'Critical') return 'now'
  if (severity === 'Error') return 'broken'
  return 'suspect'
}

export const SEVERITY_COLOR: Record<AlertSeverity, string> = {
  Critical: 'danger',
  Error: 'danger',
  Warning: 'warning',
  Info: 'gray',
}

/**
 * Where clicking a row goes. A stuck row's natural click-through is the thing that explains it, and
 * for task-scoped rows that is the drawer that already exists on the sibling tab — the reason this
 * view lives on the Orchestrator page at all.
 */
export function targetOf(item: AttentionItemDto): string | null {
  if (item.hostCleanupRunId) {
    const params = new URLSearchParams({ hostCleanupRun: item.hostCleanupRunId })
    if (item.kind === 'WorktreeCleanupBacklog') {
      if (item.hostCleanupOwner) params.set('owner', item.hostCleanupOwner)
      if (item.hostCleanupRefusal) params.set('refusal', item.hostCleanupRefusal)
    }
    return `/attention?${params.toString()}`
  }
  if (item.cardId && item.boardId) return `/boards/${item.boardId}?card=${item.cardId}`
  if (item.taskId) return `/orchestrator?tab=delegations&task=${item.taskId}`
  // `?agent=` is how AgentsPage takes a selection — the incident drawer opens on the agent it names.
  if (item.agentId) return `/agents?agent=${item.agentId}`
  if (item.sessionId && (item.kind === 'SessionUnowned' || item.kind === 'SessionStopStuck'))
    return `/attention?session=${encodeURIComponent(item.sessionId)}`
  if (item.kind === 'ZombieCensusReport' && item.conditionKey)
    return `/attention?census=${encodeURIComponent(item.conditionKey)}`
  return null
}

/**
 * How long the condition has been true. Lives here rather than in the component for the same reason
 * `elapsedSeconds` does in `taskVisuals` — a clock read during render is impure, and the injectable
 * `now` is what lets a test assert an age instead of a moving target.
 */
export function ageSeconds(item: AttentionItemDto, now: number = Date.now()): number | null {
  if (!item.sinceUtc) return null
  return Math.max(0, (now - Date.parse(item.sinceUtc)) / 1000)
}

export function isStandingRecovery(item: AttentionItemDto): boolean {
  return item.conditionKey?.startsWith('standing-recovery:') === true
}

export function partitionFleet(items?: AttentionItemDto[] | null) {
  const recovery = []
  const remaining: AttentionItemDto[] = []
  for (const item of items ?? []) {
    if (item.agentId && isStandingRecovery(item)) {
      recovery.push({ id: item.agentId, name: item.title, guidance: item.headline })
    } else {
      remaining.push(item)
    }
  }
  return { recovery, remaining }
}

/**
 * Stable identity for a row across polls. The server sends no id, so the SUBJECT is the identity —
 * and `sinceUtc` is part of it, not decoration: `RecentCriticalIncident` is grouped per agent AND
 * per incident kind, and the DTO carries that kind only inside the prose headline, so two rows for
 * one agent can otherwise match on every id field and collide. `sinceUtc` is the oldest incident in
 * each group, which differs, and it is stable across polls for every other kind too — unlike the
 * headline, which counts elapsed time and would remount the row every fifteen seconds.
 */
export function keyOf(item: AttentionItemDto): string {
  if (item.conditionKey) return item.conditionKey
  return [item.kind, item.cardId, item.taskId, item.sessionId, item.messageId, item.agentId, item.modelKind, item.modelAlias, item.sinceUtc].join('|')
}
