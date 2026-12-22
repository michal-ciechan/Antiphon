import type { AgentTaskDetailDto, AgentTaskListEnvelopeDto, AgentTaskSummaryDto } from '../../api/agentTasks'
import type { AttentionDto } from '../../api/attention'
import type { BoardColumnDto, CardListDto } from '../../api/boards'
import type { HostBudgetDto } from '../../api/hosts'
import type { KeepSixOrchestratorDto } from '../../api/keepSix'
import type { OrchestratorRunningSessionDto, OrchestratorStateDto } from '../../api/orchestrator'
import type { StubRoutes } from '../../stories/support/stubApi'
import { agentTaskEnvelope } from '../../test/agentTaskEnvelope'
import agentTaskDetailFixture from '../../test/fixtures/contract/agent-task-detail.json'
import agentTasksFixture from '../../test/fixtures/contract/agent-tasks.json'
import attentionFixture from '../../test/fixtures/contract/attention.json'
import boardsFixture from '../../test/fixtures/contract/boards-backlog.json'
import columnsFixture from '../../test/fixtures/contract/board-columns.json'
import cardsFixture from '../../test/fixtures/contract/cards-backlog.json'
import pipelineFixture from '../../test/fixtures/contract/pipeline.json'
import { isSettled } from '../delegations/taskVisuals'
import { AVAILABILITY, chainsAnswer } from '../settings/settingsSeed'

/** Story data for the whole Orchestrator page: the contract fixtures, and what they do not cover (running sessions, hosts, keep-six). */

/** The contract fixtures' own moment; the stories pin the clock to it. */
export const ORCHESTRATOR_NOW = Date.parse('2026-02-03T09:14:00Z')
const ago = (minutes: number) => new Date(ORCHESTRATOR_NOW - minutes * 60_000).toISOString()

const envelope = agentTasksFixture as AgentTaskListEnvelopeDto | AgentTaskSummaryDto[]
const tasks = Array.isArray(envelope) ? envelope : envelope.items
export const ATTENTION = attentionFixture as unknown as AttentionDto

const [card] = (cardsFixture as CardListDto).cards
/** One card whose agent stopped because only a person can choose. */
export const DECISION: AttentionDto = {
  ...ATTENTION,
  items: [
    {
      kind: 'CardNeedsDecision', severity: 'Critical', taskId: null, sessionId: null, agentId: null, messageId: null, cardId: card.id,
      boardId: card.boardId, title: 'Outbox transport',
      headline: 'Waiting for a decision.', sinceUtc: ago(600), subtreeCostUsd: null, actions: [],
      evidence: 'Kafka or Postgres for the outbox?\n\nKafka adds a broker to run and an on-call rota for it. '
        + 'Postgres keeps it in one transaction but caps us near 4,000 events a second.',
    },
    ...ATTENTION.items,
  ],
}

const running = (n: number, title: string, extra: Partial<OrchestratorRunningSessionDto>): OrchestratorRunningSessionDto => ({
  sessionId: `5e550000-0000-4000-8000-00000000000${n}`, source: 'Card', depth: 0, cardId: `card-${n}`, cardIdentifier: `CARD-24${10 + n}`,
  cardTitle: title, boardId: 'board-1',
  boardName: 'payments-api', task: null, definitionName: 'claude', agentKind: 'ClaudeCode', status: 'Running', runAttemptId: null,
  turnCount: 14, attemptNumber: 1, phase: null,
  startedAt: ago(48), lastSeenAt: ago(0), lastEventAt: ago(1), runtimeSeconds: 2_880, tokensIn: 1_240_000, tokensOut: 38_000, costUsd: 4.12,
  live: true, lastSequence: 220, ...extra,
})
const RUNNING: OrchestratorRunningSessionDto[] = [
  running(1, 'Split the ledger writer into append and settle', {}),
  running(2, 'Outbox transport', { attemptNumber: 2, turnCount: 41, runtimeSeconds: 9_300, costUsd: 11.8, startedAt: ago(155) }),
  running(3, '', {
    source: 'Delegation', depth: 1, cardId: null, cardIdentifier: null, cardTitle: null, agentKind: 'Codex', definitionName: 'codex',
    runtimeSeconds: 640, startedAt: ago(11), costUsd: 0.62,
    task: {
      taskId: 'dddddddd-0000-0000-0000-000000000001', shortId: 'dddddddd', title: 'Review the settlement retry change', role: 'Review',
      status: 'Working', kind: 'Worker',
      rootTaskId: 'dddddddd-0000-0000-0000-000000000001', parentTaskId: null, agentName: 'review-1',
    },
  }),
]

export const BUSY_STATE: OrchestratorStateDto = {
  paused: false, enabled: true, generatedAt: ago(0), runningSessions: 3, runningCardSessions: 2, runningDelegateSessions: 1,
  retryQueueLength: 1, running: RUNNING,
  totals: { tokensIn: 18_400_000, tokensOut: 612_000, costUsd: 61.4, activeRuntimeSeconds: 58_000 },
  limits: { pollIntervalSeconds: 30, maxDispatchesPerTick: 25, failureBackoffBaseMs: 10_000, failureBackoffMaxMs: 300_000,
    startingSessionGraceSeconds: 300 },
  retryQueue: [{
    source: 'Card', cardId: 'card-9', cardIdentifier: 'CARD-2419', cardTitle: 'Payout CSV export', boardId: 'board-1',
    boardName: 'payments-api', task: null, attemptCount: 2, maxAttempts: 5,
    nextRetryAt: new Date(ORCHESTRATOR_NOW + 95_000).toISOString(), lastAttemptAt: ago(3),
    lastError: 'The agent stopped before its first turn (exit 1).',
  }],
}
export const IDLE_STATE: OrchestratorStateDto = {
  ...BUSY_STATE, paused: true, runningSessions: 0, runningCardSessions: 0, runningDelegateSessions: 0, retryQueueLength: 0, running: [],
  retryQueue: [],
}

const KEEP_SIX: KeepSixOrchestratorDto[] = [{
  agentId: 'a1', name: 'payments-lead', enabled: true, target: 6, revision: 3, reason: 'operator toggle', provenance: 'Human',
  updatedAt: ago(4_000), enabledAt: ago(4_000), holdReason: null,
  holdUntil: null, lastReminderEnqueuedAt: ago(12), outstandingMessageId: null, lastAcknowledgedAt: ago(10), countedOpen: 3,
  effectiveTarget: 6, dispatchableBacklog: 9, shortfall: 3,
  topCards: ['CARD-2431', 'CARD-2433', 'CARD-2436'], lastDispatchAt: ago(11), lastCompletionAt: ago(26), badge: 'under-target',
}]

const host = (hostId: string, extra: Partial<HostBudgetDto>): HostBudgetDto => ({
  hostId, kind: 'runner', configuredMaxInFlight: null, declaredCapacity: 10, effectiveLimit: 6, inFlight: 2,
  occupiedBreakdown: { sessions: 2, pendingLaunch: 0, inFlightMirrors: 0 },
  available: true, dispatchEligible: true, source: 'config', reason: null, updatedAt: null, revision: 0, ...extra,
})
const HOSTS: HostBudgetDto[] = [
  host('local', { kind: 'local', declaredCapacity: null, effectiveLimit: 4 }),
  host('server2', { configuredMaxInFlight: 6, inFlight: 7, source: 'budget', reason: 'Leave room for the nightly run', updatedAt: ago(900),
    revision: 2 }),
]

export const COLUMNS = columnsFixture as BoardColumnDto[]

/** Everything the six tabs ask for. */
export const ORCHESTRATOR_ROUTES: StubRoutes = {
  'GET /api/orchestrator/state': BUSY_STATE,
  'GET /api/orchestrators/keep-six': KEEP_SIX,
  'GET /api/attention': ATTENTION,
  'GET /api/hosts': HOSTS,
  'GET /api/model-availability': AVAILABILITY,
  'GET /api/complexity-chains': chainsAnswer,
  'GET /api/boards': boardsFixture,
  'GET /api/boards/:id/columns': [],
  'GET /api/cards': cardsFixture,
  'GET /api/agent-tasks/pipeline': pipelineFixture,
  'GET /api/agent-tasks/summary': {
    active: tasks.filter((t) => t.status === 'Dispatched' || t.status === 'Working').length,
    blocked: tasks.filter((t) => t.status === 'Blocked').length,
    runs: new Set(tasks.map((t) => t.rootTaskId)).size, totalCostUsd: tasks.reduce((sum, t) => sum + t.costUsd, 0), byStatus: {},
  },
  'GET /api/agent-tasks/:id': agentTaskDetailFixture as unknown as AgentTaskDetailDto,
  'GET /api/agent-tasks': ({ url }) => agentTaskEnvelope(url.searchParams.has('status') ? tasks.filter((t) => isSettled(t.status)) : tasks),
}
