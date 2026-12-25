import { HttpResponse, http } from 'msw'
import { Route, Routes } from 'react-router'
import { afterEach, beforeEach, expect, test } from 'vitest'
import { pasteInto, renderWithProviders, screen, settleQueries, userEvent, waitFor, within } from '../../../test/utils'
import { server } from '../../../test/mocks/server'
import type { ReviewRunDetailDto } from '../../../api/reviewEngine'
import { createSeed, runIdFor } from '../fake/seed'
import { ReviewRunPage } from '../ReviewRunPage'
import { forceReviewApiMode } from '../reviewApi'

const now = Date.parse('2026-11-30T12:00:00Z')
const seedRuns = createSeed(now).runs
const seeded = (pr: number) => seedRuns.find((run) => run.id === runIdFor(pr))!

/** Serves one run over MSW and records each close request body. */
function serveRun(initial: ReviewRunDetailDto) {
  let run = initial
  const closes: unknown[] = []
  server.use(
    http.get('/api/review-me', () => HttpResponse.json({ login: 'asmith', displayName: 'A Smith', teams: [] })),
    http.get('/api/review-runs/:id', () => HttpResponse.json(run)),
    http.get('/api/review-runs/:id/findings', () => HttpResponse.json({ items: [], total: 0 })),
    http.post('/api/review-runs/:id/close', async ({ request }) => {
      closes.push(await request.json())
      run = { ...run, status: 'Closed', stage: 'Done', waitingOn: null }
      return HttpResponse.json(run)
    }),
  )
  return closes
}

function renderRun(run: ReviewRunDetailDto) {
  window.history.replaceState(null, '', '/reviews/' + run.id)
  return renderWithProviders(
    <Routes>
      <Route path="/reviews/:runId" element={<ReviewRunPage />} />
    </Routes>,
  )
}

beforeEach(() => forceReviewApiMode('http'))
afterEach(() => forceReviewApiMode(null))

test('GH56_close_action_sends_the_reason_and_the_run_renders_closed', async () => {
  const open = seeded(612)
  expect(['Closed', 'Merged']).not.toContain(open.status)
  const closes = serveRun(open)
  const { queryClient } = renderRun(open)
  const user = userEvent.setup()
  await settleQueries(queryClient)

  await user.click(screen.getByTestId('run-more-actions'))
  await user.click(await screen.findByTestId('review-run-close'))
  await pasteInto(screen.getByTestId('review-close-reason'), 'Superseded by #613.')
  expect(screen.getByText(/19\/2000/)).toBeInTheDocument()
  await user.click(screen.getByTestId('review-close-submit'))
  await settleQueries(queryClient)

  expect(closes).toEqual([{ reason: 'Superseded by #613.' }])
  const header = screen.getByTestId('review-run-header')
  expect(within(header).getByText('Closed')).toBeInTheDocument()
  await user.click(screen.getByTestId('run-more-actions'))
  expect(await screen.findByText('This review')).toBeInTheDocument()
  expect(screen.queryByTestId('review-run-close')).not.toBeInTheDocument()
})

// GitHub #373
test('stop ends only the round, says so, and still leads to closing the review', async () => {
  const running = { ...seedRuns.find((run) => run.status === 'Running')!, usualRoundSeconds: null }
  serveRun(running)
  const stops: unknown[] = []
  server.use(http.post('/api/review-runs/:id/stop-round', async ({ request }) => {
    stops.push(await request.json())
    return HttpResponse.json({ ...running, status: 'AwaitingFixes', stage: 'AwaitingFixes', waitingOn: 'Author',
      stoppedRound: { round: running.round, by: 'asmith', at: new Date(now).toISOString(), reason: 'Wrong branch' } })
  }))
  const { queryClient } = renderRun(running)
  await settleQueries(queryClient)

  await userEvent.click(within(screen.getByTestId('run-live-panel')).getByRole('button', { name: 'Stop' }))
  await userEvent.click(await screen.findByRole('button', { name: 'Close the whole review' }))
  expect(await screen.findByTestId('review-close-form')).toBeInTheDocument()
  await userEvent.click(screen.getByRole('button', { name: 'Cancel' }))

  await userEvent.click(within(screen.getByTestId('run-live-panel')).getByRole('button', { name: 'Stop' }))
  await pasteInto(await screen.findByTestId('review-stop-reason'), 'Wrong branch')
  await userEvent.click(screen.getByTestId('review-stop-submit'))
  await waitFor(() => expect(stops).toEqual([{ reason: 'Wrong branch' }]))
})

test('GH56_close_action_is_not_offered_on_a_merged_run', async () => {
  const merged = seeded(2279)
  expect(merged.status).toBe('Merged')
  serveRun(merged)
  const { queryClient } = renderRun(merged)
  await settleQueries(queryClient)

  await userEvent.click(screen.getByTestId('run-more-actions'))
  const download = await screen.findByRole('menuitem', { name: 'Download everything' })
  expect(screen.queryByTestId('review-run-close')).not.toBeInTheDocument()
  await userEvent.click(download)
  expect(await screen.findByRole('link', { name: 'Download zip' })).toHaveAttribute('href', `/api/review-runs/${merged.id}/artifacts.zip`)
})

test('GH56_close_refused_as_merged_shows_already_merged', async () => {
  const open = seeded(612)
  serveRun(open)
  server.use(
    http.post('/api/review-runs/:id/close', () =>
      HttpResponse.json(
        { type: 'about:blank', title: 'Conflict', status: 409, detail: `Review run ${open.id} is Merged; a merged run stays merged.`, code: 'review_run_finished' },
        { status: 409, headers: { 'Content-Type': 'application/problem+json' } },
      ),
    ),
  )
  const { queryClient } = renderRun(open)
  const user = userEvent.setup()
  await settleQueries(queryClient)

  await user.click(screen.getByTestId('run-more-actions'))
  await user.click(await screen.findByTestId('review-run-close'))
  await user.click(screen.getByTestId('review-close-submit'))
  await settleQueries(queryClient)

  expect(within(screen.getByTestId('review-close-error')).getByText('This run is already merged.')).toBeInTheDocument()
})
