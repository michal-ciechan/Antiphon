import { HttpResponse, delay, http } from 'msw'
import { beforeAll, describe, expect, it, vi } from 'vitest'
import { Route, Routes } from 'react-router'
import { boardKeys, type BoardDetailDto, type CardDto } from '../../api/boards'
import { act, pasteInto, renderWithProviders, screen, userEvent, waitFor, within } from '../../test/utils'
import { server } from '../../test/mocks/server'
import { BoardPage } from './BoardPage'

beforeAll(() => {
  Element.prototype.scrollIntoView = vi.fn()
})

function card(overrides: Partial<CardDto> & { id: string; identifier: string }): CardDto {
  return {
    boardId: 'board-1',
    boardColumnId: 'column-backlog',
    ownerSessionId: null,
    currentWorktreeId: null,
    assignedAgentId: null,
    assignedAgentName: null,
    agentQueuePosition: null,
    activeWorkflowRunId: null,
    workflowRunStatus: null,
    currentWorkflowStageName: null,
    title: 'Untitled',
    description: '',
    importance: 'High', urgency: 'Normal', dueAt: null, urgentSince: null, effectiveUrgency: 'Normal', quadrant: 'Schedule', rank: 7,
    labels: [],
    status: 'Backlog',
    concurrencyToken: 'token-1',
    createdAt: '2026-01-01T00:00:00Z',
    updatedAt: '2026-01-01T00:00:00Z',
    startedAt: null,
    completedAt: null,
    terminalReason: null,
    sessions: [],
    revisionCount: 0,
    archivedAt: null,
    archivedReason: null,
    archivedBy: null,
    ...overrides,
  }
}

const board: BoardDetailDto = {
  id: 'board-1',
  projectId: 'project-1',
  projectName: 'Project One',
  name: 'Delivery',
  description: '',
  trackerKind: 'Internal',
  maxConcurrentSessions: 1,
  createdAt: '2026-01-01T00:00:00Z',
  updatedAt: '2026-01-01T00:00:00Z',
  columns: [
    {
      id: 'column-backlog',
      stateKey: 'backlog',
      name: 'Backlog',
      columnOrder: 0,
      cardStatus: 'Backlog',
      isActive: false,
      isTerminal: false,
      maxConcurrentSessions: null,
      cards: [
        card({
          id: 'card-1',
          identifier: 'CARD-0001',
          title: 'Drag me',
          description: 'Move through the board',
          labels: ['feature', 'backend'],
        }),
        card({
          id: 'card-3',
          identifier: 'CARD-0003',
          title: 'Pty host loses the first prompt',
          importance: 'Critical', urgency: 'Normal', dueAt: null, urgentSince: null, effectiveUrgency: 'Normal', quadrant: 'Schedule', rank: 4,
          labels: ['bug'],
        }),
      ],
    },
    {
      id: 'column-active',
      stateKey: 'in-progress',
      name: 'In Progress',
      columnOrder: 1,
      cardStatus: 'InProgress',
      isActive: true,
      isTerminal: false,
      maxConcurrentSessions: null,
      cards: [],
    },
    {
      id: 'column-review',
      stateKey: 'review',
      name: 'Review',
      columnOrder: 2,
      cardStatus: 'Review',
      isActive: false,
      isTerminal: false,
      maxConcurrentSessions: null,
      cards: [
        card({
          id: 'card-2',
          identifier: 'CARD-0002',
          boardColumnId: 'column-review',
          status: 'Review',
          title: 'Working label never clears',
          importance: 'Critical', urgency: 'Normal', dueAt: null, urgentSince: null, effectiveUrgency: 'Normal', quadrant: 'Schedule', rank: 4,
        }),
      ],
    },
    {
      id: 'column-done',
      stateKey: 'done',
      name: 'Done',
      columnOrder: 3,
      cardStatus: 'Done',
      isActive: false,
      isTerminal: true,
      maxConcurrentSessions: null,
      cards: [
        card({
          id: 'card-4',
          identifier: 'CARD-0004',
          boardColumnId: 'column-done',
          status: 'Done',
          title: 'Shipped already',
          completedAt: '2026-01-02T00:00:00Z',
        }),
      ],
    },
  ],
}

function boardSummary(overrides: Partial<BoardDetailDto> = {}) {
  return {
    id: overrides.id ?? board.id,
    projectId: overrides.projectId ?? board.projectId,
    projectName: overrides.projectName ?? board.projectName,
    name: overrides.name ?? board.name,
    description: overrides.description ?? board.description,
    trackerKind: overrides.trackerKind ?? board.trackerKind,
    maxConcurrentSessions: overrides.maxConcurrentSessions ?? board.maxConcurrentSessions,
    cardCount: overrides.columns?.reduce((total, column) => total + column.cards.length, 0) ?? 4,
    createdAt: overrides.createdAt ?? board.createdAt,
    updatedAt: overrides.updatedAt ?? board.updatedAt,
  }
}

function agentDefinitionsHandler() {
  return http.get('/api/agents/definitions', () =>
    HttpResponse.json({
      defaultDefinition: 'claude',
      definitions: [{ name: 'claude', kind: 'ClaudeCode', isDefault: true }],
    }),
  )
}

function boardHandlers(detail: BoardDetailDto = board) {
  return [
    http.get('/api/boards', () => HttpResponse.json([boardSummary()])),
    http.get('/api/boards/board-1', () => HttpResponse.json(detail)),
    http.get('/api/projects', () => HttpResponse.json([])),
    agentDefinitionsHandler(),
  ]
}

function renderBoardRoute(initialPath: string) {
  window.history.pushState({}, '', initialPath)
  return renderWithProviders(
    <Routes>
      <Route path="/boards" element={<BoardPage />} />
      <Route path="/boards/:id" element={<BoardPage />} />
    </Routes>,
  )
}

function setViewport(mobile: boolean) {
  Object.defineProperty(window, 'matchMedia', {
    writable: true,
    value: vi.fn().mockImplementation((query: string) => ({
      matches: mobile && query.includes('max-width'),
      media: query,
      onchange: null,
      addListener: vi.fn(),
      removeListener: vi.fn(),
      addEventListener: vi.fn(),
      removeEventListener: vi.fn(),
      dispatchEvent: vi.fn(),
    })),
  })
}

describe('the shape strip', () => {
  it.each(['/boards', '/boards/board-1?state=backlog'])(
    'shows the Blocked chip from the board summary response on %s',
    async (route) => {
      const detail = structuredClone(board)
      detail.columns[0].cards[0].openBlockerCount = 1
      detail.columns[0].cards[0].blockers = [
        { identifier: 'CARD-0049', status: 'InProgress', resolved: false },
        { identifier: 'CARD-0048', status: 'Done', resolved: true },
      ]
      detail.columns[0].cards[1].blockers = [
        { identifier: 'CARD-0048', status: 'Done', resolved: true },
      ]
      const requestedViews: (string | null)[] = []
      server.use(...boardHandlers(detail))
      server.use(http.get('/api/boards/board-1', ({ request }) => {
        requestedViews.push(new URL(request.url).searchParams.get('view'))
        return HttpResponse.json(detail)
      }))
      renderBoardRoute(route)

      const blocked = await screen.findByRole('article', { name: 'CARD-0001 Drag me' })
      expect(within(blocked).getByTitle('Blocked by CARD-0049')).toHaveTextContent('Blocked')
      expect(within(blocked).queryByTitle(/CARD-0048/)).toBeNull()
      const resolved = screen.getByRole('article', { name: 'CARD-0003 Pty host loses the first prompt' })
      expect(within(resolved).queryByText('Blocked')).toBeNull()
      expect(requestedViews).toEqual(['summary'])
    },
  )

  it('renders a node per state, with the empty state kept on screen', async () => {
    server.use(...boardHandlers())
    renderBoardRoute('/boards/board-1')

    const backlog = await screen.findByTestId('state-node-backlog')
    expect(within(backlog).getByText('2')).toBeInTheDocument()

    // 0 In Progress while work is supposedly happening IS the finding — the node never vanishes.
    const inProgress = screen.getByTestId('state-node-in-progress')
    expect(within(inProgress).getByText('0')).toBeInTheDocument()
    expect(within(inProgress).getByText('—')).toBeInTheDocument()

    expect(screen.getByTestId('state-node-review')).toBeInTheDocument()
    expect(screen.getByTestId('state-node-done')).toBeInTheDocument()
    expect(screen.getByText(/edges show the usual path/)).toBeInTheDocument()
  })

  it('opens the first populated non-terminal state after the first by default', async () => {
    server.use(...boardHandlers())
    renderBoardRoute('/boards/board-1')

    // Review is the state most likely to need eyes; Backlog and Done stay collapsed.
    expect(await screen.findByRole('article', { name: 'CARD-0002 Working label never clears' }))
      .toBeInTheDocument()
    expect(screen.queryByRole('article', { name: 'CARD-0001 Drag me' })).not.toBeInTheDocument()
  })

  it('filters the list to a state on node click and puts it in the URL', async () => {
    server.use(...boardHandlers())
    renderBoardRoute('/boards/board-1')

    await userEvent.click(await screen.findByTestId('state-node-backlog'))

    await waitFor(() => expect(new URLSearchParams(window.location.search).get('state')).toBe('backlog'))
    expect(await screen.findByRole('article', { name: 'CARD-0001 Drag me' })).toBeInTheDocument()
    expect(screen.queryByRole('article', { name: 'CARD-0002 Working label never clears' }))
      .not.toBeInTheDocument()

    await userEvent.click(screen.getByTestId('state-node-backlog'))
    await waitFor(() => expect(new URLSearchParams(window.location.search).get('state')).toBeNull())
  })

  it('restores the selected state from the URL', async () => {
    server.use(...boardHandlers())
    renderBoardRoute('/boards/board-1?state=done')

    expect(await screen.findByRole('article', { name: 'CARD-0004 Shipped already' })).toBeInTheDocument()
  })
})

describe('search and filters', () => {
  it('narrows the list and reports n of m without hiding any state', async () => {
    server.use(...boardHandlers())
    renderBoardRoute('/boards/board-1')

    await userEvent.type(await screen.findByLabelText('Search cards'), 'pty')

    await waitFor(() => expect(new URLSearchParams(window.location.search).get('q')).toBe('pty'))
    const backlog = await screen.findByTestId('state-node-backlog')
    expect(within(backlog).getByText('of 2')).toBeInTheDocument()
    // Every state is still on screen: the states are the fixed frame, only contents vary.
    expect(screen.getByTestId('state-node-review')).toBeInTheDocument()
    expect(screen.getByTestId('state-node-done')).toBeInTheDocument()
  })

  it('finds a card by the short form of its identifier', async () => {
    server.use(...boardHandlers())
    renderBoardRoute('/boards/board-1?state=backlog')

    await userEvent.type(await screen.findByLabelText('Search cards'), '#3')

    expect(await screen.findByRole('article', { name: 'CARD-0003 Pty host loses the first prompt' }))
      .toBeInTheDocument()
    await waitFor(() =>
      expect(screen.queryByRole('article', { name: 'CARD-0001 Drag me' })).not.toBeInTheDocument())
  })

  it('says so when nothing matches, and clears back', async () => {
    server.use(...boardHandlers())
    renderBoardRoute('/boards/board-1')

    await userEvent.type(await screen.findByLabelText('Search cards'), 'zzzz')

    expect(await screen.findByText('No cards match the current filter.')).toBeInTheDocument()

    await userEvent.click(screen.getAllByRole('button', { name: 'Clear filters' })[0])
    await waitFor(() => expect(window.location.search).toBe(''))
  })
})

describe('board search across boards', () => {
  const otherBoardCard = card({
    id: 'card-2339',
    identifier: 'CARD-2339',
    boardId: 'board-2',
    status: 'Done',
    title: 'Board search by issue number',
    archivedAt: '2026-02-01T00:00:00Z',
    externalIssue: {
      trackerKind: 'GitHubIssues',
      key: '#183',
      url: 'https://github.com/michal-ciechan/Antiphon/issues/183',
      author: 'owner',
    },
  })

  function searchHandlers(searches: URLSearchParams[]) {
    // MSW tries handlers in array order, so the two-board list goes before boardHandlers' one.
    return [
      http.get('/api/boards', () => HttpResponse.json([
        boardSummary(),
        boardSummary({ id: 'board-2', name: 'Archive', projectName: 'Project Two' }),
      ])),
      ...boardHandlers(),
      http.get('/api/boards/board-2', () => HttpResponse.json({ ...board, id: 'board-2', name: 'Archive', columns: [] })),
      http.get('/api/cards/search', ({ request }) => {
        searches.push(new URL(request.url).searchParams)
        return HttpResponse.json({ cards: [otherBoardCard], total: 1, truncated: false, nextPageToken: null })
      }),
    ]
  }

  it('lists server hits under the box with identifier, GitHub number, title, board and status', async () => {
    const searches: URLSearchParams[] = []
    server.use(...searchHandlers(searches))
    renderBoardRoute('/boards/board-1?archived=1')

    await userEvent.type(await screen.findByLabelText('Search cards'), 'GH-183')

    const results = await screen.findByRole('listbox', { name: 'Card search results' })
    const hit = await within(results).findByRole('option')
    expect(hit).toHaveTextContent('#2339')
    expect(hit).toHaveTextContent('GH #183')
    expect(hit).toHaveTextContent('Board search by issue number')
    expect(hit).toHaveTextContent('Project Two / Archive')
    expect(hit).toHaveTextContent('Done')
    expect(hit).toHaveTextContent('archived')
    // Debounced (fewer requests than keystrokes), ending on the settled query with the archived opt-in.
    expect(searches.length).toBeLessThan('GH-183'.length)
    expect(searches.at(-1)?.get('q')).toBe('GH-183')
    expect(searches.every((params) => params.get('includeArchived') === 'true')).toBe(true)
  })

  it('opens a hit on another board by click, carrying the archived opt-in', async () => {
    server.use(...searchHandlers([]))
    renderBoardRoute('/boards/board-1')

    await userEvent.type(await screen.findByLabelText('Search cards'), '#183')
    await userEvent.click(await screen.findByRole('option'))

    await waitFor(() => expect(window.location.pathname).toBe('/boards/board-2'))
    const params = new URLSearchParams(window.location.search)
    expect(params.get('card')).toBe('card-2339')
    expect(params.get('archived')).toBe('1')
  })

  it('opens the exact single hit on Enter', async () => {
    server.use(...searchHandlers([]))
    renderBoardRoute('/boards/board-1')

    await userEvent.type(await screen.findByLabelText('Search cards'), 'GH-183')
    await screen.findByRole('option')
    await userEvent.keyboard('{Enter}')

    await waitFor(() => expect(new URLSearchParams(window.location.search).get('card')).toBe('card-2339'))
  })

  it('opens a card on this board in place on Enter without waiting for the server', async () => {
    server.use(...boardHandlers())
    renderBoardRoute('/boards/board-1')

    await userEvent.type(await screen.findByLabelText('Search cards'), 'CARD-0003{Enter}')

    await waitFor(() => expect(new URLSearchParams(window.location.search).get('card')).toBe('card-3'))
    expect(window.location.pathname).toBe('/boards/board-1')
  })

  it('focuses the search box on "/" unless the user is typing in a field', async () => {
    server.use(...boardHandlers())
    renderBoardRoute('/boards/board-1')
    const search = await screen.findByLabelText('Search cards')
    expect(search).not.toHaveFocus()

    await userEvent.keyboard('/')
    expect(search).toHaveFocus()
    expect(search).toHaveValue('')

    const other = screen.getAllByLabelText('Filter by label').find((element) => element.tagName === 'INPUT')!
    other.focus()
    await userEvent.keyboard('/')
    expect(search).not.toHaveFocus()
  })
})

describe('moving a card', () => {
  it('submits the move with its reason and concurrency token, and leaves the card where it is until the answer', async () => {
    const patchSpy = vi.fn()
    server.use(
      ...boardHandlers(),
      http.patch('/api/cards/card-2', async ({ request }) => {
        patchSpy(await request.json())
        await delay(50)
        return HttpResponse.json({
          card: { ...board.columns[2].cards[0], boardColumnId: 'column-done', status: 'Done' },
          spawnedSessionId: null,
          spawnSuppressed: false,
        })
      }),
    )
    const { queryClient } = renderBoardRoute('/boards/board-1?state=review')

    await userEvent.click(await screen.findByLabelText('Actions for CARD-0002'))
    await userEvent.click(await screen.findByTestId('move-to-done'))
    await userEvent.type(await screen.findByLabelText('Reason'), 'fixed by CARD-0041')
    await userEvent.click(screen.getByRole('button', { name: 'Move' }))

    const waiting = queryClient.getQueryData<BoardDetailDto>(boardKeys.detailSummary('board-1'))
    expect(waiting?.columns[2].cards.map((item) => item.id)).toContain('card-2')

    // spawn: true is what keeps the human UX bit-identical now that the server no longer spawns
    // unasked - the dialog already warned that an active target starts an agent.
    await waitFor(() => expect(patchSpy).toHaveBeenCalledWith({
      boardColumnId: 'column-done',
      concurrencyToken: 'token-1',
      reason: 'fixed by CARD-0041',
      movedBy: 'admin',
      spawn: true,
    }))
  })

  it('leaves the card in its column when the API rejects the move', async () => {
    server.use(
      ...boardHandlers(),
      http.patch('/api/cards/card-2', () => HttpResponse.json({ title: 'Conflict' }, { status: 409 })),
    )
    const { queryClient } = renderBoardRoute('/boards/board-1?state=review')

    await userEvent.click(await screen.findByLabelText('Actions for CARD-0002'))
    await userEvent.click(await screen.findByTestId('move-to-done'))
    await userEvent.click(await screen.findByRole('button', { name: 'Move' }))

    await waitFor(() => {
      const restored = queryClient.getQueryData<BoardDetailDto>(boardKeys.detailSummary('board-1'))
      expect(restored?.columns[2].cards[0].id).toBe('card-2')
      expect(restored?.columns[3].cards.map((item) => item.id)).not.toContain('card-2')
    })
  })

  it('says out loud that moving into an active state spawns an agent', async () => {
    server.use(...boardHandlers())
    renderBoardRoute('/boards/board-1?state=review')

    await userEvent.click(await screen.findByLabelText('Actions for CARD-0002'))
    await userEvent.click(await screen.findByTestId('move-to-in-progress'))

    expect(await screen.findByText(/spawns an agent session on it/)).toBeInTheDocument()
  })

  it('offers no move out of a terminal state', async () => {
    server.use(...boardHandlers())
    renderBoardRoute('/boards/board-1?state=done')

    await userEvent.click(await screen.findByLabelText('Actions for CARD-0004'))

    expect(await screen.findByTestId('no-move-target')).toBeInTheDocument()
    expect(screen.queryByTestId('move-to-backlog')).not.toBeInTheDocument()
  })

  it('copies the canonical identifier, not the short form', async () => {
    const writeText = vi.fn()
    Object.assign(navigator, { clipboard: { writeText } })
    server.use(...boardHandlers())
    renderBoardRoute('/boards/board-1?state=done')

    await userEvent.click(await screen.findByLabelText('Actions for CARD-0004'))
    await userEvent.click(await screen.findByTestId('copy-card-id'))

    expect(writeText).toHaveBeenCalledWith('CARD-0004')
  })
})

describe('archived cards', () => {
  const archivedCard = card({
    id: 'card-5',
    identifier: 'CARD-0005',
    title: 'Duplicate of CARD-0042',
    archivedAt: '2026-08-12T09:00:00Z',
    archivedReason: 'duplicate',
    archivedBy: 'operator',
  })

  /** Mirrors the server: archived cards are absent unless `?includeArchived=true` is asked for. */
  function archiveAwareHandlers() {
    const asked: boolean[] = []
    return {
      asked,
      handlers: [
        http.get('/api/boards', () => HttpResponse.json([boardSummary()])),
        http.get('/api/projects', () => HttpResponse.json([])),
        agentDefinitionsHandler(),
        http.get('/api/boards/board-1', ({ request }) => {
          const includeArchived = new URL(request.url).searchParams.get('includeArchived') === 'true'
          asked.push(includeArchived)
          return HttpResponse.json({
            ...board,
            columns: board.columns.map((column) => column.stateKey === 'backlog'
              ? { ...column, cards: includeArchived ? [...column.cards, archivedCard] : column.cards }
              : column),
          })
        }),
      ],
    }
  }

  it('leaves archived cards out until the chip is on', async () => {
    const { asked, handlers } = archiveAwareHandlers()
    server.use(...handlers)
    renderBoardRoute('/boards/board-1?state=backlog')

    expect(await screen.findByRole('article', { name: 'CARD-0001 Drag me' })).toBeInTheDocument()
    expect(screen.queryByRole('article', { name: /CARD-0005/ })).not.toBeInTheDocument()
    expect(asked).toEqual([false])
  })

  it('refetches with includeArchived when the chip goes on, and puts it in the URL', async () => {
    const { asked, handlers } = archiveAwareHandlers()
    server.use(...handlers)
    renderBoardRoute('/boards/board-1?state=backlog')
    await screen.findByRole('article', { name: 'CARD-0001 Drag me' })

    await userEvent.click(screen.getByText('Archived'))

    // The URL carries the toggle, so a link to this board keeps showing the archived card.
    await waitFor(() => expect(new URLSearchParams(window.location.search).get('archived')).toBe('1'))
    const archivedRow = await screen.findByRole('article', { name: 'CARD-0005 Duplicate of CARD-0042' })
    expect(within(archivedRow).getByText('archived')).toBeInTheDocument()
    expect(archivedRow).toHaveStyle({ opacity: '0.55' })
    // A REFETCH under a different cache key, not a client-side filter — the card was never here.
    expect(asked).toContain(true)
  })

  it('restores the archived view straight from the URL', async () => {
    const { handlers } = archiveAwareHandlers()
    server.use(...handlers)
    renderBoardRoute('/boards/board-1?state=backlog&archived=1')

    expect(await screen.findByRole('article', { name: 'CARD-0005 Duplicate of CARD-0042' }))
      .toBeInTheDocument()
  })
})

describe('creating a board', () => {
  it('navigates to the new board, not the All-cards view', async () => {
    const created: BoardDetailDto = {
      ...board,
      id: 'board-created',
      name: 'Sprint Two',
      columns: board.columns.map((column) => ({
        ...column,
        id: `${column.id}-created`,
        cards: [],
      })),
    }

    server.use(
      http.get('/api/boards', () => HttpResponse.json([boardSummary()])),
      http.get('/api/boards/board-1', () => HttpResponse.json(board)),
      http.get('/api/boards/board-created', () => HttpResponse.json(created)),
      http.get('/api/projects', () =>
        HttpResponse.json([
          {
            id: 'project-1',
            name: 'Project One',
            gitRepositoryUrl: 'https://example.test/repo.git',
            baseBranch: 'master',
            constitutionPath: '',
            gitHubIntegrationEnabled: false,
            notificationsEnabled: false,
            createdAt: '2026-01-01T00:00:00Z',
            updatedAt: '2026-01-01T00:00:00Z',
          },
        ]),
      ),
      agentDefinitionsHandler(),
      http.post('/api/boards', () => HttpResponse.json(created)),
    )

    renderBoardRoute('/boards')
    await userEvent.click(await screen.findByRole('button', { name: 'New Board' }))

    const dialog = await screen.findByRole('dialog', { name: 'New Board' })
    await userEvent.click(within(dialog).getByRole('textbox', { name: 'Project' }))
    await userEvent.click(await screen.findByRole('option', { name: 'Project One' }))
    await userEvent.type(within(dialog).getByLabelText('Name'), 'Sprint Two')
    await userEvent.click(within(dialog).getByRole('button', { name: 'Create' }))

    await waitFor(() => expect(window.location.pathname).toBe('/boards/board-created'))
    expect(await screen.findByText('Project One / Sprint Two')).toBeInTheDocument()
    expect(screen.queryByText('All cards')).not.toBeInTheDocument()
  })
})

describe('creating a card', () => {
  async function openCreateDialog() {
    renderBoardRoute('/boards/board-1')
    await userEvent.click(await screen.findByRole('button', { name: 'New Card' }))
    return {
      title: screen.getByLabelText('Title') as HTMLInputElement,
      description: screen.getByLabelText('Description') as HTMLTextAreaElement,
    }
  }

  // Provisional budget (CARD-1690): 2x the loaded p95 5.9 s x 1.5 full-suite factor.
  it('creates with Inherit and sends private notes separately from the public description', async () => {
    const post = vi.fn()
    server.use(...boardHandlers(), http.post('/api/boards/board-1/cards', async ({ request }) => {
      post(await request.json()); return HttpResponse.json(card({ id: 'created', identifier: 'CARD-0010', title: 'Public title' }))
    }))
    const { title, description } = await openCreateDialog()
    expect(screen.getByRole('textbox', { name: 'Card-file visibility' })).toHaveValue('Inherit')
    await pasteInto(title, 'Public title')
    await pasteInto(description, 'Public description')
    await pasteInto(screen.getByLabelText('Private notes (kept in Antiphon; excluded from card files)'), '  C408_PRIVATE  ')
    await userEvent.click(screen.getByRole('button', { name: 'Create' }))
    await waitFor(() => expect(post).toHaveBeenCalledWith(expect.objectContaining({ description: 'Public description', privateNotes: '  C408_PRIVATE  ', cardFileVisibility: 'Inherit' })))
    await waitFor(() => expect(screen.queryByRole('dialog', { name: 'New Card' })).not.toBeInTheDocument())
    await userEvent.click(screen.getByRole('button', { name: 'New Card' }))
    expect(screen.getByLabelText('Private notes (kept in Antiphon; excluded from card files)')).toHaveValue('')
  }, 18_000)

  it('counts the description against the shared limit and blocks an over-limit create', async () => {
    server.use(...boardHandlers())
    const { title, description } = await openCreateDialog()

    await pasteInto(title, 'A new card')
    expect(screen.getByRole('button', { name: 'Create' })).toBeEnabled()

    setInputValue(description, 'x'.repeat(20_001))
    expect(screen.getByText('20,001 / 20,000')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Create' })).toBeDisabled()
  })

  it('renders a 422 on the field it names, not as an opaque failure', async () => {
    server.use(
      ...boardHandlers(),
      http.post('/api/boards/board-1/cards', () =>
        HttpResponse.json({
          title: 'One or more validation errors occurred.',
          status: 422,
          errors: { Title: ['Title must be at most 300 characters; got 301.'] },
        }, { status: 422 })),
    )
    const { title } = await openCreateDialog()

    await pasteInto(title, 'A new card')
    await userEvent.click(screen.getByRole('button', { name: 'Create' }))

    expect(await screen.findByText('Title must be at most 300 characters; got 301.')).toBeInTheDocument()
  })
})

/** Sets a controlled input's value in one shot — 20k characters is not a thing to type. */
function setInputValue(element: HTMLInputElement | HTMLTextAreaElement, value: string) {
  const setter = Object.getOwnPropertyDescriptor(
    element instanceof HTMLTextAreaElement ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype,
    'value',
  )?.set
  setter?.call(element, value)
  element.dispatchEvent(new Event('input', { bubbles: true }))
}

describe('the mobile state pager', () => {
  it('shows one state with the states that feed it and the ones it leads to', async () => {
    setViewport(true)
    server.use(...boardHandlers())
    renderBoardRoute('/boards/board-1?state=review')

    expect(await screen.findByTestId('state-pager')).toBeInTheDocument()
    expect(screen.queryByTestId('shape-strip')).not.toBeInTheDocument()

    expect(screen.getByTestId('pager-connector-from')).toHaveAccessibleName('from In Progress, 0 cards')
    expect(screen.getByTestId('pager-connector-to')).toHaveAccessibleName('to Done, 1 cards')
    expect(screen.getByRole('article', { name: 'CARD-0002 Working label never clears' })).toBeInTheDocument()

    setViewport(false)
  })

  it('navigates along a connector and keeps ?state= in the URL', async () => {
    setViewport(true)
    server.use(...boardHandlers())
    renderBoardRoute('/boards/board-1?state=review')

    await userEvent.click(await screen.findByTestId('pager-connector-to'))

    await waitFor(() => expect(new URLSearchParams(window.location.search).get('state')).toBe('done'))
    expect(await screen.findByRole('article', { name: 'CARD-0004 Shipped already' })).toBeInTheDocument()

    setViewport(false)
  })

  it('keeps an empty state on the pager and explains what it means', async () => {
    setViewport(true)
    server.use(...boardHandlers())
    renderBoardRoute('/boards/board-1?state=in-progress')

    const empty = await screen.findByTestId('state-empty-in-progress')
    expect(empty).toHaveTextContent(/Nothing is in In Progress/)
    expect(empty).toHaveTextContent(/spawns an agent/)

    setViewport(false)
  })

  it('jumps to a state from the dot rail', async () => {
    setViewport(true)
    server.use(...boardHandlers())
    renderBoardRoute('/boards/board-1?state=review')

    await screen.findByTestId('state-pager')
    await userEvent.click(screen.getByRole('button', { name: 'Go to Backlog, 2 cards' }))

    await waitFor(() => expect(new URLSearchParams(window.location.search).get('state')).toBe('backlog'))

    setViewport(false)
  })
})

describe('older terminal cards', () => {
  function cappedBoard(): BoardDetailDto {
    const detail = structuredClone(board)
    // The summary sent Done's newest card, says the column holds three and where its older cards start.
    detail.columns[3].cardCount = 3
    detail.columns[3].olderBefore = 'cursor-after-4'
    detail.columns[3].olderVersion = 'v1'
    return detail
  }

  // Review round 2: a summary whose Done column holds `count` cards, sending card-4 only.
  function summaryAt(version: string, count: number): BoardDetailDto {
    const detail = cappedBoard()
    detail.columns[3].cardCount = count
    detail.columns[3].olderVersion = version
    return detail
  }

  function deferred() {
    let release: () => void = () => {}
    const promise = new Promise<void>((resolve) => { release = resolve })
    return { promise, release }
  }

  const older = [
    card({ id: 'card-5', identifier: 'CARD-0005', boardColumnId: 'column-done', status: 'Done', title: 'Shipped last month', completedAt: '2025-12-02T00:00:00Z' }),
    card({ id: 'card-6', identifier: 'CARD-0006', boardColumnId: 'column-done', status: 'Done', title: 'Shipped last year', completedAt: '2025-01-02T00:00:00Z' }),
  ]

  it('counts the cards the summary did not send and pages them in on Show older', async () => {
    const pageQueries: string[] = []
    server.use(
      ...boardHandlers(cappedBoard()),
      http.get('/api/boards/board-1/columns/column-done/cards', ({ request }) => {
        pageQueries.push(new URL(request.url).search)
        return HttpResponse.json({ cards: older, total: 3, next: null, pageSize: 200, version: 'v1' })
      }),
    )
    renderBoardRoute('/boards/board-1?state=done')

    expect(within(await screen.findByTestId('state-node-done')).getByText('3')).toBeInTheDocument()
    expect(await screen.findByRole('article', { name: 'CARD-0004 Shipped already' })).toBeInTheDocument()
    expect(screen.queryByRole('article', { name: 'CARD-0005 Shipped last month' })).toBeNull()

    await userEvent.click(screen.getByRole('button', { name: /Show older · 2 more/ }))

    expect(await screen.findByRole('article', { name: 'CARD-0005 Shipped last month' })).toBeInTheDocument()
    expect(screen.getByRole('article', { name: 'CARD-0006 Shipped last year' })).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /Show older/ })).toBeNull()
    // The server picks the page size; the client only says where to go on from.
    expect(pageQueries).toEqual(['?before=cursor-after-4'])
  })

  it('goes on from each page\'s own cursor and asks a failed page again instead of skipping it (CARD-2931 review F1, F2)', async () => {
    const pageQueries: string[] = []
    let failures = 1
    server.use(
      ...boardHandlers(cappedBoard()),
      http.get('/api/boards/board-1/columns/column-done/cards', ({ request }) => {
        const before = new URL(request.url).searchParams.get('before')
        pageQueries.push(before ?? '')
        if (before === 'cursor-after-4' && failures-- > 0) return HttpResponse.json({ title: 'busy' }, { status: 503 })
        return before === 'cursor-after-4'
          ? HttpResponse.json({ cards: [older[0]], total: 3, next: 'cursor-after-5', pageSize: 1, version: 'v1' })
          : HttpResponse.json({ cards: [older[1]], total: 3, next: null, pageSize: 1, version: 'v1' })
      }),
    )
    renderBoardRoute('/boards/board-1?state=done')
    await screen.findByRole('article', { name: 'CARD-0004 Shipped already' })

    await userEvent.click(screen.getByRole('button', { name: /Show older · 2 more/ }))
    await userEvent.click(await screen.findByRole('button', { name: /Could not load, try again · 2 more/ }))
    expect(await screen.findByRole('article', { name: 'CARD-0005 Shipped last month' })).toBeInTheDocument()

    await userEvent.click(screen.getByRole('button', { name: /Show older · 1 more/ }))
    expect(await screen.findByRole('article', { name: 'CARD-0006 Shipped last year' })).toBeInTheDocument()
    expect(pageQueries).toEqual(['cursor-after-4', 'cursor-after-4', 'cursor-after-5'])
  })

  it('keeps Show older and says how many cards a filter looked at when none of the loaded ones match (CARD-2931 review F4)', async () => {
    setViewport(true)
    const detail = cappedBoard()
    detail.columns[3].cards = detail.columns[3].cards.map((item) => ({ ...item, importance: 'Low' as const }))
    server.use(...boardHandlers(detail))
    renderBoardRoute('/boards/board-1?state=done&imp=Critical')

    expect(await screen.findByTestId('filter-scope-done')).toHaveTextContent('No match in the 1 newest of 3')
    expect(screen.getByRole('button', { name: /Show older · 2 more/ })).toBeInTheDocument()
    expect(screen.queryByTestId('state-empty-done')).toBeNull()
    setViewport(false)
  })

  it('drops a page held while an older card was archived, so the last card stays reachable (CARD-2931 review round 2)', async () => {
    // Done is card-4, card-5, card-6 with cap 1 and pages of 1. card-5 is archived while the first page is on its way: that
    // answer still holds card-5 and must not fill the new count of 2 and hide card-6.
    let summary = summaryAt('v1', 3)
    const held = deferred()
    const pageQueries: string[] = []
    server.use(
      http.get('/api/boards/board-1', () => HttpResponse.json(summary)),
      ...boardHandlers(),
      http.get('/api/boards/board-1/columns/column-done/cards', async ({ request }) => {
        pageQueries.push(new URL(request.url).searchParams.get('before') ?? '')
        if (pageQueries.length === 1) {
          await held.promise
          return HttpResponse.json({ cards: [older[0]], total: 3, next: 'cursor-after-5', pageSize: 1, version: 'v1' })
        }
        return HttpResponse.json({ cards: [older[1]], total: 2, next: null, pageSize: 1, version: 'v2' })
      }),
    )
    const { queryClient } = renderBoardRoute('/boards/board-1?state=done')
    await screen.findByRole('article', { name: 'CARD-0004 Shipped already' })

    await userEvent.click(screen.getByRole('button', { name: /Show older · 2 more/ }))
    await waitFor(() => expect(pageQueries).toHaveLength(1))
    summary = summaryAt('v2', 2)
    await act(() => queryClient.invalidateQueries({ queryKey: boardKeys.detailSummary('board-1'), exact: true }))
    expect(await screen.findByRole('article', { name: 'CARD-0006 Shipped last year' })).toBeInTheDocument()
    held.release()

    await waitFor(() => expect(within(screen.getByTestId('state-node-done')).getByText('2')).toBeInTheDocument())
    expect(screen.queryByRole('article', { name: 'CARD-0005 Shipped last month' })).toBeNull()
    expect(screen.queryByRole('button', { name: /Show older/ })).toBeNull()
    expect(pageQueries).toEqual(['cursor-after-4', 'cursor-after-4'])
  })

  it('drops a page held while an older card was restored and pages on to every card (CARD-2931 review round 2)', async () => {
    let summary = summaryAt('v1', 2)
    const held = deferred()
    const pageQueries: string[] = []
    server.use(
      http.get('/api/boards/board-1', () => HttpResponse.json(summary)),
      ...boardHandlers(),
      http.get('/api/boards/board-1/columns/column-done/cards', async ({ request }) => {
        const before = new URL(request.url).searchParams.get('before') ?? ''
        pageQueries.push(before)
        if (pageQueries.length === 1) {
          await held.promise
          return HttpResponse.json({ cards: [older[1]], total: 2, next: null, pageSize: 1, version: 'v1' })
        }
        return before === 'cursor-after-4'
          ? HttpResponse.json({ cards: [older[0]], total: 3, next: 'cursor-after-5', pageSize: 1, version: 'v2' })
          : HttpResponse.json({ cards: [older[1]], total: 3, next: null, pageSize: 1, version: 'v2' })
      }),
    )
    const { queryClient } = renderBoardRoute('/boards/board-1?state=done')
    await screen.findByRole('article', { name: 'CARD-0004 Shipped already' })

    await userEvent.click(screen.getByRole('button', { name: /Show older · 1 more/ }))
    await waitFor(() => expect(pageQueries).toHaveLength(1))
    summary = summaryAt('v2', 3)
    await act(() => queryClient.invalidateQueries({ queryKey: boardKeys.detailSummary('board-1'), exact: true }))
    expect(await screen.findByRole('article', { name: 'CARD-0005 Shipped last month' })).toBeInTheDocument()
    held.release()

    await userEvent.click(await screen.findByRole('button', { name: /Show older · 1 more/ }))
    expect(await screen.findByRole('article', { name: 'CARD-0006 Shipped last year' })).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /Show older/ })).toBeNull()
    expect(pageQueries).toEqual(['cursor-after-4', 'cursor-after-4', 'cursor-after-5'])
  })

  it('reads the summary again when a page answers under another version, and merges only the matching page (CARD-2931 review round 2)', async () => {
    // No board event came for the archive: the page is newer than the summary, so the summary is the stale one.
    let summaries = 0
    server.use(
      http.get('/api/boards/board-1', () => HttpResponse.json(summaries++ === 0 ? summaryAt('v1', 3) : summaryAt('v2', 2))),
      ...boardHandlers(),
      http.get('/api/boards/board-1/columns/column-done/cards', () =>
        HttpResponse.json({ cards: [older[1]], total: 2, next: null, pageSize: 1, version: 'v2' })),
    )
    renderBoardRoute('/boards/board-1?state=done')
    await screen.findByRole('article', { name: 'CARD-0004 Shipped already' })

    await userEvent.click(screen.getByRole('button', { name: /Show older · 2 more/ }))

    expect(await screen.findByRole('article', { name: 'CARD-0006 Shipped last year' })).toBeInTheDocument()
    await waitFor(() => expect(within(screen.getByTestId('state-node-done')).getByText('2')).toBeInTheDocument())
    expect(summaries).toBe(2)
    expect(screen.queryByRole('button', { name: /Show older/ })).toBeNull()
  })

  it('drops a page held across a member swap with the same count, and shows B not A (CARD-2931 review round 3)', async () => {
    // A tracker sync finished B with an older time stamp while A was archived: count and cursor stay, only the member
    // fingerprint in the version changes. The held answer with A, released after the replacement, must not show A.
    const swapped = card({ id: 'card-7', identifier: 'CARD-0007', boardColumnId: 'column-done', status: 'Done', title: 'Finished by the tracker', completedAt: '2025-12-01T00:00:00Z' })
    let summary = summaryAt('3_fingerprint-with-a', 3)
    const held = deferred()
    const pageQueries: string[] = []
    server.use(
      http.get('/api/boards/board-1', () => HttpResponse.json(summary)),
      ...boardHandlers(),
      http.get('/api/boards/board-1/columns/column-done/cards', async ({ request }) => {
        pageQueries.push(new URL(request.url).searchParams.get('before') ?? '')
        if (pageQueries.length === 1) {
          await held.promise
          return HttpResponse.json({ cards: [older[0], older[1]], total: 3, next: null, pageSize: 2, version: '3_fingerprint-with-a' })
        }
        return HttpResponse.json({ cards: [swapped, older[1]], total: 3, next: null, pageSize: 2, version: '3_fingerprint-with-b' })
      }),
    )
    const { queryClient } = renderBoardRoute('/boards/board-1?state=done')
    await screen.findByRole('article', { name: 'CARD-0004 Shipped already' })

    await userEvent.click(screen.getByRole('button', { name: /Show older · 2 more/ }))
    await waitFor(() => expect(pageQueries).toHaveLength(1))
    summary = summaryAt('3_fingerprint-with-b', 3)
    await act(() => queryClient.invalidateQueries({ queryKey: boardKeys.detailSummary('board-1'), exact: true }))
    expect(await screen.findByRole('article', { name: 'CARD-0007 Finished by the tracker' })).toBeInTheDocument()
    held.release()

    await waitFor(() => expect(pageQueries).toEqual(['cursor-after-4', 'cursor-after-4']))
    await new Promise((resolve) => setTimeout(resolve, 50))
    expect(screen.getByRole('article', { name: 'CARD-0007 Finished by the tracker' })).toBeInTheDocument()
    expect(screen.queryByRole('article', { name: 'CARD-0005 Shipped last month' })).toBeNull()
    expect(screen.getByRole('article', { name: 'CARD-0006 Shipped last year' })).toBeInTheDocument()
  })

  it('re-reads the summary at most once per 2 seconds while the column keeps changing (CARD-2931 review round 3)', async () => {
    // Every page answers under a newer version than the summary it was asked under, as with cards changing all the time.
    let summaries = 0
    server.use(
      http.get('/api/boards/board-1', () => HttpResponse.json(summaryAt(`v${++summaries}`, 3))),
      ...boardHandlers(),
      http.get('/api/boards/board-1/columns/column-done/cards', () =>
        HttpResponse.json({ cards: [older[0]], total: 3, next: null, pageSize: 1, version: `v${summaries + 1}` })),
    )
    renderBoardRoute('/boards/board-1?state=done')
    await screen.findByRole('article', { name: 'CARD-0004 Shipped already' })
    await userEvent.click(screen.getByRole('button', { name: /Show older · 2 more/ }))

    await waitFor(() => expect(summaries).toBe(2))
    await new Promise((resolve) => setTimeout(resolve, 1_200))
    expect(summaries).toBe(2)
    await waitFor(() => expect(summaries).toBe(3), { timeout: 2_000 })
  }, 10_000)

  it('hides Show older when the server says no card is left, whatever the count says (CARD-2931 review round 2)', async () => {
    server.use(
      ...boardHandlers(summaryAt('v1', 9)),
      http.get('/api/boards/board-1/columns/column-done/cards', () =>
        HttpResponse.json({ cards: older, total: 9, next: null, pageSize: 200, version: 'v1' })),
    )
    renderBoardRoute('/boards/board-1?state=done')
    await screen.findByRole('article', { name: 'CARD-0004 Shipped already' })

    await userEvent.click(screen.getByRole('button', { name: /Show older · 8 more/ }))

    expect(await screen.findByRole('article', { name: 'CARD-0006 Shipped last year' })).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /Show older/ })).toBeNull()
  })

  it('opens a linked card the summary did not send by fetching it on its own', async () => {
    server.use(
      ...boardHandlers(cappedBoard()),
      http.get('/api/cards/card-6', () => HttpResponse.json(older[1])),
    )
    renderBoardRoute('/boards/board-1?card=card-6')

    const cardPage = await screen.findByTestId('card-detail-page')
    expect(within(cardPage).getByRole('heading', { name: 'Shipped last year' })).toBeInTheDocument()
  })

  it('on one board fetches a linked card a cached All view still holds but this board no longer sends (CARD-2931 review F5)', async () => {
    const stale = cappedBoard()
    stale.columns[3].cards = [...stale.columns[3].cards, older[1]]
    let summaries = 0
    server.use(
      http.get('/api/boards/board-1', () => HttpResponse.json(summaries++ === 0 ? stale : cappedBoard())),
      ...boardHandlers(cappedBoard()),
      http.get('/api/cards/card-6', () => HttpResponse.json(older[1])),
    )
    renderBoardRoute('/boards')
    expect(await screen.findByText('Shipped last year')).toBeInTheDocument()

    act(() => {
      window.history.pushState({}, '', '/boards/board-1?card=card-6')
      window.dispatchEvent(new PopStateEvent('popstate'))
    })

    const cardPage = await screen.findByTestId('card-detail-page')
    expect(within(cardPage).getByRole('heading', { name: 'Shipped last year' })).toBeInTheDocument()
  })
})

describe('BoardPage board selector', () => {
  it('requests the selected board summary representation', async () => {
    const queries: string[] = []
    server.use(
      http.get('/api/boards/board-1', ({ request }) => {
        queries.push(new URL(request.url).search)
        return HttpResponse.json(board)
      }),
      http.get('/api/boards', () => HttpResponse.json([boardSummary()])),
      http.get('/api/projects', () => HttpResponse.json([])),
      agentDefinitionsHandler(),
    )
    renderBoardRoute('/boards/board-1')
    await screen.findByRole('button', { name: 'New Card' })
    expect(queries).toContain('?view=summary')
  })

  it('opens the card workspace from the card query string and clears it on close', async () => {
    server.use(...boardHandlers())

    renderBoardRoute('/boards/board-1?card=card-1')

    const cardPage = await screen.findByTestId('card-detail-page')
    expect(cardPage).toBeInTheDocument()
    expect(within(cardPage).getByRole('heading', { name: 'Drag me' })).toBeInTheDocument()
    expect(within(cardPage).getByText('#1')).toBeInTheDocument()
    expect(screen.getByTestId('card-detail-sidebar')).toBeInTheDocument()

    await userEvent.click(screen.getByRole('button', { name: 'Close card' }))

    await waitFor(() => expect(window.location.search).toBe(''))
  })

  it('stores the selected card in the URL when a board card opens', async () => {
    server.use(...boardHandlers())

    renderBoardRoute('/boards/board-1?state=backlog')

    await userEvent.click(await screen.findByRole('article', { name: 'CARD-0001 Drag me' }))

    expect(await screen.findByTestId('card-detail-page')).toBeInTheDocument()
    expect(new URLSearchParams(window.location.search).get('card')).toBe('card-1')
  })

  it('keeps /boards on the All selection and shows cards from every board', async () => {
    const supportBoard: BoardDetailDto = {
      ...board,
      id: 'board-2',
      projectId: 'project-2',
      projectName: 'Project Two',
      name: 'Support',
      columns: [
        { ...board.columns[0], id: 'column-2-backlog', cards: [] },
        {
          ...board.columns[1],
          id: 'column-2-active',
          cards: [
            card({
              id: 'card-9',
              identifier: 'CARD-0009',
              boardId: 'board-2',
              boardColumnId: 'column-2-active',
              title: 'Ship API',
              status: 'InProgress',
              labels: ['api'],
            }),
          ],
        },
        { ...board.columns[2], id: 'column-2-review', cards: [] },
        { ...board.columns[3], id: 'column-2-done', cards: [] },
      ],
    }

    server.use(
      http.get('/api/boards', () =>
        HttpResponse.json([
          boardSummary(),
          {
            id: 'board-2',
            projectId: 'project-2',
            projectName: 'Project Two',
            name: 'Support',
            description: '',
            trackerKind: 'Internal',
            maxConcurrentSessions: 1,
            cardCount: 1,
            createdAt: '2026-01-01T00:00:00Z',
            updatedAt: '2026-01-02T00:00:00Z',
          },
        ]),
      ),
      http.get('/api/boards/board-1', () => HttpResponse.json(board)),
      http.get('/api/boards/board-2', () => HttpResponse.json(supportBoard)),
      http.get('/api/projects', () => HttpResponse.json([])),
    )

    window.history.pushState({}, '', '/boards')
    renderWithProviders(<BoardPage />)

    expect(await screen.findByDisplayValue('All')).toBeInTheDocument()
    expect(await screen.findByText('All cards')).toBeInTheDocument()
    expect(await screen.findByRole('article', { name: 'CARD-0001 Drag me' })).toBeInTheDocument()
    expect(await screen.findByRole('article', { name: 'CARD-0009 Ship API' })).toBeInTheDocument()
    expect(screen.getByTestId('board-column-backlog')).toBeInTheDocument()
    expect(screen.getByTestId('board-column-in-progress')).toBeInTheDocument()
    expect(screen.getAllByText('Delivery').length).toBeGreaterThan(0)
    expect(screen.getAllByText('Support').length).toBeGreaterThan(0)

    await userEvent.click(screen.getByDisplayValue('All'))

    expect(await screen.findByText('Project One / Delivery')).toBeInTheDocument()
  })
})

describe('tracker sync button (CARD-0166 S7)', () => {
  it('is hidden on Internal boards', async () => {
    server.use(...boardHandlers())
    renderBoardRoute('/boards/board-1')
    await screen.findByRole('button', { name: 'New Card' })
    expect(screen.queryByRole('button', { name: 'Sync tracker now' })).not.toBeInTheDocument()
  })

  it('shows on GitHubIssues boards and POSTs the per-board sync endpoint', async () => {
    const githubBoard: BoardDetailDto = { ...board, trackerKind: 'GitHubIssues' }
    let syncPosts = 0
    server.use(
      http.get('/api/boards', () => HttpResponse.json([boardSummary(githubBoard)])),
      http.get('/api/boards/board-1', () => HttpResponse.json(githubBoard)),
      http.get('/api/projects', () => HttpResponse.json([])),
      agentDefinitionsHandler(),
      http.post('/api/boards/board-1/tracker/sync', () => {
        syncPosts += 1
        return HttpResponse.json({
          boards: [{
            boardId: 'board-1',
            boardName: 'Delivery',
            issuesPulled: 2,
            commentsIn: 0,
            commentsOut: 1,
            labelsChanged: 1,
            stateChanges: 0,
            creates: 0,
            skips: [],
          }],
          concurrentRunSkipped: false,
        })
      }),
    )
    renderBoardRoute('/boards/board-1')
    const syncButton = await screen.findByRole('button', { name: 'Sync tracker now' })
    await userEvent.click(syncButton)
    await waitFor(() => {
      expect(syncPosts).toBe(1)
    })
  })
})
