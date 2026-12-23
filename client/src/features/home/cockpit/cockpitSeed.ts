import type { AgentFileContentDto } from '../../../api/review'
import type { AgentSummaryDto } from '../../../api/agents'
import type {
  AgentTaskDetailDto, AgentTaskListEnvelopeDto, AgentTaskPipelineDto, AgentTaskRole, AgentTaskSummaryDto,
} from '../../../api/agentTasks'
import type { AttentionItemDto } from '../../../api/attention'
import type { WorkspaceGitInfo } from '../../../api/filesystem'
import type { HomeTaskItemDto, HomeTasksDto } from '../../../api/homeTasks'
import type { HostBudgetDto, HostStats } from '../../../api/hosts'
import type { StubRoutes } from '../../../stories/support/stubApi'
import { agent, agentRoutes, ago, BOARD_ID, DOCS, HELD, LEAD, NIGHTLY, session, SUSPENDED } from '../../agents/agentsSeed'
import { attentionOf, attentionRoutes } from '../../attention/attentionSeed'
import { blocked, detail, task } from '../../delegations/taskSeed'
import { host } from '../../hosts/hostsFixtures'

// A busy afternoon on payments-api for the cockpit stories: every list below comes from the one JOBS table, so they agree.

const REPO = '/srv/work/payments-api'
const CONSOLE = '/srv/work/web-console'

interface Seeded {
  n: number
  title: string
  group: HomeTaskItemDto['group']
  /** A card's identifier and state; without one the job is a bare task. */
  card?: [identifier: string, state: string]
  reason?: HomeTaskItemDto['humanReason']
  task?: Partial<AgentTaskSummaryDto>
  item?: Partial<HomeTaskItemDto>
  /** What the last check-in on the running task said. */
  now?: string
  detail?: Partial<AgentTaskDetailDto>
}

const run = (minutes: number, extra: Partial<AgentTaskSummaryDto> = {}): Partial<AgentTaskSummaryDto> => ({
  status: 'Working', createdAt: ago(minutes + 1), dispatchedAt: ago(minutes), ...extra,
})
const ended = (minutes: number, took: number, extra: Partial<AgentTaskSummaryDto> = {}): Partial<AgentTaskSummaryDto> => ({
  status: 'Succeeded', createdAt: ago(minutes + took + 1), dispatchedAt: ago(minutes + took), completedAt: ago(minutes), nextCheckAt: null,
  readAt: ago(minutes - 1), ...extra,
})
const waiting = (minutes: number, extra: Partial<AgentTaskSummaryDto> = {}): Partial<AgentTaskSummaryDto> => ({
  status: 'Queued', createdAt: ago(minutes), dispatchedAt: null, agentId: null, agentName: null, agentSessionId: null, costUsd: 0,
  subtreeCostUsd: 0, checkCount: 0, nextCheckAt: null, ...extra,
})

const JOBS: Seeded[] = [
  {
    n: 3, title: 'Write the refund entries for the 14 merchants', group: 'NeedsHuman', reason: 'Question',
    task: run(94, { status: 'Blocked', modelLevel: 'Frontier', escalatedFrom: 'High' }), detail: { blocked: blocked() },
  },
  { n: 21, title: 'Keep the outbox in Postgres or move it to Kafka?', group: 'NeedsHuman', reason: 'Decision',
    card: ['CARD-0417', 'NeedsDecision'],
    item: { importance: 'High', effectiveUrgency: 'Now', urgentSince: ago(300) } },
  { n: 22, title: 'Payout CSV export', group: 'NeedsHuman', reason: 'Review', card: ['CARD-0398', 'Review'],
    task: ended(46, 72, { role: 'Code', modelLevel: 'High', costUsd: 4.02 }) },
  { n: 4, title: 'Split the ledger writer into append and settle', group: 'Running', card: ['CARD-0412', 'InProgress'],
    task: run(38, { role: 'Code', costUsd: 1.87 }), item: { importance: 'High' },
      now: 'Moving Settle into its own class; 9 of 14 callers changed.' },
  { n: 2, title: 'Lock the batch before settling', group: 'Running', task: run(95, { cardIdentifier: 'CARD-0412', costUsd: 2.31 }),
    now: 'Editing src/Ledger/Writer.cs; one test still red.' },
  { n: 5, title: 'Retry webhook deliveries with backoff', group: 'Running', card: ['CARD-0418', 'InProgress'],
    task: run(12, { role: 'TestDesign', modelLevel: 'Frontier', costUsd: 0.64, expectedDurationMinutes: 30 }),
    now: 'Naming the tests for the fifth failure and the clock change.' },
  { n: 6, title: 'Review the retry backoff change', group: 'Running',
    task: run(7, { role: 'Review', agentKind: 'Codex', modelLevel: 'Frontier', runnerId: 'desktop', costUsd: 0.41,
      expectedDurationMinutes: 20 }),
    now: 'Read 6 of 11 files; one finding on the jitter.' },
  { n: 7, title: 'Find out why the nightly ledger tests time out', group: 'Running',
    task: run(52, { role: 'Investigate', agentKind: 'Grok', modelLevel: 'High', costUsd: 1.12, cardIdentifier: null }),
    now: 'Reproduced on server2: the second container never becomes healthy.' },
  { n: 8, title: 'New payout table for the finance team', group: 'Running', card: ['CARD-0088', 'InProgress'],
    task: run(24, { role: 'Code', modelLevel: 'Medium', costUsd: 0.38, repoPath: CONSOLE, workingDirectory: CONSOLE,
      worktreePath: '/srv/work/trees/8' }),
    item: { repoPath: CONSOLE, workingDirectory: CONSOLE }, now: 'Columns and sorting done; filling the empty state.' },
  { n: 23, title: 'Show which merchants were paid twice', group: 'Review', card: ['CARD-0409', 'Review'],
    task: ended(130, 55, { role: 'Review', costUsd: 0.95 }) },
  { n: 9, title: 'Review the batch lock', group: 'Next',
    task: waiting(18, { role: 'Review', agentKind: 'Codex', modelLevel: 'Frontier' }) },
  { n: 10, title: 'Measure how long settling takes under load', group: 'Next', task: waiting(41, { role: 'Test', modelLevel: 'Low' }) },
  { n: 24, title: 'Fill in the currency on old batches', group: 'Next', card: ['CARD-0415', 'Backlog'],
    item: { importance: 'High', rank: 1 } },
  { n: 25, title: 'Rename SettleJob to NightlySettlement', group: 'Next', card: ['CARD-0419', 'Backlog'],
    item: { importance: 'Low', rank: 4 } },
  { n: 11, title: 'Find every caller of Settle', group: 'Done',
    task: ended(64, 40, {
      role: 'Investigate', costUsd: 0.84, readAt: null, deliverablePath: 'docs/investigations/2026-12-21-double-settle.md',
    }),
    detail: { result: 'Three callers, and none of them locks the batch first. The status is read before the transaction opens.' } },
  { n: 12, title: 'Backfill payout currency, first try', group: 'Done', task: ended(31, 41, { status: 'Failed', attempt: 2, costUsd: 1.5 }),
    detail: { failureReason: 'The runner lost its connection to the database after 41 minutes.' } },
  { n: 13, title: 'Bring the nightly tests back to green', group: 'Done',
    task: ended(205, 80, { role: 'Debug', agentKind: 'Codex', costUsd: 2.2 }),
    detail: { result: 'Green again. Two tests shared a port; each now asks for a free one.' } },
  { n: 26, title: 'Webhook signature check', group: 'Done', card: ['CARD-0401', 'Done'], task: ended(260, 66, { costUsd: 3.05 }),
    item: { terminalReason: 'Landed as 41d0e77.' }, detail: { result: 'Landed. Old signatures are refused after 1 January.' } },
]

/** The pool agent that works on job `n`. */
const poolAgent = (n: number) => agent(100 + n, `task-7a5c${n}000`, { workingDirectory: `/srv/work/trees/${n}` })
const isCard = (job: Seeded) => job.card !== undefined
const taskOf = (job: Seeded): AgentTaskSummaryDto | null => job.task
  ? task(job.n, job.title, {
      worktreePath: `/srv/work/trees/${job.n}`, agentId: poolAgent(job.n).id, agentName: poolAgent(job.n).name,
      agentSessionId: session(100 + job.n).id, cardId: isCard(job) ? `card-${job.n}` : null, cardIdentifier: job.card?.[0] ?? null,
      subtreeCostUsd: job.task.costUsd ?? 2.31, ...job.task,
    })
  : null

const TASKS = JOBS.map(taskOf).filter((t) => t !== null)

function itemOf(job: Seeded): HomeTaskItemDto {
  const t = taskOf(job)
  const own = isCard(job) ? null : t
  return {
    key: own ? `task:${own.id}` : `card:card-${job.n}`, source: own ? 'Delegation' : 'Card', id: own ? own.id : `card-${job.n}`,
    identifier: job.card?.[0] ?? t!.id.replaceAll('-', '').slice(0, 8), title: job.title, terminalReason: null, group: job.group,
    state: job.card?.[1] ?? t!.status, humanReason: job.reason ?? null, stage: t?.role ?? null, workflowRunStatus: null,
    importance: isCard(job) ? 'Normal' : null, effectiveUrgency: isCard(job) ? 'Normal' : null, quadrant: null, rank: null,
      urgentSince: null,
    boardId: isCard(job) ? BOARD_ID : null,
    worker: isCard(job) && t
      ? {
          taskId: t.id, shortId: t.id.slice(0, 8), role: t.role, status: t.status, agentKind: t.agentKind, modelLevel: t.modelLevel,
          agentId: t.agentId, agentName: t.agentName, agentSessionId: t.agentSessionId, costUsd: t.costUsd, dispatchedAt: t.dispatchedAt,
          completedAt: t.completedAt, requiredPlatform: 'Any', runnerId: t.runnerId, observedPlatform: 'Linux',
        }
      : null,
    ownerAgentId: null, agentKind: own?.agentKind ?? null, modelLevel: own?.modelLevel ?? null, escalatedFrom: own?.escalatedFrom ?? null,
    role: own?.role ?? null, costUsd: own?.costUsd ?? null, agentId: own?.agentId ?? null, agentName: own?.agentName ?? null,
    agentSessionId: own?.agentSessionId ?? null, readAt: own?.readAt ?? null, deliverablePath: own?.deliverablePath ?? null,
      deliverableRef: null,
    workingDirectory: REPO, repoPath: REPO, worktreePath: null, createdAt: t?.createdAt ?? ago(2_000), startedAt: t?.dispatchedAt ?? null,
    updatedAt: ago(4), completedAt: own?.completedAt ?? (job.group === 'Done' ? ago(260) : null),
    requiredPlatform: 'Any', runnerId: own?.runnerId ?? null, observedPlatform: 'Linux', ...job.item,
  }
}

const LIVE = JOBS.filter((job) => job.group === 'Running' || job.reason === 'Question')
const FULLNESS: Record<number, number> = { 2: 0.84, 3: 0.71, 4: 0.33, 5: 0.12, 6: 0.09, 7: 0.93, 8: 0.21 }

export const COCKPIT_AGENTS: AgentSummaryDto[] = [
  { ...LEAD, workingDirectory: REPO },
  ...LIVE.map((job) => {
    const t = taskOf(job)!
    return {
      ...poolAgent(job.n), kind: t.agentKind, status: 'Running' as const, working: job.group === 'Running' && job.n !== 2,
        modelLevel: t.modelLevel,
      persistentSessionId: t.agentSessionId,
        liveSession: session(100 + job.n, { agentKind: t.agentKind, contextFullness: FULLNESS[job.n] }),
    }
  }),
  ...[HELD, NIGHTLY, SUSPENDED, DOCS].map((a) => ({ ...a, workingDirectory: REPO })),
  agent(9, 'release-watch', {
    details: 'Watches the release pipeline and tells the channel when a deploy is stuck.', workingDirectory: REPO, status: 'Running',
    liveSession: session(9, { contextFullness: 0.28 }), persistentSessionId: session(9).id,
  }),
]

const taskOfJob = (n: number) => TASKS.find((t) => t.title === JOBS.find((job) => job.n === n)!.title)!
const attention = (kind: AttentionItemDto['kind'], severity: AttentionItemDto['severity'], title: string, headline: string, minutes: number,
  extra: Partial<AttentionItemDto>): AttentionItemDto => ({
  kind, severity, title, headline, evidence: '', sinceUtc: ago(minutes), taskId: null, sessionId: null, agentId: null, messageId: null,
  subtreeCostUsd: null, actions: [], ...extra,
})
const ATTENTION = attentionOf([
  attention('BlockedQuestion', 'Critical', taskOfJob(3).title, 'Asked a question 22 minutes ago and is waiting.', 22, {
    taskId: taskOfJob(3).id, evidence: blocked().question, actions: ['Reply'],
  }),
  attention('CardNeedsDecision', 'Critical', 'CARD-0417 Keep the outbox in Postgres or move it to Kafka?',
    'Parked until a person decides.', 48, {
    cardId: 'card-21', boardId: BOARD_ID,
    evidence: 'Kafka adds a broker to run. Postgres keeps the message in the same transaction as the ledger entry, and slows down '
      + 'past 2,000 a second.',
    actions: ['OpenCard'],
  }),
  attention('StandingContinuityDecision', 'Error', HELD.name, 'Three resumes failed; it waits for somebody to choose how it comes back.',
    26, {
    agentId: HELD.id, actions: ['OpenAgent'],
  }),
  attention('PastExpectedIdle', 'Warning', taskOfJob(2).title, 'Expected 60 minutes, now 95, and idle at the prompt.', 12, {
    taskId: taskOfJob(2).id, actions: ['OpenDrawer'],
  }),
  attention('ParkedMessage', 'Error', 'payments-lead', 'A message was tried five times and then given up on.', 35, {
    sessionId: session(1).id, agentId: LEAD.id, evidence: 'Use the staging ledger, not the local one.', actions: ['SendNow'],
  }),
])

const STAGES: AgentTaskRole[] = ['Investigate', 'Plan', 'TestDesign', 'Code', 'Review', 'Debug', 'Test', 'Merge']
const ref = (t: AgentTaskSummaryDto) => ({ taskId: t.id, shortId: t.id.slice(0, 8), title: t.title, card: null })
const PIPELINE: AgentTaskPipelineDto = {
  asOf: ago(0), recommendationsAreAdvisory: true, maxConcurrentTasks: 8, inFlightAgainstCap: 7,
  stages: STAGES.map((role) => {
    const mine = TASKS.filter((t) => t.role === role)
    const running = mine.filter((t) => t.status === 'Working')
    return {
      role, recommendedInFlight: role === 'Code' ? 4 : 2, inFlightCount: running.length, atOrAboveRecommendation: role === 'Code',
      inFlight: running.map((t, i) => ({
        ...ref(t), status: t.status, agentName: t.agentName, dispatchedAt: t.dispatchedAt,
          lastActivityAt: ago(t.title.startsWith('Lock') ? 14 : i),
      })),
      queued: mine.filter((t) => t.status === 'Queued').map((t) => ({
        ...ref(t), createdAt: t.createdAt, queueReason: role === 'Review' ? 'sharedCheckoutLease' as const : 'hostBudget' as const,
        heldBy: role === 'Review' ? [{ taskId: taskOfJob(2).id, shortId: '7a5c2000', title: taskOfJob(2).title }] : [],
      })),
      blocked: mine.filter((t) => t.status === 'Blocked').map((t) => ({ ...ref(t), createdAt: t.createdAt })),
      ready: role === 'Code'
        ? [{
            card: { id: 'card-24', identifier: 'CARD-0415', title: 'Fill in the currency on old batches' }, sourcePlanTaskId: 'plan-24',
            sourcePlanShortId: 'plan24', readySince: ago(70), deliverablePath: 'docs/plans/2026-12-21-old-batch-currency.md',
              deliverableRef: null,
            sourceRole: 'Plan' as const, rank: 1,
          }]
        : [],
    }
  }),
  investigateBacklog: { total: 0, items: [] },
}

const budget = (hostId: string, limit: number, inFlight: number, extra: Partial<HostBudgetDto> = {}): HostBudgetDto => ({
  hostId, kind: hostId === 'desktop' ? 'local' : 'runner', configuredMaxInFlight: limit, declaredCapacity: limit, effectiveLimit: limit,
    inFlight,
  occupiedBreakdown: { sessions: inFlight, pendingLaunch: 0, inFlightMirrors: 0 }, available: true, dispatchEligible: true,
    source: 'Setting',
  reason: null, updatedAt: ago(900), revision: 3, ...extra,
})
const BUDGETS = [
  budget('server2', 6, 6), budget('desktop', 2, 1),
  budget('server3', 4, 0, { available: false, dispatchEligible: false, reason: 'No heartbeat for 40 minutes.' }),
]
const base = host()
const load = (hostId: string, cpuPercent: number, usedGb: number, totalGb: number, builds: [number, number, number]): HostStats => ({
  ...base, hostId, displayName: hostId === 'desktop' ? 'Desktop' : hostId, platform: hostId === 'desktop' ? 'windows' : 'linux',
    observedAt: ago(0),
  current: { ...base.current!, cpuPercent, memoryUsedBytes: usedGb * 1e9, memoryTotalBytes: totalGb * 1e9 },
  antiphon: { ...base.antiphon, buildSlots: { occupied: builds[0], budget: builds[1], waiters: builds[2], availableMb: 9_000 } },
})
const STATS: HostStats[] = [
  load('server2', 78, 51, 64, [2, 2, 1]), load('desktop', 31, 14, 32, [0, 1, 0]),
  { ...base, hostId: 'server3', displayName: 'server3', platform: 'linux', state: 'offline', reason: 'No heartbeat for 40 minutes.',
    current: null },
]

function detailOf(id: string): AgentTaskDetailDto {
  const t = TASKS.find((entry) => entry.id === id) ?? TASKS[0]
  const job = JOBS.find((entry) => entry.title === t.title)!
  const event = (type: AgentTaskDetailDto['events'][number]['type'], minutes: number, text: string) =>
    ({ type, modelLevel: null, detail: text, at: ago(minutes) })
  return detail(t, {
    events: [
      event('Created', 96, 'Asked for by payments-lead.'), event('Dispatched', 95, `Started on ${t.runnerId}.`),
      ...(job.now ? [event('Check', 20, 'Reading the callers.'), event('Check', 4, job.now)] : []),
      ...(t.status === 'Blocked' ? [event('Blocked', 22, 'Asked a question.')] : []),
    ],
    ...(job.n === 2 && {
      goal: 'Lock the batch row before its status is read, so a batch can only be settled once.\n'
        + 'Add a test that settles the same batch twice at once.',
    }),
    ...job.detail,
  })
}

const GIT: WorkspaceGitInfo[] = [
  { path: REPO, isGitRepository: true, repoRoot: REPO, branch: 'main', isWorktree: false },
  { path: CONSOLE, isGitRepository: true, repoRoot: CONSOLE, branch: 'main', isWorktree: false },
  ...JOBS.map((job) => ({
    path: `/srv/work/trees/${job.n}`, isGitRepository: true, repoRoot: job.n === 8 ? CONSOLE : REPO, branch: `task/${job.n}-ledger`,
      isWorktree: true,
  })),
]

export const keyOfJob = (n: number) => itemOf(JOBS.find((job) => job.n === n)!).key

const README = '# Settling\n\nThe ledger pays each merchant once per batch.\n\n## How a batch is settled\n\nA batch is settled every night.\n\n'
  + '1. Read the batch.\n2. Post one ledger entry per merchant.\n3. Mark the batch as settled.\n'
const LOCKED = 'A batch is settled every night. Its row is locked first, so a second run waits and then finds it settled.'

const OWN: StubRoutes = {
  'GET /api/home/tasks': { generatedAt: ago(0), items: JOBS.map(itemOf) } satisfies HomeTasksDto,
  'GET /api/agent-tasks': { scope: null, items: TASKS,
    excluded: { total: 0, unscoped: 0, byProject: [] } } satisfies AgentTaskListEnvelopeDto,
  'GET /api/agent-tasks/pipeline': PIPELINE,
  'GET /api/agent-tasks/summary': { active: 9, blocked: 1, runs: 4, totalCostUsd: 31.4, byStatus: { Working: 6, Blocked: 1, Queued: 2 } },
  'GET /api/agent-tasks/:id': ({ params }) => detailOf(params.id),
  'POST /api/agent-tasks/:id/read': {},
  'GET /api/changes/links': ({ url }) => url.searchParams.get('taskId') === taskOfJob(4).id
    ? [{ repo: 'lumen/payments-api', prNumber: 412, url: 'https://github.com/lumen/payments-api/pull/412', runId: 'r1', stage: 'review',
      status: null }]
    : [],
  'GET /api/agents/:id/files/content': ({ url }) => ({
    path: url.searchParams.get('path')!, rev: url.searchParams.get('rev') as 'head' | 'work', truncated: false, missing: false, isBinary: false,
    text: url.searchParams.get('rev') === 'head' ? README : README.replace('A batch is settled every night.', LOCKED),
  }) satisfies AgentFileContentDto,
  'GET /api/agents/:id/review/sections': [],
  'GET /api/filesystem/workspaces': GIT,
  'GET /api/filesystem/worktrees': { path: REPO, isGitRepository: true, repoRoot: REPO, worktrees: [] },
  'GET /api/hosts': BUDGETS,
  'GET /api/hosts/stats': STATS,
  'GET /api/plans': { root: REPO, rootResolved: true, generatedAt: ago(0), plans: [] },
  'GET /api/model-availability': { holds: [], available: [] },
}

// The first matching key answers, so OWN leads; it is repeated last so its answers also win over the shared ones.
export const COCKPIT_ROUTES: StubRoutes = { ...OWN, ...attentionRoutes(ATTENTION), ...agentRoutes(COCKPIT_AGENTS), ...OWN }
