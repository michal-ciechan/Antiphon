import type {
  AgentTaskDetailDto, AgentTaskEventDto, AgentTaskEventType, AgentTaskSummaryDto, BlockedContextDto, CeilingHoldDto,
} from '../../api/agentTasks'
import type { ModelAvailabilityDto } from '../../api/modelAvailability'
import type { StubRoutes } from '../../stories/support/stubApi'
import { ago, session, sessionRoutes } from '../agents/agentsSeed'

// Delegated tasks of one run on payments-api, in every condition a person opens one in.

const taskId = (n: number) => `7a5c${n}000-0000-4000-8000-000000000001`

export function task(n: number, title: string, extra: Partial<AgentTaskSummaryDto> = {}): AgentTaskSummaryDto {
  return {
    id: taskId(n), rootTaskId: taskId(1), parentTaskId: n === 1 ? null : taskId(1), depth: n === 1 ? 0 : 1, title, kind: 'Worker',
    role: 'Code', agentKind: 'ClaudeCode', modelLevel: 'High', escalatedFrom: null, status: 'Working', workspace: 'Worktree',
    workingDirectory: '/srv/work/payments-api',
    repoPath: '/srv/work/payments-api', worktreePath: `/srv/work/trees/${n}`, worktreeBranch: `task/${n}-ledger`, scope: 'src/Ledger',
    agentId: 'agent-7',
    agentName: `task-7a5c${n}000`, agentSessionId: session(n).id, attempt: 1, createdAt: ago(95), dispatchedAt: ago(94), completedAt: null,
    recoveredAt: null,
    tokensIn: 18_400, cacheReadTokens: 910_000, cacheCreationTokens: 44_000, tokensOut: 21_700, costUsd: 2.31, costPricingVersion: 2,
    subtreeCostUsd: 2.31,
    childCount: 0, expectedDurationMinutes: 60, nextCheckAt: ago(-9), checkCount: 3, cardId: 'card-412', cardIdentifier: 'CARD-0412',
    requiredPlatform: 'Any', runnerId: 'server2', requirementSource: 'Default', ownerLogin: 'asmith', ...extra,
  }
}

export const LEAD_TASK = task(1, 'Correct the double payouts of 20 December', {
  kind: 'Orchestrator', role: 'Custom', modelLevel: 'Frontier', childCount: 5, costUsd: 3.12, subtreeCostUsd: 14.9, createdAt: ago(240),
  dispatchedAt: ago(239),
})
export const WORKING = task(2, 'Lock the batch before settling')
export const BLOCKED = task(
  3, 'Write the refund entries for the 14 merchants', { status: 'Blocked', modelLevel: 'Frontier', escalatedFrom: 'High' },
)
export const FAILED = task(
  4, 'Backfill payout currency on old batches', { status: 'Failed', completedAt: ago(31), attempt: 2, nextCheckAt: null },
)
export const DONE = task(
  5, 'Find every caller of Settle',
  { status: 'Succeeded', role: 'Investigate', createdAt: ago(190), dispatchedAt: ago(189), completedAt: ago(150),
    nextCheckAt: null, costUsd: 0.84, subtreeCostUsd: 0.84 },
)
export const QUEUED_TASK = task(
  6, 'Review the batch lock',
  { status: 'Queued', role: 'Review', dispatchedAt: null, agentId: null, agentName: null, costUsd: 0, subtreeCostUsd: 0, checkCount: 0 },
)
export const RUN: AgentTaskSummaryDto[] = [
  LEAD_TASK, WORKING, BLOCKED, FAILED, DONE, QUEUED_TASK,
  task(7, 'Bring the nightly tests back to green', {
    rootTaskId: taskId(7), parentTaskId: null, depth: 0, status: 'Succeeded', role: 'Debug', agentKind: 'Codex', createdAt: ago(900),
    dispatchedAt: ago(899), completedAt: ago(820), nextCheckAt: null,
  }),
]

const event = (
  type: AgentTaskEventType, minutes: number, detail: string,
): AgentTaskEventDto => ({ type, modelLevel: null, detail, at: ago(minutes) })
const STARTED = [event('Created', 95, 'Asked for by payments-lead.'), event('Dispatched', 94, 'Started on server2.')]

const GOAL = 'Write one correcting ledger entry per merchant paid twice on 20 December (list in docs/payouts/2026-12-20.md).\n\n'
  + 'Do not touch the original entries. Finish with a table of merchant, amount and entry id.'

export const detail = (summary: AgentTaskSummaryDto, extra: Partial<AgentTaskDetailDto> = {}): AgentTaskDetailDto => ({
  summary, goal: GOAL, result: null, resultFilePath: null, failureReason: null, mergeTargetRef: 'main', events: STARTED, ...extra,
})

/** The question a delegate stopped on. */
export const blocked = (extra: Partial<BlockedContextDto> = {}): BlockedContextDto => ({
  kind: 'Question', round: 1, blockedAt: ago(22),
  question: 'Two of the 14 merchants closed their accounts yesterday, so there is no next payout to take the money from.\n\n'
    + 'Should I write their two corrections (1,120 EUR) as open debts, or leave them out and tell Finance?',
  context: 'I wrote the entries for the other 12 merchants and checked that the totals match the bank file.', priorRounds: [],
  progress: {
    branch: 'task/3-ledger', commits: [
      '9f3c2ab Add correcting entries for 12 merchants', '41d0e77 Read the merchant list',
    ], changedFiles: 4, untrackedFiles: 1,
    lastCheckDigest: 'Twelve entries written; working out the last two.', lastCheckAt: ago(31), unavailable: null,
  },
  canAnswer: true, cannotAnswerReason: null, mergeTaskId: null, ...extra,
})

export const SECOND_ROUND = blocked({
  round: 2, question: 'Finance has no account for open debts. Do I create one, or use "Other receivables"?',
  priorRounds: [
    {
      round: 1, question: 'Open debts, or leave the two closed merchants out?', askedAt: ago(80), answer: 'Open debts.',
      answeredAt: ago(71), answeredVia: 'Web',
    },
  ],
})

export const hold = (extra: Partial<CeilingHoldDto> = {}): CeilingHoldDto => ({
  episodeId: 'episode-1', heldAt: ago(6), attempt: 1, sessionStartedAt: ago(246), initialMinutes: 240, initialSource: 'rolePolicy',
  nextCeilingMinutes: 240, lastTranscriptKind: 'ToolCall', lastTranscriptAgeSeconds: 41, phaseKind: 'LocalExecution', phaseLimitMinutes: 90,
  phaseDeadlineAt: ago(-55),
  capReached: false, question: 'Task 7a5c2000 reached its 240-minute ceiling. The delegate continues and still consumes capacity.',
  ...extra,
})

export const BLOCKED_DETAIL = detail(BLOCKED, {
  blocked: blocked(), events: [
    ...STARTED, event('Check', 31, 'Twelve entries written; working out the last two.'), event('Blocked', 22, 'Asked a question.'),
  ],
})
export const WORKING_DETAIL = detail(WORKING, {
  goal: 'Lock the batch row before its status is read, so a batch can only be settled once.\n'
    + 'Add a test that settles the same batch twice at once.',
  session: { sessionId: session(2).id, status: 'Running', working: true, lastSeenAt: ago(0), endedAt: null, lastTranscriptAt: ago(1) },
  events: [
    ...STARTED, event('Check', 33, 'Editing src/Ledger/Writer.cs; one test still red.'),
    event('Refined', 20, 'Also cover the webhook caller.'),
  ],
})
export const FAILED_DETAIL = detail(FAILED, {
  goal: 'Fill in the currency on every batch older than 2025.',
  failureReason: 'The session ended before it reported: the runner lost its connection to the database after 41 minutes (attempt 2 of 2).',
  events: [...STARTED, event('Retried', 60, 'First attempt timed out.'), event('Failed', 31, 'Session ended without a report.')],
})
export const DONE_DETAIL = detail(DONE, {
  goal: 'List every caller of Settle and say which of them lock the batch first.',
  result: '## Three callers, none of them locks\n\n| Caller | Locks first |\n|---|---|\n| `SettleJob` | no |\n'
    + '| `PayoutConfirmed` | no |\n| `ManualSettle` | no |\n\n'
    + 'The status is read before the transaction opens, so two callers can both see an open batch.',
  deliverablePath: 'docs/investigations/2026-12-21-double-settle.md', nextStage: 'Code',
  nextHandoff: 'Lock the row inside Settle, not in the callers.', events: [...STARTED, event('Completed', 150, 'Reported three callers.')],
})
const EXHAUSTED = 'routing exhausted: opus is paused until 18:00 and codex has no free seat'
export const NO_MODEL_DETAIL = detail(task(
  8, 'Rename SettleJob', { status: 'Blocked', complexity: 'Easy', modelLevel: 'Medium', nextCheckAt: null },
), {
  goal: 'Rename SettleJob to NightlySettlement everywhere.', failureReason: EXHAUSTED,
  blocked: blocked({
    kind: 'RoutingExhausted', question: EXHAUSTED, context: null, progress: null, canAnswer: false,
    cannotAnswerReason: 'No model on the list can take this task now.',
  }),
})

const MODELS: ModelAvailabilityDto = { holds: [], available: ['ClaudeCode/sonnet', 'ClaudeCode/haiku'] }

/** Everything an open task asks the server for. */
export const taskRoutes = (shown: AgentTaskDetailDto): StubRoutes => ({
  'GET /api/agent-tasks/:id': shown,
  'POST /api/agent-tasks/:id/read': shown.summary,
  'GET /api/changes/links': [],
  'GET /api/model-availability': MODELS,
  ...sessionRoutes(),
})
