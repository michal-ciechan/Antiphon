import { HttpResponse, http } from 'msw'
import { afterEach, beforeEach, expect, test } from 'vitest'
import { renderWithProviders, screen, userEvent, waitFor } from '../../../test/utils'
import { server } from '../../../test/mocks/server'
import type { ReviewPendingRoundDto, ReviewRunDetailDto } from '../../../api/reviewEngine'
import { createSeed, runIdFor } from '../fake/seed'
import { forceReviewApiMode } from '../reviewApi'
import { RunsTable } from '../runs/RunsTable'
import { PendingRoundTimer } from './PendingRoundTimer'
import { fmtLeft, fmtWait, pendingRoundLines } from './pendingRound'

// GitHub #308: the pending debounced round as one control: a timer with the time left, a tooltip that says why and when, and a click
// that reviews the latest changes now.
const seedRuns = createSeed(Date.parse('2026-11-30T12:00:00Z')).runs
const REVIEWED = 'abc1234000000000000000000000000000000000'
const LATEST = 'def5678000000000000000000000000000000000'

function pending(over: Partial<ReviewPendingRoundDto> = {}): ReviewPendingRoundDto {
  const now = Date.now()
  return {
    latestHead: LATEST,
    reviewedHead: REVIEWED,
    // 3h 12m, less a few seconds for the test to run.
    dueAt: new Date(now + 192 * 60_000 - 5_000).toISOString(),
    maxDueAt: null,
    debounceSeconds: 14400,
    updatesSinceReview: 3,
    lastPushAt: new Date(now - 48 * 60_000).toISOString(),
    lastPushBy: 'dana',
    paused: false,
    ...over,
  }
}

const run = (over: Partial<ReviewRunDetailDto> = {}): ReviewRunDetailDto => ({
  ...seedRuns.find((r) => r.id === runIdFor(612))!,
  dryRun: false,
  paused: null,
  behindHeadSha: null,
  behindSince: null,
  pendingRound: pending(),
  ...over,
})

beforeEach(() => forceReviewApiMode('http'))
afterEach(() => forceReviewApiMode(null))

test('C308_time_left_is_in_short_units', () => {
  expect(fmtLeft(0)).toBe('now')
  expect(fmtLeft(30_000)).toBe('<1m')
  expect(fmtLeft(45 * 60_000)).toBe('45m')
  expect(fmtLeft(192 * 60_000)).toBe('3h 12m')
  expect(fmtLeft(4 * 3_600_000)).toBe('4h')
  expect(fmtLeft(51 * 3_600_000)).toBe('2d 3h')
  expect(fmtWait(14400)).toBe('4h')
  expect(fmtWait(90)).toBe('2m')
  expect(fmtWait(30)).toBe('30s')
})

test('C308_the_tooltip_says_why_when_how_many_updates_and_the_maximum', () => {
  const now = Date.parse('2026-12-16T12:08:00Z')
  const lines = pendingRoundLines(pending({
    dueAt: '2026-12-16T15:20:00Z', lastPushAt: '2026-12-16T11:20:00Z', maxDueAt: '2026-12-16T19:00:00Z',
  }), now, true)
  expect(lines[0]).toMatch(/^Waiting 4h after the last push before reviewing again\. Next round at .+ \(in 3h 12m\)\.$/)
  expect(lines[1]).toBe('3 updates since the last review (abc1234 → def5678), last push 48m ago by dana.')
  expect(lines[2]).toMatch(/^Max wait reached at .+\.$/)
  expect(lines[3]).toBe('Click to review the changes now.')

  const noClick = pendingRoundLines(pending({ dueAt: '2026-12-16T15:20:00Z', lastPushAt: null, paused: true }), now, false)
  expect(noClick[0]).toBe('Automatic rounds are paused: this round is refused when it falls due unless they resume first.')
  expect(noClick[1]).toBe('3 updates since the last review (abc1234 → def5678).')
  expect(noClick.at(-1)).toBe('Ask the author or a maintainer to review now.')
})

test('C308_a_runs_row_shows_the_timer_and_a_click_reviews_now_without_opening_the_run', async () => {
  const rounds: unknown[] = []
  server.use(http.post('/api/review-runs/:id/rounds', async ({ request }) => {
    rounds.push(await request.json())
    return HttpResponse.json(run({ pendingRound: null, status: 'Queued' }))
  }))
  window.history.replaceState(null, '', '/reviews')
  renderWithProviders(<RunsTable runs={[run(), run({ id: 'idle', pendingRound: null })]} now={Date.now()} />)
  const timers = screen.getAllByTestId('review-run-pending-round')
  expect(timers).toHaveLength(1)
  expect(timers[0]).toHaveTextContent('3h 12m')
  expect(timers[0]).toBeEnabled()

  const user = userEvent.setup()
  await user.hover(timers[0])
  expect(await screen.findByText(/^Waiting 4h after the last push before reviewing again\./)).toBeInTheDocument()
  expect(screen.getByText('Click to review the changes now.')).toBeInTheDocument()

  await user.click(timers[0])
  await waitFor(() => expect(rounds).toEqual([{}]))
  expect(window.location.pathname).toBe('/reviews')
})

test('C308_a_paused_pending_round_shows_paused_and_no_round_hides_the_timer', () => {
  const { unmount } = renderWithProviders(<PendingRoundTimer run={run({ pendingRound: pending({ paused: true }) })} />)
  expect(screen.getByTestId('review-run-pending-round')).toHaveTextContent('Paused')
  unmount()
  renderWithProviders(<PendingRoundTimer run={run({ pendingRound: null })} />)
  expect(screen.queryByTestId('review-run-pending-round')).not.toBeInTheDocument()
})
