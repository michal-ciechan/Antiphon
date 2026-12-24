import { HttpResponse, http } from 'msw'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { ReviewRunDetailDto, ReviewRunSummaryDto } from '../../api/reviewEngine'
import { renderWithProviders, screen, settleQueries, userEvent, waitFor, within } from '../../test/utils'
import { server } from '../../test/mocks/server'
import { createFakeReviewApi } from './fake/fakeReviewApi'
import { runIdFor } from './fake/seed'
import { ReviewQueuePage } from './ReviewQueuePage'
import { ReviewRunsPage } from './ReviewRunsPage'
import { fakeReviewApi, forceReviewApiMode } from './reviewApi'
import { RunHeader } from './run/RunHeader'
import { TimelineTab } from './run/TimelineTab'
import { RunsBoard } from './runs/RunsBoard'
import { RunsKpiStrip } from './runs/RunsKpiStrip'
import { RunsTable } from './runs/RunsTable'
import { useReviewUiStore } from './useReviewUiStore'

// GitHub #90: a run parked on a gate names which gate in every surface that lists it.
const now = Date.parse('2026-11-30T12:00:00Z')
const fake = createFakeReviewApi({ latencyMs: 0, now: () => now })
const MERGE = { id: 'g-merge', kind: 'MergeGate' as const, nodeId: 'merge-gate', title: 'Merge gate', assignee: 'Hugo Martin', openedAt: '2026-11-30T11:00:00Z' }

async function seededRun(pr: number): Promise<ReviewRunDetailDto> {
  return fake.getRun(runIdFor(pr))
}

/** A parked run at the merge gate, and the same run with no `openGate` (an older server). */
async function parked(): Promise<{ withGate: ReviewRunSummaryDto; without: ReviewRunSummaryDto }> {
  const run = await seededRun(612)
  const withGate: ReviewRunSummaryDto = { ...run, status: 'AtGate', stage: 'HumanGate', waitingOn: 'Humans', openGate: MERGE }
  return { withGate, without: { ...withGate, id: `${run.id}-x`, openGate: undefined } }
}

afterEach(() => {
  forceReviewApiMode(null)
  vi.restoreAllMocks()
  window.history.replaceState(null, '', '/')
})

describe('GH90 open gate surfaces', () => {
  it('GH90_runs_table_and_board_name_the_gate_and_keep_human_gate_without_one', async () => {
    const { withGate, without } = await parked()
    const table = renderWithProviders(<RunsTable runs={[withGate]} now={now} />)
    expect(screen.getByText('At merge gate')).toBeInTheDocument()
    table.unmount()
    const board = renderWithProviders(<RunsBoard runs={[withGate]} now={now} />)
    expect(screen.getByText('At merge gate')).toBeInTheDocument()
    board.unmount()
    renderWithProviders(<RunsTable runs={[without]} now={now} />)
    expect(screen.getByText('Human gate')).toBeInTheDocument()
    expect(screen.queryByText(/^At merge gate/)).not.toBeInTheDocument()
  })

  it('GH90_run_header_names_the_decision_and_who_it_waits_for', async () => {
    const base = await seededRun(612)
    const run = { ...base, stage: 'HumanGate' as const, openGate: MERGE, gates: base.gates.map((g) => ({ ...g, kind: 'MergeGate' as const,
      status: 'Assigned' as const, assigneeLogin: 'hmartin', assigneeDisplayName: 'Hugo Martin' })) }
    renderWithProviders(<RunHeader run={run} now={now} onRefresh={() => {}} refreshing={false} />)
    const moves = screen.getByTestId('run-moves')
    expect(moves).toHaveTextContent('Hugo Martin')
    expect(moves).toHaveTextContent('Someone has to confirm the merge.')
  })

  it('GH90_kpi_waiting_on_humans_names_the_open_gates', async () => {
    const { withGate, without } = await parked()
    const approval = { ...withGate, id: 'r2', openGate: { ...MERGE, id: 'g2', kind: 'ApprovalGate' as const, title: 'Approval gate' } }
    const kpis = await fake.getKpis()
    renderWithProviders(<RunsKpiStrip kpis={kpis} runs={[withGate, { ...withGate, id: 'r3' }, approval, without]} />)
    expect(screen.getByTestId('review-kpi-gates')).toHaveTextContent('2 merge gate · 1 approval gate')
  })

  it('GH90_kpi_keeps_its_text_when_no_run_carries_open_gate', async () => {
    const { without } = await parked()
    renderWithProviders(<RunsKpiStrip kpis={await fake.getKpis()} runs={[without]} />)
    expect(screen.getByText('parked on a gate, no seat held')).toBeInTheDocument()
    expect(screen.queryByTestId('review-kpi-gates')).not.toBeInTheDocument()
  })

  it('GH90_queue_row_names_the_bot_round_limit_review', async () => {
    forceReviewApiMode('http')
    const queue = await fake.getQueue('All')
    server.use(
      http.get('/api/review-me', () => HttpResponse.json({ login: 'asmith', displayName: 'A Smith', teams: ['payments-core'] })),
      http.get('/api/review-queue', () => HttpResponse.json(queue)),
    )
    useReviewUiStore.getState().setQueueScope('All')
    const { queryClient } = renderWithProviders(<ReviewQueuePage />)
    await settleQueries(queryClient)
    const row = await screen.findByTestId(`review-queue-row-${runIdFor(612)}`)
    expect(within(row).getByText('Human review (bot-round limit)')).toBeInTheDocument()
    expect(within(row).queryByText('Review gate')).not.toBeInTheDocument()
  })

  it('GH90_timeline_park_names_the_open_gate', async () => {
    const seeded = await seededRun(612)
    const run = { ...seeded, openGate: { ...MERGE, kind: 'ReviewGate' as const, nodeId: 'human-review', title: 'Human review (bot-round limit)' } }
    renderWithProviders(<TimelineTab run={run} now={now} />)
    expect(screen.getByText(/parked .* on Human review \(bot-round limit\)/)).toBeInTheDocument()
    expect(screen.queryByText(/parked .* on human-review/)).not.toBeInTheDocument()
  })

  it('GH90_runs_gate_filter_restores_from_the_url_and_sends_gate', async () => {
    forceReviewApiMode('fake')
    const list = vi.spyOn(fakeReviewApi, 'listRuns')
    window.history.replaceState(null, '', '/reviews?gate=ApprovalGate')
    renderWithProviders(<ReviewRunsPage />)
    const select = await screen.findByTestId('review-runs-gate-filter')
    expect(select).toHaveValue('Approval gate')
    await waitFor(() => expect(list).toHaveBeenCalledWith(expect.objectContaining({ gate: 'ApprovalGate' })))

    const user = userEvent.setup()
    await user.click(select)
    await user.click(await screen.findByRole('option', { name: 'Merge gate' }))
    await waitFor(() => expect(window.location.search).toBe('?gate=MergeGate'))
    await waitFor(() => expect(list).toHaveBeenCalledWith(expect.objectContaining({ gate: 'MergeGate' })))
  })
})
