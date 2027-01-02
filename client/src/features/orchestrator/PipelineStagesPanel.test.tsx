import { HttpResponse, http } from 'msw'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { agentTaskKeys } from '../../api/agentTasks'
import type {
  AgentTaskDetailDto,
  AgentTaskPipelineBlockedDto,
  AgentTaskPipelineDto,
  AgentTaskPipelineInFlightDto,
  AgentTaskPipelineQueuedDto,
  AgentTaskPipelineReadyDto,
  AgentTaskPipelineStageDto,
  AgentTaskRole,
  AgentTaskSummaryDto,
} from '../../api/agentTasks'
import type { SessionRunnerCatalogueEntry } from '../../api/sessionRunners'
import { renderWithProviders, screen, settleQueries, userEvent, waitFor } from '../../test/utils'
import { server } from '../../test/mocks/server'
import { PipelineStagesPanel } from './PipelineStagesPanel'

vi.mock('@mantine/notifications', () => ({ notifications: { show: vi.fn() } }))

const NOW = Date.parse('2026-02-03T09:14:00Z')
const FLY_ID = 'aaaaaaaa-0000-0000-0000-000000000001'

const ROLES: AgentTaskRole[] = [
  'Custom',
  'Plan',
  'Code',
  'Review',
  'Debug',
  'Coverage',
  'Docs',
  'Commit',
  'Test',
  'Deploy',
  'Merge',
  'Investigate',
  'TestDesign',
  'Mutation',
]

function stage(overrides: Partial<AgentTaskPipelineStageDto> = {}): AgentTaskPipelineStageDto {
  return {
    role: 'Code',
    recommendedInFlight: 1,
    inFlightCount: 0,
    atOrAboveRecommendation: false,
    inFlight: [],
    queued: [],
    blocked: [],
    ready: [],
    routingPin: null,
    ...overrides,
  }
}

function inFlight(overrides: Partial<AgentTaskPipelineInFlightDto> = {}): AgentTaskPipelineInFlightDto {
  return {
    taskId: FLY_ID,
    shortId: 'aaaaaaaa',
    title: 'Plan CARD-0301 (phone-friendly view)',
    status: 'Working',
    card: { id: 'card-301', identifier: 'CARD-0301', title: 'Phone-friendly pipeline-stage view' },
    agentName: 'task-fly',
    dispatchedAt: '2026-02-03T09:10:00Z',
    lastActivityAt: '2026-02-03T09:12:00Z',
    agentKind: 'Grok',
    modelLevel: 'Frontier',
    workspace: 'Worktree',
    ...overrides,
  }
}

function queued(overrides: Partial<AgentTaskPipelineQueuedDto> = {}): AgentTaskPipelineQueuedDto {
  return {
    taskId: 'bbbbbbbb-0000-0000-0000-000000000002',
    shortId: 'bbbbbbbb',
    title: 'queued behind the checkout',
    card: { id: 'card-239', identifier: 'CARD-0239', title: 'Land queue not restart-safe' },
    createdAt: '2026-02-03T08:50:00Z',
    queueReason: 'sharedCheckoutLease',
    heldBy: [{ taskId: FLY_ID, shortId: 'aaaaaaaa', title: 'CARD-0288 lease holder' }],
    agentKind: 'ClaudeCode',
    modelLevel: 'Medium',
    workspace: 'Shared',
    ...overrides,
  }
}

function blocked(overrides: Partial<AgentTaskPipelineBlockedDto> = {}): AgentTaskPipelineBlockedDto {
  return {
    taskId: 'cccccccc-0000-0000-0000-000000000003',
    shortId: 'cccccccc',
    title: 'blocked deploy',
    card: { id: 'card-32', identifier: 'CARD-0032', title: 'Deploy pipeline: land-to-master' },
    createdAt: '2026-02-03T08:55:00Z',
    agentKind: 'ClaudeCode',
    modelLevel: 'Medium',
    routingExhausted: false,
    ...overrides,
  }
}

function ready(overrides: Partial<AgentTaskPipelineReadyDto> = {}): AgentTaskPipelineReadyDto {
  return {
    card: { id: 'card-31', identifier: 'CARD-0031', title: 'Project status view' },
    sourcePlanTaskId: 'dddddddd-0000-0000-0000-000000000004',
    sourcePlanShortId: 'dddddddd',
    readySince: '2026-02-03T06:14:00Z',
    deliverablePath: 'docs/superpowers/plans/example.md',
    deliverableRef: 'abc',
    routingPin: null,
    sourceRole: 'Plan',
    handoff: null,
    rank: 7,
    ...overrides,
  }
}

function liveDto(): AgentTaskPipelineDto {
  const filled: Partial<Record<AgentTaskRole, AgentTaskPipelineStageDto>> = {
    Plan: stage({
      role: 'Plan',
      inFlightCount: 1,
      atOrAboveRecommendation: true,
      inFlight: [inFlight()],
    }),
    Code: stage({
      role: 'Code',
      routingPin: {
        id: 'pin-1',
        cardId: null,
        cardIdentifier: null,
        role: 'Code',
        provenance: 'Human',
        strength: 'Required',
        agentKind: 'Grok',
        modelLevel: 'Frontier',
        notBefore: null,
        reason: 'execute with grok',
      },
      queued: [queued()],
      ready: [ready()],
    }),
    Deploy: stage({ role: 'Deploy', blocked: [blocked()] }),
  }
  return {
    asOf: '2026-02-03T09:14:00Z',
    recommendationsAreAdvisory: true,
    maxConcurrentTasks: 6,
    inFlightAgainstCap: 1,
    stages: ROLES.map((role) => filled[role] ?? stage({ role, recommendedInFlight: role === 'Custom' ? null : 1 })),
    investigateBacklog: { total: 0, items: [] },
  }
}

function runner(runnerId: string): SessionRunnerCatalogueEntry {
  return {
    runnerId, displayName: runnerId, platform: 'linux', platformObservedAt: null,
    available: true, dispatchEligible: true, unavailableReason: null, capacity: 2, occupied: 0,
    capacityKind: 'sessions', capacityObservedAt: null, stale: false, features: [],
  }
}

function emptyDto(): AgentTaskPipelineDto {
  const live = liveDto()
  return {
    ...live,
    inFlightAgainstCap: 0,
    stages: live.stages.map((item) => ({
      ...item,
      inFlightCount: 0,
      atOrAboveRecommendation: false,
      inFlight: [],
      queued: [],
      blocked: [],
      ready: [],
    })),
  }
}

const candidates = Array.from({ length: 5 }, (_, i) => ({
  cardId: `candidate-${i + 1}`,
  boardId: i === 1 ? 'board-b' : 'board-a',
  identifier: i === 1 ? 'CARD-0001' : `CARD-${String(i + 1).padStart(4, '0')}`,
  title: `Candidate ${i + 1}`,
  rank: i + 4,
  position: i + 1,
}))

function candidateDto(): AgentTaskPipelineDto {
  return { ...emptyDto(), investigateBacklog: { total: 7, items: candidates } }
}

function summary(overrides: Partial<AgentTaskSummaryDto> = {}): AgentTaskSummaryDto {
  return {
    id: FLY_ID,
    rootTaskId: FLY_ID,
    parentTaskId: null,
    depth: 0,
    title: 'Phone-friendly pipeline-stage view',
    kind: 'Worker',
    role: 'Plan',
    agentKind: 'Grok',
    modelLevel: 'Frontier',
    escalatedFrom: null,
    status: 'Working',
    workspace: 'Worktree',
    workingDirectory: 'C:/src/antiphon',
    repoPath: 'C:/src/antiphon',
    worktreePath: null,
    worktreeBranch: null,
    scope: null,
    agentId: 'agent-1',
    agentName: 'task-fly',
    agentSessionId: 'session-1',
    attempt: 1,
    createdAt: '2026-02-03T09:00:00Z',
    dispatchedAt: '2026-02-03T09:10:00Z',
    completedAt: null,
    recoveredAt: null,
    tokensIn: 0,
    cacheReadTokens: 0,
    cacheCreationTokens: 0,
    tokensOut: 0,
    costUsd: 0,
    costPricingVersion: 2,
    subtreeCostUsd: 0,
    childCount: 0,
    expectedDurationMinutes: 30,
    nextCheckAt: null,
    checkCount: 0,
    ...overrides,
  }
}

function detail(): AgentTaskDetailDto {
  return {
    summary: summary(),
    goal: 'Build the phone stage glance.',
    result: null,
    resultFilePath: null,
    failureReason: null,
    mergeTargetRef: null,
    events: [{ type: 'Created', modelLevel: 'Frontier', detail: 'Created.', at: '2026-02-03T09:00:00Z' }],
  }
}

function servePipeline(body: AgentTaskPipelineDto | 'pending' | 500) {
  if (body === 'pending') {
    server.use(http.get('/api/agent-tasks/pipeline', async () => await new Promise<Response>(() => {})))
    return
  }
  if (body === 500) {
    server.use(http.get('/api/agent-tasks/pipeline', () => new HttpResponse(null, { status: 500 })))
    return
  }
  server.use(
    http.get('/api/agent-tasks/pipeline', () => HttpResponse.json(body)),
    http.get('/api/agent-tasks/:id', ({ params }) => {
      if (params.id === FLY_ID) return HttpResponse.json(detail())
      return new HttpResponse(null, { status: 404 })
    }),
  )
}

describe('PipelineStagesPanel', () => {
  beforeEach(() => {
    vi.spyOn(Date, 'now').mockReturnValue(NOW)
  })

  afterEach(() => {
    vi.restoreAllMocks()
    window.history.pushState({}, '', '/')
  })

  it('shows a silent runner and the age of the last answer in the pipeline strip', async () => {
    const offline = { available: false, dispatchEligible: false, stale: true, unavailableReason: 'unreachable' }
    servePipeline({
      ...emptyDto(),
      runners: [
        { ...runner('Desktop'), ...offline, platformObservedAt: '2026-02-03T09:13:43Z' },
        { ...runner('cold'), ...offline },
        runner('healthy'),
      ],
    })
    const { queryClient } = renderWithProviders(<PipelineStagesPanel />)
    await settleQueries(queryClient)
    const strip = screen.getByTestId('pipeline-strip')
    expect(strip).toHaveTextContent('Desktop unreachable · last seen 17s ago')
    expect(strip).toHaveTextContent('cold unreachable · no observation yet')
    expect(strip).not.toHaveTextContent('healthy')
  })

  it('C2440 shows pool counts and warns only for the degraded runner', async () => {
    const dto = {
      ...liveDto(),
      runners: [
        { ...runner('pool-east'), workspaceSlotPool: { openQuarantines: 5, maxQuarantinedDirectories: 4, degraded: true } },
        { ...runner('pool-west'), workspaceSlotPool: { openQuarantines: 4, maxQuarantinedDirectories: 4, degraded: false } },
        runner('pool-legacy'),
      ],
    }
    servePipeline(dto)
    const { queryClient } = renderWithProviders(<PipelineStagesPanel />)
    await settleQueries(queryClient)

    expect(screen.getByTestId('pipeline-strip')).toHaveTextContent('1 of 6 slots')
    expect(screen.getByText(/pool-east/)).toHaveTextContent(
      'Workspace pool degraded · 5 open quarantines, limit 4 · new slot leases blocked',
    )
    expect(screen.getByText(/pool-east/)).not.toHaveTextContent(/disk|floor|shortfall|estimate|\d B/i)
    const healthy = screen.getByText(/pool-west/)
    expect(healthy).toHaveTextContent('4 open quarantines, limit 4')
    expect(healthy).not.toHaveTextContent(/degraded|blocked/i)
    expect(screen.queryByText(/pool-legacy/)).not.toBeInTheDocument()
  })

  it('C2440 keeps the pool warning visible in an empty pipeline', async () => {
    const dto = {
      ...emptyDto(),
      runners: [
        { ...runner('pool-north'), workspaceSlotPool: { openQuarantines: 3, maxQuarantinedDirectories: 1, degraded: true } },
      ],
    }
    servePipeline(dto)
    const { queryClient } = renderWithProviders(<PipelineStagesPanel />)
    await settleQueries(queryClient)

    expect(screen.getByTestId('pipeline-empty')).toHaveTextContent('Nothing in the pipeline.')
    expect(screen.getByText(/pool-north/)).toHaveTextContent(
      'Workspace pool degraded · 3 open quarantines, limit 1 · new slot leases blocked',
    )
  })

  it('C2679 shows and clears the disk floor warning', async () => {
    const counts = { openQuarantines: 8, maxQuarantinedDirectories: 100 }
    const breach = {
      ...counts, degraded: true, reason: 'disk_floor' as const,
      freeBytes: 89_638_514_688, floorBytes: 96_801_251_737, shortfallBytes: 7_162_737_049,
    }
    const incident = { ...breach, quarantinedBytes: 226_172_184_504 }
    const recovered = {
      ...counts, degraded: false, quarantinedBytes: 226_172_184_504,
      freeBytes: 96_801_251_737, floorBytes: 96_801_251_737,
    }
    function serve(workspaceSlotPool: NonNullable<SessionRunnerCatalogueEntry['workspaceSlotPool']>) {
      servePipeline({ ...emptyDto(), runners: [{ ...runner('pool-east'), workspaceSlotPool }] })
    }
    serve(incident)
    const { queryClient } = renderWithProviders(<PipelineStagesPanel />)
    await settleQueries(queryClient)

    const row = () => screen.getByText(/pool-east/).textContent?.replace(/(?<=\d),(?=\d)/g, '')
    async function refresh() {
      await Promise.all([
        queryClient.refetchQueries({ queryKey: agentTaskKeys.pipeline(), exact: true }),
        settleQueries(queryClient),
      ])
    }

    expect(screen.getByTestId('pipeline-empty')).toHaveTextContent('Nothing in the pipeline.')
    const warning = row()
    expect(warning).toContain('below disk floor')
    expect(warning).toContain('Workspace pool degraded')
    expect(warning).toContain('new slot leases blocked')
    expect(warning).toContain('8 open quarantines, limit 100')
    expect(warning).toContain('free 89638514688 B')
    expect(warning).toContain('floor 96801251737 B')
    expect(warning).toContain('shortfall 7162737049 B')
    expect(warning).toContain('estimated quarantine size 226172184504 B')

    serve(breach)
    await refresh()
    expect(row()).toContain('shortfall 7162737049 B')
    expect(row()).not.toMatch(/estimate|226172184504|\b0 B/i)

    serve(recovered)
    await refresh()
    expect(row()).toContain('8 open quarantines, limit 100')
    expect(row()).not.toMatch(/degraded|blocked|below disk floor|shortfall|7162737049/i)
  })

  it('C470 shows mutation ready running and cap', async () => {
    const dto = liveDto()
    dto.stages = dto.stages.map((item) => item.role === 'Mutation'
      ? stage({ role: 'Mutation', inFlight: [inFlight({ taskId: 'mutation-task' })], inFlightCount: 1,
        ready: [ready({ sourceRole: 'Code' })] }) : item)
    servePipeline(dto)
    renderWithProviders(<PipelineStagesPanel />)
    const row = await screen.findByTestId('pipeline-stage-Mutation')
    expect(row).toHaveTextContent('Mutation')
    expect(row).toHaveTextContent('1')
    expect(row).toHaveTextContent('ready')
  })

  it('renders the strip, shown stages, idle line, and a row of each kind', async () => {
    servePipeline(liveDto())
    renderWithProviders(<PipelineStagesPanel />)

    expect(await screen.findByTestId('pipeline-strip')).toHaveTextContent('1 of 6 slots')
    expect(screen.getByTestId('pipeline-strip')).toHaveTextContent('as of')
    expect(screen.getByTestId('pipeline-stage-Plan')).toHaveTextContent('Plan')
    expect(screen.getByTestId('pipeline-stage-Code')).toHaveTextContent('Execute')
    expect(screen.getByTestId('pipeline-stage-Code')).toHaveTextContent('pin: grok-4.7')
    expect(screen.getByTestId('pipeline-stage-Deploy')).toHaveTextContent('Deploy')
    expect(screen.queryByTestId('pipeline-stage-Review')).not.toBeInTheDocument()
    expect(screen.getByTestId('pipeline-idle')).toHaveTextContent('11 idle stages')

    const fly = screen.getByTestId(`pipeline-row-${FLY_ID}`)
    expect(fly).toHaveTextContent('#301')
    expect(fly).toHaveTextContent('Phone-friendly pipeline-stage view')
    expect(fly).toHaveTextContent('grok-4.7 4m')
    expect(fly).toHaveAttribute('aria-label', 'Open #301 — running')

    const queuedRow = screen.getByTestId('pipeline-row-bbbbbbbb-0000-0000-0000-000000000002')
    expect(queuedRow).toHaveTextContent('behind #288')
    expect(queuedRow).toHaveAttribute('aria-label', 'Open #239 — queued')

    const blockedRow = screen.getByTestId('pipeline-row-cccccccc-0000-0000-0000-000000000003')
    expect(blockedRow).toHaveTextContent('blocked')
    expect(blockedRow).toHaveAttribute('aria-label', 'Open #32 — blocked')

    const readyRow = screen.getByTestId('pipeline-row-ready:card-31')
    expect(readyRow).toHaveTextContent('ready 3h')
    expect(readyRow).toHaveAttribute('aria-label', 'Open #31 — ready')
    expect(readyRow).toHaveAttribute(
      'href',
      `/plans?${new URLSearchParams({
        file: 'docs/superpowers/plans/example.md',
        ref: 'abc',
        task: 'dddddddd-0000-0000-0000-000000000004',
      }).toString()}`,
    )
  })

  it('a task row tap writes ?task= and opens the drawer', async () => {
    servePipeline(liveDto())
    renderWithProviders(<PipelineStagesPanel />)
    await screen.findByTestId(`pipeline-row-${FLY_ID}`)

    await userEvent.click(screen.getByTestId(`pipeline-row-${FLY_ID}`))

    await waitFor(() => expect(new URLSearchParams(window.location.search).get('task')).toBe(FLY_ID))
    expect(await screen.findByText('Build the phone stage glance.')).toBeInTheDocument()
  })

  it('a 500 shows the retrying sentence', async () => {
    servePipeline(500)
    renderWithProviders(<PipelineStagesPanel />)
    expect(await screen.findByText("Couldn't load the pipeline — retrying.")).toBeInTheDocument()
  })

  it('an empty fleet shows pipeline-empty', async () => {
    servePipeline(emptyDto())
    renderWithProviders(<PipelineStagesPanel />)
    expect(await screen.findByTestId('pipeline-empty')).toHaveTextContent('Nothing in the pipeline.')
    expect(screen.getByTestId('pipeline-strip')).toHaveTextContent('0 of 6 slots')
    expect(screen.queryByTestId('pipeline-idle')).not.toBeInTheDocument()
  })

  it('renders a ready row on Plan, not only Execute', async () => {
    const dto = emptyDto()
    dto.stages = dto.stages.map((item) =>
      item.role === 'Plan'
        ? {
            ...item,
            ready: [
              ready({
                sourceRole: 'Investigate',
                handoff: 'root cause confirmed',
                deliverablePath: 'docs/investigations/example.md',
              }),
            ],
          }
        : item,
    )
    servePipeline(dto)
    renderWithProviders(<PipelineStagesPanel />)
    expect(await screen.findByTestId('pipeline-stage-Plan')).toHaveTextContent('1 ready')
    const readyRow = screen.getByTestId('pipeline-row-ready:card-31')
    expect(readyRow).toHaveTextContent('ready 3h')
    expect(readyRow).toHaveAttribute('aria-label', 'Open #31 — ready')
    expect(screen.queryByTestId('pipeline-stage-Code')).not.toBeInTheDocument()
  })

  it('C557 candidate only panel shows top five and total', async () => {
    servePipeline(candidateDto())
    renderWithProviders(<PipelineStagesPanel />)
    const investigate = await screen.findByTestId('pipeline-stage-Investigate')
    expect(investigate).toHaveTextContent('Backlog candidates')
    expect(investigate).toHaveTextContent('7 total · top 5')
    expect(investigate).toHaveTextContent('Ranked by card priority; dispatch is a decision')
    expect(screen.queryByTestId('pipeline-empty')).not.toBeInTheDocument()
    expect(candidates.map((candidate) => screen.getByTestId(`pipeline-row-candidate:${candidate.cardId}`).textContent))
      .toEqual(candidates.map((candidate) => expect.stringContaining(`rank ${candidate.rank}`)))
    expect(screen.getByTestId('pipeline-idle')).toHaveTextContent('13 idle stages')
  })

  it('C557 candidate links are board scoped', async () => {
    servePipeline(candidateDto())
    renderWithProviders(<PipelineStagesPanel />)
    const first = await screen.findByTestId('pipeline-row-candidate:candidate-1')
    const second = screen.getByTestId('pipeline-row-candidate:candidate-2')
    expect(first).toHaveAttribute('href', '/boards/board-a?card=candidate-1')
    expect(second).toHaveAttribute('href', '/boards/board-b?card=candidate-2')
    await userEvent.click(second)
    await waitFor(() => expect(window.location.pathname + window.location.search)
      .toBe('/boards/board-b?card=candidate-2'))
    expect(window.location.search).not.toContain('task=')
  })

  it('C557 combined glance keeps candidates and formal work separate', async () => {
    const dto = liveDto()
    dto.investigateBacklog = { total: 7, items: candidates }
    dto.stages = dto.stages.map((item) => item.role === 'Investigate'
      ? stage({ role: 'Investigate', ready: [ready({ card: { id: 'formal', identifier: 'CARD-9000', title: 'Formal ready' } })] })
      : item.role === 'Mutation'
        ? stage({ role: 'Mutation', blocked: [blocked({ taskId: 'mutation-block' })] })
        : item)
    let pipelineRequests = 0
    let backlogRequests = 0
    server.use(
      http.get('/api/agent-tasks/pipeline', () => { pipelineRequests++; return HttpResponse.json(dto) }),
      http.get('/api/cards', () => { backlogRequests++; return HttpResponse.json([]) }),
    )
    renderWithProviders(<PipelineStagesPanel />)
    const investigate = await screen.findByTestId('pipeline-stage-Investigate')
    expect(investigate).toHaveTextContent('Backlog candidates')
    expect(investigate).toHaveTextContent('1 ready')
    expect(screen.getByTestId('pipeline-row-ready:formal')).toHaveAttribute('href', expect.stringContaining('/plans?'))
    expect(screen.getByTestId('pipeline-stage-Plan')).toBeInTheDocument()
    expect(screen.getByTestId('pipeline-stage-Code')).toHaveTextContent('1 queued · 1 ready')
    expect(screen.getByTestId('pipeline-stage-Mutation')).toHaveTextContent('1 blocked')
    expect(screen.getByTestId('pipeline-strip')).toHaveTextContent('1 of 6 slots')
    expect(pipelineRequests).toBe(1)
    expect(backlogRequests).toBe(0)
  })

  it('C557 zero candidates preserves empty idle and error states', async () => {
    servePipeline(emptyDto())
    const view = renderWithProviders(<PipelineStagesPanel />)
    expect(await screen.findByTestId('pipeline-empty')).toHaveTextContent('Nothing in the pipeline.')
    view.unmount()
    servePipeline(liveDto())
    const withTasks = renderWithProviders(<PipelineStagesPanel />)
    expect(await screen.findByTestId('pipeline-stage-Code')).toBeInTheDocument()
    expect(screen.queryByText('Backlog candidates')).not.toBeInTheDocument()
    withTasks.unmount()
    servePipeline(500)
    renderWithProviders(<PipelineStagesPanel />)
    expect(await screen.findByText("Couldn't load the pipeline — retrying.")).toBeInTheDocument()
    expect(screen.queryByText('0 total')).not.toBeInTheDocument()
  })
})
