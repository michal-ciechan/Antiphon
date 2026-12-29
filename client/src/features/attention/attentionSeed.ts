import type { AttentionAction, AttentionDto, AttentionItemDto, AttentionKind } from '../../api/attention'
import type { StubRoutes } from '../../stories/support/stubApi'
import { BOARD_ID, BOARDS, HELD, ago, session, sessionRoutes } from '../agents/agentsSeed'
import { COLUMNS, DECIDE, DECIDE_TOO, QUESTION } from '../board/cardSeed'
import { REFUSED_PUSH_ACTION, REFUSED_PUSH_KIND } from './attentionVisuals'
import { BLOCKED, BLOCKED_DETAIL, FAILED, WORKING, blocked } from '../delegations/taskSeed'

// One afternoon's attention list on payments-api, from a question only a person can answer down to a failure that is only history.

type Extra = Partial<AttentionItemDto>
const row = (
  kind: AttentionKind, severity: AttentionItemDto['severity'], title: string, headline: string, minutes: number, extra: Extra = {},
): AttentionItemDto => ({
  kind, severity, title, headline, evidence: '', sinceUtc: ago(minutes), taskId: null, sessionId: null, agentId: null, messageId: null,
  subtreeCostUsd: null, actions: [], ...extra,
})

export const BLOCKED_ROW = row('BlockedQuestion', 'Critical', BLOCKED.title, 'Asked a question 22 minutes ago and is waiting.', 22, {
  taskId: BLOCKED.id, subtreeCostUsd: BLOCKED.subtreeCostUsd, evidence: blocked().question, actions: ['Reply', 'OpenDrawer', 'Cancel'],
})
const DECISION_ROW = row('CardNeedsDecision', 'Critical', `${DECIDE.identifier} ${DECIDE.title}`, 'Parked until a person decides.', 48, {
  cardId: DECIDE.id, boardId: BOARD_ID, evidence: QUESTION, actions: ['OpenCard'],
})
const TITLE_TOO = `${DECIDE_TOO.identifier} ${DECIDE_TOO.title}`
const DECISION_ROW_TOO = row('CardNeedsDecision', 'Critical', TITLE_TOO, 'Parked until a person decides.', 1_520, {
  cardId: DECIDE_TOO.id, boardId: BOARD_ID, actions: ['OpenCard'],
  evidence: 'Three customers still send v1 webhooks. Do we switch it off on 1 January, or give them until March?',
})
/** CARD-2736. The shape MasterCiSweep writes while the latest finished CI run on master is red. */
export const MASTER_CI_ROW = row('MasterCiFailed' as AttentionKind, 'Error', 'Master CI red: run #4821',
  'CI run #4821 (attempt 1) on master commit 474fb943207 ended failure at 2026-12-21 13:40 UTC. '
  + 'The failed jobs are on the run page: https://github.com/michal-ciechan/Antiphon/actions/runs/4821000001. '
  + 'A later green run clears this row.',
  90, {
    conditionKey: 'master-ci:github.com/michal-ciechan/Antiphon:873421:master',
    evidence: 'repository=github.com/michal-ciechan/Antiphon; workflowId=873421; runId=4821000001; runNumber=4821; '
      + 'attempt=1; sha=474fb94320772f4966f36c4d68b5dd8b8c1170f2; conclusion=failure; '
      + 'updatedAt=2026-12-21T13:40:00.0000000Z; lastReadAt=2026-12-21T13:45:00.0000000Z; read=ok; '
      + 'url=https://github.com/michal-ciechan/Antiphon/actions/runs/4821000001',
  })

/** CARD-2879. Made up: the server does not send these yet. GitHub would not take the card's state over. */
const refusedPush = (n: number, title: string, headline: string, minutes: number) =>
  row(REFUSED_PUSH_KIND as AttentionKind, 'Warning', `CARD-0${n} — ${title}`, headline, minutes, {
    cardId: `card-${n}`, boardId: BOARD_ID, actions: [REFUSED_PUSH_ACTION as AttentionAction, 'OpenCard'],
    evidence: 'GitHub refused the change (no permission). Every sync tries again.',
  })
export const REFUSED_CLOSE_ROW = refusedPush(431, 'Export payouts as CSV', 'Done here, but issue #142 is still open on GitHub.', 385)
export const REFUSED_REOPEN_ROW = refusedPush(440, 'Show the fee once', 'Open here, but issue #157 is still closed on GitHub.', 200)

export const LEAKED_ROW = row('SessionDisagreement', 'Warning', 'payout-table-ui', 'Still running, but the database says it stopped.', 64, {
  sessionId: session(4).id, evidence: 'Started 13:22, last output 2 minutes ago.', actions: ['KillSession'],
})

/** A session no agent, card or task owns: the one the inspection drawer opens for. */
export const UNOWNED_ROW: AttentionItemDto = {
  ...LEAKED_ROW, kind: 'SessionUnowned', headline: 'Running with no agent, card or task behind it.',
}

export const ROWS: AttentionItemDto[] = [
  BLOCKED_ROW, DECISION_ROW, DECISION_ROW_TOO,
  row('StandingContinuityDecision', 'Error', HELD.name, 'Three resumes failed; it waits for somebody to choose how it comes back.', 26, {
    agentId: HELD.id, evidence: 'RepeatedResumeFailure', actions: ['OpenAgent'],
  }),
  row('ParkedMessage', 'Error', 'payments-lead', 'A message was tried five times and then given up on.', 35, {
    sessionId: session(1).id, messageId: 'message-4', evidence: 'Use the staging ledger, not the local one.',
    actions: ['SendNow', 'CancelMessage'],
  }),
  row('ModelAvailabilityHold', 'Error', 'ClaudeCode / opus', 'Paused until 18:00: the usage limit was reached.', 70, {
    modelKind: 'ClaudeCode', modelAlias: 'opus', evidence: 'Two tasks are waiting for it.', actions: ['ClearHold'],
  }),
  row('PastExpectedIdle', 'Warning', WORKING.title, 'Expected 60 minutes, now 95, and idle at the prompt.', 12, {
    taskId: WORKING.id, subtreeCostUsd: WORKING.subtreeCostUsd, evidence: 'Last check: opening the pull request.', actions: [
      'OpenDrawer', 'Retry', 'Escalate', 'Cancel',
    ],
  }),
  LEAKED_ROW, row('SlotOrphan', 'Warning', 'server2', 'One slot is held by a session that no longer exists.', 140),
  row(
    'RecentFailure', 'Info', FAILED.title, 'Failed 31 minutes ago.', 31,
    { taskId: FAILED.id, evidence: 'The session ended before it reported.', actions: ['Retry', 'OpenDrawer'] },
  ),
]
/** A dated count of leftover processes, with what the check knew about each. */
export const CENSUS_ROW = row('ZombieCensusReport', 'Warning', 'Leftover processes on server2', 'Two processes have no owner.', 200, {
  conditionKey: 'census-1', evidence: 'Counted at 11:50.',
  censusCandidates: [
    {
      pid: 41_822, exe: 'claude', startUtc: ago(1_900), workingSetGb: 1.4, cpuDeltaPercent: 0, identityMethod: 'session file',
      sessionId: session(9).id, dbStatus: 'Stopped',
      agentName: 'release-notes', class: 'Leftover', failedRules: [], futureAction: 'Stop', runnerClaimed: false, treeKillPid: 41_820,
      isCandidate: true,
    },
    {
      pid: 50_117, exe: 'node', startUtc: null, workingSetGb: 0.3, cpuDeltaPercent: null, identityMethod: 'none', sessionId: null,
      dbStatus: 'Unknown', agentName: 'unknown',
      class: 'Unidentified', failedRules: ['no session', 'start time unreadable'], futureAction: 'None', runnerClaimed: false,
      treeKillPid: 50_117, isCandidate: false,
    },
  ],
})

export const attentionOf = (items: AttentionItemDto[], extra: Partial<AttentionDto> = {}): AttentionDto => ({
  generatedAt: ago(0), runnerConsulted: true, items, ...extra,
})

export const attentionRoutes = (attention: AttentionDto = attentionOf(ROWS)): StubRoutes => ({
  'GET /api/attention': attention,
  'GET /api/attention/summary': {
    open: attention.items.length, decisions: attention.items.filter(
      (item) => item.kind === 'CardNeedsDecision',
    ).length, generatedAt: ago(0),
  },
  'GET /api/agent-tasks/:id': BLOCKED_DETAIL,
  'GET /api/boards': BOARDS,
  'GET /api/boards/:id/columns': COLUMNS,
  'GET /api/cards': { cards: [DECIDE, DECIDE_TOO], truncated: false },
  ...sessionRoutes(),
})
