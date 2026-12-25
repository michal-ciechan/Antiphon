import { HttpResponse, http } from 'msw'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { within } from '@testing-library/react'
import type { AgentTaskPipelineDto } from '../../api/agentTasks'
import { SuggestionContext } from '../../shared/suggestions'
import { server } from '../../test/mocks/server'
import { renderWithProviders, screen, settleQueries, userEvent } from '../../test/utils'
import { PipelineStagesPanel } from './PipelineStagesPanel'
import { BUSY_NIGHT, BUSY_NIGHT_DONE, BUSY_NIGHT_NOW } from './pipelineBusyNight'
import { foldRows, foldedCountLine, pipelineTotals, type PipelineRowView } from './pipelineStageModel'

// CARD-2733: the suggestions behind switches. With every switch off the panel is today's; its own tests are unchanged.
vi.mock('@mantine/notifications', () => ({ notifications: { show: vi.fn() } }))

async function show(on: string[], doneCards = BUSY_NIGHT_DONE, dto: AgentTaskPipelineDto = BUSY_NIGHT) {
  server.use(http.get('/api/agent-tasks/pipeline', () => HttpResponse.json(dto)))
  const { queryClient } = renderWithProviders(
    <SuggestionContext.Provider value={new Set(on)}>
      <PipelineStagesPanel doneCards={doneCards} />
    </SuggestionContext.Provider>,
  )
  await settleQueries(queryClient)
}

const stage = (role: string) => within(screen.getByTestId(`pipeline-stage-${role}`))
const taskRows = (role: string) => stage(role).queryAllByTestId(/^pipeline-row-/)

function row(kind: PipelineRowView['kind'], key: string): PipelineRowView {
  return { key, kind, identifier: null, title: key, right: '', color: 'gray', target: { drawer: key }, ariaLabel: key }
}

describe('CARD-2733 pipeline suggestions', () => {
  beforeEach(() => {
    vi.spyOn(Date, 'now').mockReturnValue(BUSY_NIGHT_NOW)
  })

  afterEach(() => {
    vi.restoreAllMocks()
    window.history.pushState({}, '', '/')
  })

  it('the story night is 25 tasks over six stages with one blocked', () => {
    const busy = BUSY_NIGHT.stages.filter((s) => s.inFlight.length + s.blocked.length + s.queued.length + s.ready.length > 0)
    const tasks = busy.flatMap((s) => [...s.inFlight, ...s.blocked, ...s.queued, ...s.ready])
    expect(busy).toHaveLength(6)
    expect(tasks).toHaveLength(25)
    expect(busy.flatMap((s) => s.blocked)).toHaveLength(1)
  })

  it('with every switch off, every row shows and nothing new appears', async () => {
    await show([])
    expect(screen.getAllByTestId(/^pipeline-row-/)).toHaveLength(30)
    expect(screen.queryByTestId('pipeline-totals')).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /^Show (all|fewer|titles)/ })).not.toBeInTheDocument()
  })

  it('pipeline-totals shows done, Backlog and in progress above the slots line', async () => {
    await show(['pipeline-totals'])
    const totals = screen.getByTestId('pipeline-totals')
    expect(totals).toHaveTextContent('9done 24h47done 7 days34in Backlog25in progress')
    expect(totals.compareDocumentPosition(screen.getByTestId('pipeline-strip'))).toBe(Node.DOCUMENT_POSITION_FOLLOWING)
  })

  it('pipeline-totals shows a dash for done numbers the server does not send', async () => {
    server.use(http.get('/api/agent-tasks/pipeline', () => HttpResponse.json(BUSY_NIGHT)))
    const { queryClient } = renderWithProviders(
      <SuggestionContext.Provider value={new Set(['pipeline-totals'])}>
        <PipelineStagesPanel />
      </SuggestionContext.Provider>,
    )
    await settleQueries(queryClient)
    expect(screen.getByTestId('pipeline-totals')).toHaveTextContent('–done 24h–done 7 days34in Backlog25in progress')
  })

  it('pipeline-fold-more keeps two rows and the blocked one, then opens and closes the rest', async () => {
    await show(['pipeline-fold-more'])
    expect(taskRows('TestDesign')).toHaveLength(2)
    expect(taskRows('Plan')).toHaveLength(3)
    expect(taskRows('Code').map((r) => r.getAttribute('aria-label'))).toEqual(['Open #2701 — running', 'Open #2702 — blocked'])
    const more = stage('Code').getByRole('button', { name: 'Show all 8 in Execute' })
    expect(more).toHaveTextContent('6 more3 running · 3 queued')

    await userEvent.click(more)
    expect(taskRows('Code')).toHaveLength(8)
    await userEvent.click(stage('Code').getByRole('button', { name: 'Show fewer in Execute' }))
    expect(taskRows('Code')).toHaveLength(2)
    expect(stage('Investigate').getByRole('button', { name: 'Show all 5 in Backlog candidates' })).toHaveTextContent('3 more')
  })

  it('pipeline-fold-counts folds a busy stage into one line and keeps the blocked row', async () => {
    await show(['pipeline-fold-counts'])
    expect(taskRows('Investigate').filter((r) => !r.dataset.testid?.includes('candidate'))).toHaveLength(2)
    expect(taskRows('Code').map((r) => r.getAttribute('aria-label'))).toEqual(['Open #2702 — blocked'])
    expect(stage('Code').getByRole('button', { name: 'Show all 8 in Execute' })).toHaveTextContent('4 running · 3 queuedShow')
    expect(taskRows('Review')).toHaveLength(0)
    expect(stage('Review').getByRole('button', { name: 'Show all 6 in Review' })).toHaveTextContent('3 running · 2 queued · 1 ready')
    expect(stage('Investigate').getByRole('button', { name: 'Show all 5 in Backlog candidates' })).toHaveTextContent('5 in Backlog')

    await userEvent.click(stage('Review').getByRole('button', { name: 'Show all 6 in Review' }))
    expect(taskRows('Review')).toHaveLength(6)
  })

  it('pipeline-fold-ids shows card numbers that open their task', async () => {
    await show(['pipeline-fold-ids'])
    const chips = within(stage('Code').getByTestId('pipeline-fold-ids')).getAllByRole('button', { name: /^Open/ })
    expect(chips.map((c) => c.textContent)).toEqual(['#2701', '#2704', '#2706', '#2709', '#2712', '#2714', '#2717'])
    expect(taskRows('Code').filter((r) => r.getAttribute('aria-label')?.endsWith('blocked'))).toHaveLength(1)

    await userEvent.click(chips[1])
    expect(new URLSearchParams(window.location.search).get('task')).toBe(BUSY_NIGHT.stages.find((s) => s.role === 'Code')!.inFlight[1].taskId)
    await userEvent.click(stage('Code').getByRole('button', { name: 'Show titles in Execute' }))
    expect(stage('Code').queryByTestId('pipeline-fold-ids')).not.toBeInTheDocument()
  })
})

describe('CARD-2733 pipeline model', () => {
  it('foldRows leaves a short list whole and keeps every blocked row of a busy one', () => {
    const short = [row('inFlight', 'a'), row('queued', 'b')]
    expect(foldRows(short)).toEqual({ shown: short, folded: [] })

    const busy = [row('inFlight', 'a'), row('inFlight', 'b'), row('blocked', 'c'), row('blocked', 'd'), row('blocked', 'e'), row('queued', 'f')]
    const { shown, folded } = foldRows(busy)
    expect(shown.map((r) => r.key)).toEqual(['c', 'd', 'e'])
    expect(folded.map((r) => r.key)).toEqual(['a', 'b', 'f'])
    expect(foldRows(busy.slice(0, 4)).shown.map((r) => r.key)).toEqual(['c', 'd'])
    expect(foldRows(busy.slice(0, 3))).toEqual({ shown: busy.slice(0, 3), folded: [] })
    expect(foldedCountLine(folded)).toBe('2 running · 1 queued')
  })

  it('pipelineTotals counts a card once across stages and a task without a card alone', () => {
    const code = BUSY_NIGHT.stages.find((s) => s.role === 'Code')!
    const plan = BUSY_NIGHT.stages.find((s) => s.role === 'Plan')!
    const dto: AgentTaskPipelineDto = {
      ...BUSY_NIGHT,
      stages: [
        { ...plan, inFlight: [plan.inFlight[0]], queued: [] },
        { ...code, inFlight: [{ ...code.inFlight[0], card: plan.inFlight[0].card }, { ...code.inFlight[1], card: null }], blocked: [], queued: [] },
      ],
    }
    expect(pipelineTotals(dto)).toEqual({ done24h: null, done7d: null, backlog: 34, inProgress: 2 })
  })
})
