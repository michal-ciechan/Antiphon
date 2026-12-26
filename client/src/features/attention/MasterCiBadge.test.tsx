import { HttpResponse, http } from 'msw'
import { describe, expect, it, vi } from 'vitest'
import type { AttentionItemDto, AttentionKind } from '../../api/attention'
import { SuggestionContext } from '../../shared/suggestions'
import { server } from '../../test/mocks/server'
import { renderWithProviders, screen, within } from '../../test/utils'
import { AttentionPanel } from './AttentionPanel'
import { masterCiBadge, visualOf } from './attentionVisuals'

vi.mock('@mantine/notifications', () => ({ notifications: { show: vi.fn() } }))

const master: AttentionItemDto = {
  kind: 'MasterCiFailed' as AttentionKind,
  severity: 'Error',
  title: 'Master CI red: run #4821',
  headline: 'CI run #4821 (attempt 1) on master commit 474fb943207 ended failure.',
  evidence: 'conclusion=failure',
  sinceUtc: '2026-12-21T13:40:00Z',
  taskId: null,
  sessionId: null,
  agentId: null,
  messageId: null,
  subtreeCostUsd: null,
  actions: [],
}

const known: AttentionItemDto = {
  ...master,
  kind: 'ChecksSpent',
  severity: 'Warning',
  title: 'Known row stays',
  headline: 'budget spent',
}

function show(on: string[]) {
  server.use(http.get('/api/attention', () => HttpResponse.json({
    generatedAt: '2026-12-21T15:10:00Z',
    runnerConsulted: true,
    items: [master, known],
  })))
  renderWithProviders(
    <SuggestionContext.Provider value={new Set(on)}>
      <AttentionPanel />
    </SuggestionContext.Provider>,
  )
}

const ciRow = () => screen.findByTestId('attention-row-MasterCiFailed')

describe('CARD-2736 red-tests badge', () => {
  it('keeps the unknown badge while every switch is off', async () => {
    expect(visualOf('MasterCiFailed').label).toBe('Unknown kind')
    expect(masterCiBadge('MasterCiFailed', false, false, false)).toBeNull()
    show([])
    const row = await ciRow()
    expect(row).toHaveTextContent('Unknown kind')
    expect(row).toHaveTextContent('Master CI red: run #4821')
    expect(row).toHaveTextContent('ended failure')
    expect(screen.getByTestId('attention-row-ChecksSpent')).toHaveTextContent('Unwatched')
  })

  it('names the badge only for the switch that is on', async () => {
    show(['master-ci-tests-red'])
    expect(within(await ciRow()).getByText('Tests red')).toBeInTheDocument()
    expect(within(screen.getByTestId('attention-row-MasterCiFailed')).queryByText('Unknown kind')).not.toBeInTheDocument()
    expect(screen.getByTestId('attention-row-ChecksSpent')).toHaveTextContent('Unwatched')
  })

  it('uses Master CI when that switch is the one on', async () => {
    show(['master-ci-named'])
    expect(within(await ciRow()).getByText('Master CI')).toBeInTheDocument()
    expect(within(screen.getByTestId('attention-row-MasterCiFailed')).queryByText('Unknown kind')).not.toBeInTheDocument()
  })

  it('uses GitHub CI when that switch is the one on', async () => {
    show(['master-ci-github'])
    expect(within(await ciRow()).getByText('GitHub CI')).toBeInTheDocument()
  })

  it('shows Tests red when every switch is on, and leaves a different unknown kind alone', async () => {
    expect(masterCiBadge('FutureKind', true, true, true)).toBeNull()
    expect(masterCiBadge('MasterCiFailed', true, true, true)?.label).toBe('Tests red')
    show(['master-ci-tests-red', 'master-ci-named', 'master-ci-github'])
    expect(within(await ciRow()).getByText('Tests red')).toBeInTheDocument()
    expect(within(screen.getByTestId('attention-row-MasterCiFailed')).queryByText('GitHub CI')).not.toBeInTheDocument()
  })
})
