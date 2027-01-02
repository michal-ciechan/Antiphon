import { HttpResponse, http } from 'msw'
import { beforeEach, describe, expect, it } from 'vitest'
import type { AgentTaskSummaryDto } from '../../api/agentTasks'
import { agentTaskEnvelope } from '../../test/agentTaskEnvelope'
import { renderWithProviders, screen, waitFor } from '../../test/utils'
import { server } from '../../test/mocks/server'
import { AWAY_LAST_SEEN_KEY } from './awayDelta'
import { MobileHomePage } from './MobileHomePage'
import { formatClockTime } from './workLineFormat'

beforeEach(() => window.localStorage.clear())

function task(overrides: Record<string, unknown> = {}) {
  return {
    id: '11111111-0000-0000-0000-000000000001',
    rootTaskId: '11111111-0000-0000-0000-000000000001',
    parentTaskId: null,
    depth: 0,
    title: 'CARD-0056 - launch leak - slices 3+4',
    kind: 'Worker',
    role: 'Code',
    modelLevel: 'High',
    escalatedFrom: null,
    status: 'Working',
    workspace: 'Shared',
    workingDirectory: 'C:\\src\\antiphon',
    repoPath: null,
    worktreePath: null,
    worktreeBranch: null,
    scope: null,
    agentId: null,
    agentName: null,
    agentSessionId: null,
    attempt: 1,
    createdAt: '2026-08-17T10:00:00Z',
    dispatchedAt: '2026-08-17T10:00:05Z',
    completedAt: null,
    tokensIn: 0,
    cacheReadTokens: 0,
    cacheCreationTokens: 0,
    tokensOut: 0,
    costUsd: 1.12,
    costPricingVersion: 2,
    subtreeCostUsd: 1.12,
    childCount: 0,
    expectedDurationMinutes: 30,
    nextCheckAt: '2026-08-17T13:02:00Z',
    checkCount: 1,
    ...overrides,
  }
}

function card(overrides: Record<string, unknown> = {}) {
  return {
    id: 'c1',
    boardId: 'b1',
    boardColumnId: 'col1',
    ownerSessionId: null,
    currentWorktreeId: null,
    assignedAgentId: null,
    assignedAgentName: null,
    agentQueuePosition: null,
    activeWorkflowRunId: null,
    workflowRunStatus: null,
    currentWorkflowStageName: null,
    identifier: 'CARD-0067',
    title: 'reply durability',
    description: '',
    importance: 'Critical', effectiveUrgency: 'Normal', quadrant: 'Schedule', rank: 4, urgentSince: null,
    labels: [],
    status: 'Done',
    concurrencyToken: 'ct',
    createdAt: '2026-08-16T08:00:00Z',
    updatedAt: '2026-08-17T10:00:00Z',
    startedAt: null,
    completedAt: null,
    terminalReason: null,
    sessions: [],
    revisionCount: 1,
    archivedAt: null,
    archivedReason: null,
    archivedBy: null,
    ...overrides,
  }
}

function seed({
  tasks = [] as unknown[],
  cards = [] as unknown[],
  plans = [] as unknown[],
}: {
  tasks?: unknown[]
  cards?: unknown[]
  plans?: unknown[]
} = {}) {
  server.use(
    http.get('/api/plans', () =>
      HttpResponse.json({
        root: 'C:/src/Antiphon',
        rootResolved: true,
        generatedAt: '2026-08-17T10:00:00Z',
        plans,
      }),
    ),
    http.get('/api/agent-tasks', () => HttpResponse.json(agentTaskEnvelope(tasks as AgentTaskSummaryDto[]))),
    http.get('/api/cards', () => HttpResponse.json({ cards, truncated: false })),
  )
}

describe('MobileHomePage', () => {
  it('uses the filtered card list instead of fetching board details', async () => {
    let requestedSince: string | null = null
    let boardDetailRequests = 0
    seed({ cards: [card()] })
    server.use(
      http.get('/api/cards', ({ request }) => {
        requestedSince = new URL(request.url).searchParams.get('updatedSince')
        return HttpResponse.json({ cards: [card()], truncated: false })
      }),
      http.get('/api/boards/:id', () => {
        boardDetailRequests++
        return HttpResponse.json({})
      }),
    )

    renderWithProviders(<MobileHomePage needsMe={<p>What needs you</p>} />)

    await waitFor(() => expect(requestedSince).toBeTruthy())
    expect(boardDetailRequests).toBe(0)
  })

  it('renders its shell and per-band skeletons while the tasks are pending', () => {
    seed()
    server.use(
      http.get('/api/agent-tasks', async () => await new Promise<Response>(() => {})),
    )

    renderWithProviders(<MobileHomePage needsMe={<p>What needs you</p>} />)

    expect(screen.getByTestId('mobile-home')).toBeInTheDocument()
    expect(screen.getByText('What needs you')).toBeInTheDocument()
    expect(screen.getByTestId('in-motion-skeleton')).toBeInTheDocument()
    expect(screen.getByTestId('away-skeleton')).toBeInTheDocument()
    expect(screen.getByText('In motion')).toBeInTheDocument()
    expect(screen.getByText('While you were away')).toBeInTheDocument()
  })

  it('puts what needs you first, then the running work', async () => {
    seed({ tasks: [task({}), task({ id: 'spent', title: 'Sweep the logs', nextCheckAt: null, checkCount: 3 })] })
    renderWithProviders(<MobileHomePage needsMe={<p>What needs you</p>} />)

    expect(await screen.findByText('#56 launch leak - slices 3+4 · opus')).toBeInTheDocument()
    expect(screen.getByText('checks spent · $1.12')).toBeInTheDocument()
    const text = screen.getByTestId('mobile-home').textContent ?? ''
    expect(text.indexOf('What needs you')).toBeLessThan(text.indexOf('In motion'))
  })

  it('leaves the running work out where the first band already lists it', async () => {
    seed({ tasks: [task({})] })
    renderWithProviders(<MobileHomePage needsMe={<p>What needs you</p>} inMotion={false} />)

    expect(await screen.findByText(/^While you were away/)).toBeInTheDocument()
    expect(screen.queryByText(/In motion/)).not.toBeInTheDocument()
  })

  // Without the window the server sends every task there ever was (CARD-2940: 29 MB, every 15 seconds).
  it('asks for running tasks and for what settled since the last visit, not for the whole history', async () => {
    const lastSeen = new Date(Date.now() - 90 * 60_000).toISOString()
    window.localStorage.setItem(AWAY_LAST_SEEN_KEY, lastSeen)
    const asked: (string | null)[] = []
    seed()
    server.use(
      http.get('/api/agent-tasks', ({ request }) => {
        asked.push(new URL(request.url).searchParams.get('since'))
        return HttpResponse.json(agentTaskEnvelope([]))
      }),
    )
    renderWithProviders(<MobileHomePage needsMe={<p>What needs you</p>} />)

    await screen.findByText(/^While you were away/)
    expect(asked).toEqual([lastSeen])
  })

  it('the away band leads with what finished, quoting the report’s own first line', async () => {
    const minutesAgo = (minutes: number) => new Date(Date.now() - minutes * 60_000).toISOString()
    const lastSeen = minutesAgo(90)
    window.localStorage.setItem(AWAY_LAST_SEEN_KEY, lastSeen)
    seed({
      tasks: [
        task({}),
        task({
          id: 't-settled',
          title: 'CARD-0067 - reply durability',
          status: 'Succeeded',
          completedAt: minutesAgo(30),
          costUsd: 0.5,
          nextCheckAt: null,
          checkCount: 0,
        }),
        task({
          id: 't-old',
          title: 'settled before the window',
          status: 'Succeeded',
          completedAt: minutesAgo(240),
          nextCheckAt: null,
          checkCount: 0,
        }),
      ],
    })
    server.use(
      http.get('/api/agent-tasks/t-settled', () =>
        HttpResponse.json({
          summary: task({ id: 't-settled' }),
          goal: 'make the reply route durable',
          result: 'Landed the route; 6 tests green.\nLong detail follows.',
          resultFilePath: null,
          failureReason: null,
          mergeTargetRef: null,
          events: [],
        }),
      ),
    )
    renderWithProviders(<MobileHomePage needsMe={<p>What needs you</p>} />)

    expect(
      await screen.findByText('#67 reply durability — finished — Landed the route; 6 tests green.'),
    ).toBeInTheDocument()
    expect(
      screen.getByText(`While you were away · since ${formatClockTime(lastSeen)}`),
    ).toBeInTheDocument()
    // Settled-before-the-window work stays out; the spend line counts only what settled inside it.
    expect(screen.queryByText(/settled before the window/)).not.toBeInTheDocument()
    expect(screen.getByText('Spent $0.50 on work that settled in this window.')).toBeInTheDocument()
    // Band order: live lines above the delta.
    const text = screen.getByTestId('mobile-home').textContent ?? ''
    expect(text.indexOf('In motion')).toBeLessThan(text.indexOf('While you were away'))
  })

  it('cards that changed state land in the band, linking to their board', async () => {
    const minutesAgo = (minutes: number) => new Date(Date.now() - minutes * 60_000).toISOString()
    window.localStorage.setItem(AWAY_LAST_SEEN_KEY, minutesAgo(90))
    seed({
      cards: [
        card({
          id: 'c-done',
          identifier: 'CARD-0071',
          title: 'guest list flow',
          completedAt: minutesAgo(20),
        }),
      ],
    })
    renderWithProviders(<MobileHomePage needsMe={<p>What needs you</p>} />)

    const row = await screen.findByText('#71 guest list flow — done')
    expect(row.closest('a')).toHaveAttribute('href', '/boards/b1')
  })

  it('asks only for the plans changed since the window began (CARD-2940)', async () => {
    const lastSeen = new Date(Date.now() - 90 * 60_000).toISOString()
    window.localStorage.setItem(AWAY_LAST_SEEN_KEY, lastSeen)
    const asked: (string | null)[] = []
    seed()
    server.use(
      http.get('/api/plans', ({ request }) => {
        asked.push(new URL(request.url).searchParams.get('modifiedSince'))
        return HttpResponse.json({ root: 'C:/src/Antiphon', rootResolved: true, generatedAt: lastSeen, plans: [] })
      }),
    )

    renderWithProviders(<MobileHomePage needsMe={<p>What needs you</p>} />)

    await waitFor(() => expect(asked.length).toBeGreaterThan(0))
    expect(asked).toEqual([lastSeen])
  })

  it('a plan that changed in the window appears in the band, linking to the reader', async () => {
    const minutesAgo = (minutes: number) => new Date(Date.now() - minutes * 60_000).toISOString()
    window.localStorage.setItem(AWAY_LAST_SEEN_KEY, minutesAgo(90))
    seed({
      plans: [
        {
          relativePath: 'docs/superpowers/specs/2026-08-17-mobile.md',
          fileName: '2026-08-17-mobile.md',
          kind: 'Spec',
          title: 'Mobile thread',
          date: '2026-08-17',
          status: 'Proposed',
          cards: ['CARD-0035'],
          mentionedCards: [],
          sizeBytes: 100,
          modifiedAt: minutesAgo(15),
        },
        {
          relativePath: 'docs/superpowers/specs/2026-08-01-old.md',
          fileName: '2026-08-01-old.md',
          kind: 'Spec',
          title: 'Old plan',
          date: '2026-08-01',
          status: null,
          cards: [],
          mentionedCards: [],
          sizeBytes: 100,
          modifiedAt: minutesAgo(300),
        },
      ],
    })
    renderWithProviders(<MobileHomePage needsMe={<p>What needs you</p>} />)

    const row = await screen.findByText('plan — #35 Mobile thread')
    expect(row.closest('a')).toHaveAttribute(
      'href',
      `/plans?file=${encodeURIComponent('docs/superpowers/specs/2026-08-17-mobile.md')}`,
    )
    // A plan untouched since before the window stays out.
    expect(screen.queryByText(/Old plan/)).not.toBeInTheDocument()
  })

  it('a first visit reads as the last 24h, says so, and stamps the visit for next time', async () => {
    seed({})
    renderWithProviders(<MobileHomePage needsMe={<p>What needs you</p>} />)

    expect(await screen.findByText('While you were away · last 24h')).toBeInTheDocument()
    expect(screen.getByTestId('away-empty')).toHaveTextContent('Nothing finished while you were away.')
    await waitFor(() => {
      const stamped = window.localStorage.getItem(AWAY_LAST_SEEN_KEY)
      expect(stamped).not.toBeNull()
      expect(Number.isNaN(Date.parse(stamped!))).toBe(false)
    })
  })

  it('the In motion band links by stage to the pipeline tab', async () => {
    seed({})
    renderWithProviders(<MobileHomePage needsMe={<p>What needs you</p>} />)

    const link = await screen.findByRole('link', { name: /by stage/ })
    expect(link).toHaveAttribute('href', '/orchestrator?tab=pipeline')
  })

})
