import { HttpResponse, http } from 'msw'
import { Route, Routes } from 'react-router'
import { afterEach, beforeEach, expect, test, vi } from 'vitest'
import { pasteInto, renderWithProviders, screen, settleQueries, userEvent, within } from '../../../test/utils'
import { server } from '../../../test/mocks/server'
import type { ReviewGateDto, ReviewRunDetailDto } from '../../../api/reviewEngine'
import { createSeed, runIdFor } from '../fake/seed'
import { ReviewRunPage } from '../ReviewRunPage'
import { ReviewQueuePage } from '../ReviewQueuePage'
import { forceReviewApiMode } from '../reviewApi'
import { RunsTable } from '../runs/RunsTable'
import { QueuePauseAction, ReviewLatestButton } from './RunPauseControls'
import { fmtUntil, gateRoundRefusal, newCommitsText, openHumanGate } from './runPause'

// CARD-2540 (GitHub #297): pause and resume automatic re-review from the run page, the paused state where runs are listed, and
// "Sync from code host" apart from "Review latest changes".
const now = Date.parse('2026-11-30T12:00:00Z')
const seedRuns = createSeed(now).runs
const open = (): ReviewRunDetailDto => ({
  ...seedRuns.find((run) => run.id === runIdFor(612))!,
  dryRun: false,
  paused: null,
  behindHeadSha: null,
  behindSince: null,
})
const PAUSE = { by: 'asmith', at: '2026-11-30T11:00:00Z', reason: 'pairing on it' }
const HEAD = 'ef50a8c81eb0000000000000000000000000000a'

/** Serves one run over MSW and records each pause, resume, round and sync request. */
function serveRun(initial: ReviewRunDetailDto) {
  let run = initial
  const calls: { path: string; body?: unknown }[] = []
  server.use(
    http.get('/api/review-me', () => HttpResponse.json({ login: 'asmith', displayName: 'A Smith', teams: [] })),
    http.get('/api/review-queue', () => HttpResponse.json({
      items: [{ run, gate: run.gates[0], ageWorkingMinutes: 12, slaWorkingMinutes: 240, slaState: 'Ok' }], total: 1,
    })),
    http.get('/api/review-queue-sections', () => HttpResponse.json({ sections: [], state: {} })),
    http.get('/api/review-queue-filters', () => HttpResponse.json({ filters: [], saved: [], on: {}, qualifiers: [] })),
    http.get('/api/review-runs/:id', () => HttpResponse.json(run)),
    http.get('/api/review-runs/:id/findings', () => HttpResponse.json({ items: [], total: 0 })),
    http.post(`/api/review-runs/${initial.id}/pause`, async ({ request }) => {
      const body = (await request.json()) as { reason?: string | null }
      calls.push({ path: 'pause', body })
      run = { ...run, paused: { by: 'asmith', at: '2026-11-30T11:59:00Z', reason: body.reason ?? null } }
      return HttpResponse.json(run)
    }),
    http.post(`/api/review-runs/${initial.id}/resume`, async ({ request }) => {
      calls.push({ path: 'resume', body: await request.json() })
      run = { ...run, paused: null }
      return HttpResponse.json(run)
    }),
    http.post('/api/review-runs/:id/rounds', async ({ request }) => {
      calls.push({ path: 'rounds', body: await request.json() })
      run = { ...run, round: run.round + 1, behindHeadSha: null, behindSince: null, status: 'Queued' }
      return HttpResponse.json(run)
    }),
    http.post('/api/review-runs/:id/refresh', () => {
      calls.push({ path: 'refresh' })
      return new HttpResponse(null, { status: 202 })
    }),
  )
  return calls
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

test('C2540_pause_with_a_reason_shows_who_and_why_and_resume_clears_it', async () => {
  const calls = serveRun(open())
  const { queryClient } = renderRun(open())
  const user = userEvent.setup()
  await settleQueries(queryClient)
  expect(screen.queryByTestId('review-run-paused')).not.toBeInTheDocument()

  await user.click(screen.getByTestId('review-run-pause'))
  await pasteInto(screen.getByTestId('review-pause-reason'), 'pairing on it')
  await user.click(screen.getByTestId('review-pause-submit'))
  await settleQueries(queryClient)

  expect(calls).toEqual([{ path: 'pause', body: { reason: 'pairing on it' } }])
  const banner = screen.getByTestId('review-run-paused')
  expect(banner).toHaveTextContent('Auto re-review paused by')
  expect(banner).toHaveTextContent('asmith')
  expect(banner).toHaveTextContent('pairing on it')
  expect(banner).toHaveTextContent('New commits start no round')
  expect(screen.queryByTestId('review-run-pause')).not.toBeInTheDocument()

  await user.click(within(banner).getByTestId('review-run-resume'))
  expect(screen.getByTestId('review-resume-reason')).toHaveAttribute('maxlength', '500')
  expect(screen.queryByTestId('review-pause-until')).not.toBeInTheDocument()
  await pasteInto(screen.getByTestId('review-resume-reason'), '  ready for @team  ')
  await user.click(screen.getByTestId('review-resume-submit'))
  await settleQueries(queryClient)
  expect(calls.map((c) => c.path)).toEqual(['pause', 'resume'])
  expect(calls[1].body).toEqual({ reason: 'ready for @team' })
  expect(screen.queryByTestId('review-run-paused')).not.toBeInTheDocument()
  expect(screen.getByTestId('review-run-pause')).toBeInTheDocument()
})

test('C2555_resume_waits_for_confirmation_and_the_reason_is_optional', async () => {
  const run = { ...open(), paused: PAUSE }
  const calls = serveRun(run)
  const { queryClient } = renderRun(run)
  const user = userEvent.setup()
  await settleQueries(queryClient)
  await user.click(screen.getByTestId('review-run-resume'))
  await pasteInto(screen.getByTestId('review-resume-reason'), 'cancelled')
  await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Cancel' }))
  expect(calls).toEqual([])
  await user.click(screen.getByTestId('review-run-resume'))
  expect(screen.getByTestId('review-resume-reason')).toHaveValue('')
  await user.click(screen.getByTestId('review-resume-submit'))
  await settleQueries(queryClient)
  expect(calls).toEqual([{ path: 'resume', body: { reason: null } }])
  expect(screen.queryByTestId('review-run-paused')).not.toBeInTheDocument()
})

test('C2540_review_latest_changes_starts_a_round_on_the_head_and_sync_is_its_own_button', async () => {
  // GitHub #310: run 612 waits at its bot-round-limit gate, where the click decides the gate as Another round, so the viewer here may
  // decide it (as the author they could not, and the button would be disabled).
  const behind = {
    ...open(), paused: PAUSE, behindHeadSha: HEAD, behindSince: '2026-11-30T11:30:00Z',
    gates: open().gates.map((g) => ({ ...g, viewerCanDecide: true, viewerCannotDecideReason: null })),
  }
  const calls = serveRun(behind)
  const { queryClient } = renderRun(behind)
  const user = userEvent.setup()
  await settleQueries(queryClient)

  const header = screen.getByTestId('review-run-header')
  expect(within(header).queryByRole('button', { name: 'Refresh' })).not.toBeInTheDocument()
  const sync = within(header).getByRole('button', { name: 'Sync from code host' })
  expect(screen.getByTestId('review-run-paused')).toHaveTextContent('New commits since the last review (ef50a8c)')

  await user.click(within(header).getByRole('button', { name: 'Review latest changes' }))
  await settleQueries(queryClient)
  expect(calls).toEqual([{ path: 'rounds', body: {} }])
  // The round leaves the PR paused: the banner stays, and the button goes once the run reviews the head.
  expect(screen.getByTestId('review-run-paused')).toHaveTextContent('pairing on it')
  expect(within(header).queryByRole('button', { name: 'Review latest changes' })).not.toBeInTheDocument()

  await user.click(sync)
  await settleQueries(queryClient)
  expect(calls.map((c) => c.path)).toEqual(['rounds', 'refresh'])
})

test('C2540_review_latest_changes_shows_when_the_head_moved_whatever_the_pause', async () => {
  const behind = { ...open(), behindHeadSha: HEAD, behindSince: '2026-11-30T11:30:00Z' }
  serveRun(behind)
  const { queryClient } = renderRun(behind)
  await settleQueries(queryClient)
  const header = screen.getByTestId('review-run-header')
  expect(within(header).getByRole('button', { name: 'Review latest changes' })).toBeInTheDocument()
  expect(screen.queryByTestId('review-run-paused')).not.toBeInTheDocument()
})

test('C2540_runs_table_marks_a_paused_run_with_who_and_why', async () => {
  renderWithProviders(<RunsTable runs={[{ ...open(), paused: PAUSE }, { ...open(), id: 'other' }]} now={now} />)
  const badge = screen.getByTestId('review-run-paused-badge')
  expect(badge).toHaveTextContent('⏸')
  expect(screen.getAllByTestId('review-run-paused-badge')).toHaveLength(1)
  await userEvent.setup().hover(badge)
  expect(await screen.findByText('Auto re-review paused by asmith · pairing on it')).toBeInTheDocument()
})

// GitHub #297: an auto-resume time on the pause, the count of new commits, and Pause and Resume on a queue row.
test('C297_pause_with_an_auto_resume_time_sends_until_and_the_banner_says_until_when', async () => {
  const calls = serveRun(open())
  const { queryClient } = renderRun(open())
  const user = userEvent.setup()
  await settleQueries(queryClient)

  await user.click(screen.getByTestId('review-run-pause'))
  await user.click(screen.getByTestId('review-pause-until'))
  await user.click(await screen.findByRole('option', { name: /In 4 hours/ }))
  await user.click(screen.getByTestId('review-pause-submit'))
  await settleQueries(queryClient)

  expect(calls).toHaveLength(1)
  const body = calls[0].body as { reason: string | null; until: string }
  expect(body.reason).toBeNull()
  const hours = (Date.parse(body.until) - Date.now()) / 3_600_000
  expect(hours).toBeGreaterThan(3.9)
  expect(hours).toBeLessThanOrEqual(4)
})

test('C297_the_banner_shows_until_when_and_how_many_commits_are_new', async () => {
  const until = '2026-12-01T09:00:00Z'
  const behind = { ...open(), paused: { ...PAUSE, until }, behindHeadSha: HEAD, behindSince: '2026-11-30T11:30:00Z', behindCommits: 3 }
  serveRun(behind)
  const { queryClient } = renderRun(behind)
  await settleQueries(queryClient)
  const banner = screen.getByTestId('review-run-paused')
  expect(banner).toHaveTextContent(`until ${fmtUntil(until)}`)
  expect(banner).toHaveTextContent(`by itself at ${fmtUntil(until)}`)
  expect(banner).toHaveTextContent('3 new commits since the last review (ef50a8c)')
  expect(newCommitsText({ behindCommits: 1 })).toBe('1 new commit since the last review')
  expect(newCommitsText({ behindCommits: null })).toBe('New commits since the last review')
})

test('C297_a_queue_row_pauses_with_the_same_form_and_resumes_a_paused_run', async () => {
  const calls = serveRun(open())
  const user = userEvent.setup()
  const { unmount } = renderWithProviders(<QueuePauseAction run={open()} />)
  await user.click(screen.getByRole('button', { name: 'Automatic rounds' }))
  await user.click(screen.getByTestId('review-queue-pause'))
  await pasteInto(screen.getByTestId('review-pause-reason'), 'big refactor')
  await user.click(screen.getByTestId('review-pause-submit'))
  await vi.waitFor(() => expect(calls).toEqual([{ path: 'pause', body: { reason: 'big refactor' } }]))
  unmount()

  const resumed = renderWithProviders(<QueuePauseAction run={{ ...open(), paused: PAUSE }} />)
  await user.click(screen.getByRole('button', { name: 'Automatic rounds' }))
  expect(screen.queryByTestId('review-queue-pause')).not.toBeInTheDocument()
  await user.click(screen.getByTestId('review-queue-resume'))
  await user.click(screen.getByTestId('review-resume-submit'))
  await vi.waitFor(() => expect(calls.map((c) => c.path)).toEqual(['pause', 'resume']))
  expect(calls[1].body).toEqual({ reason: null })
  resumed.unmount()

  renderWithProviders(<QueuePauseAction run={{ ...open(), id: 'done', status: 'Merged' }} />)
  renderWithProviders(<QueuePauseAction run={{ ...open(), dryRun: true, paused: PAUSE }} />)
  renderWithProviders(<QueuePauseAction run={{ ...open(), subject: { ...open().subject, prNumber: null } }} />)
  expect(screen.queryByRole('button', { name: 'Automatic rounds' })).not.toBeInTheDocument()
  expect(screen.queryAllByTestId('review-queue-pause')).toHaveLength(0)
})

test.each(['asmith', 'other'])('C2555_queue_menu_refreshes_the_badge_and_actions_for_author_%s', async (authorLogin) => {
  const run = { ...open(), subject: { ...open().subject, authorLogin } }
  const calls = serveRun(run)
  window.history.replaceState(null, '', '/review-queue')
  const { queryClient } = renderWithProviders(<ReviewQueuePage />)
  await settleQueries(queryClient)
  const user = userEvent.setup()
  const row = within(screen.getByTestId(`review-queue-row-${run.id}`))
  expect(!!row.queryByTestId('review-queue-author-actions')).toBe(authorLogin === 'asmith')
  await user.click(row.getByRole('button', { name: 'Automatic rounds' }))
  await user.click(await screen.findByRole('menuitem', { name: 'Pause' }))
  await pasteInto(screen.getByTestId('review-pause-reason'), 'pairing on it')
  await user.click(screen.getByTestId('review-pause-submit'))
  await settleQueries(queryClient)
  expect(row.getByTestId('review-run-paused-badge')).toBeInTheDocument()
  await user.click(row.getByRole('button', { name: 'Automatic rounds' }))
  await user.click(await screen.findByRole('menuitem', { name: 'Resume' }))
  await pasteInto(screen.getByTestId('review-resume-reason'), '  pairing finished  ')
  expect(calls).toEqual([{ path: 'pause', body: { reason: 'pairing on it' } }])
  await user.click(screen.getByTestId('review-resume-submit'))
  await settleQueries(queryClient)
  expect(calls).toEqual([
    { path: 'pause', body: { reason: 'pairing on it' } },
    { path: 'resume', body: { reason: 'pairing finished' } },
  ])
  expect(row.queryByTestId('review-run-paused-badge')).not.toBeInTheDocument()
  await user.click(row.getByRole('button', { name: 'Automatic rounds' }))
  expect(await screen.findByRole('menuitem', { name: 'Pause' })).toBeInTheDocument()
})

test('C2555_queue_resume_shows_the_refusal_and_keeps_the_reason', async () => {
  server.use(http.post('/api/review-runs/:id/resume', () =>
    HttpResponse.json({ detail: 'This run has finished.', code: 'review_run_finished' }, { status: 409 })))
  const { queryClient } = renderWithProviders(<QueuePauseAction run={{ ...open(), paused: PAUSE }} />)
  const user = userEvent.setup()
  await user.click(screen.getByRole('button', { name: 'Automatic rounds' }))
  await user.click(await screen.findByRole('menuitem', { name: 'Resume' }))
  await pasteInto(screen.getByTestId('review-resume-reason'), 'ready now')
  await user.click(screen.getByTestId('review-resume-submit'))
  await settleQueries(queryClient)
  expect(screen.getByTestId('review-resume-error')).toHaveTextContent('review_run_finished')
  expect(screen.getByTestId('review-resume-reason')).toHaveValue('ready now')
})

// GitHub #310: at an open human gate "Review latest changes" decides the gate as Another round, as the viewer; a viewer who cannot decide
// it sees the button disabled with the reason rather than a 409 after the click.
const gate = (over: Partial<ReviewGateDto> = {}): ReviewGateDto => ({
  id: 'g1', runId: 'r1', kind: 'ReviewGate', status: 'Unassigned', teamKey: null, assigneeLogin: null, assigneeDisplayName: null,
  openedAt: '2026-11-30T11:00:00Z', decidedAt: null, decidedBy: null, decision: null, steerPrompt: null, reasons: [],
  allowedDecisions: ['Approve', 'AnotherRound', 'Close'], viewerCanDecide: true, viewerCannotDecideReason: null, passes: [],
  ...over,
})

test('C310_the_open_human_gate_and_why_a_viewer_cannot_review_the_latest_changes_there', () => {
  expect(openHumanGate([gate({ status: 'Done' }), gate({ id: 'merge', kind: 'MergeGate' })])).toBeNull()
  expect(openHumanGate([gate({ id: 'approval', kind: 'ApprovalGate' })])?.id).toBe('approval')
  expect(gateRoundRefusal(null)).toBeNull()
  expect(gateRoundRefusal(gate())).toBeNull()
  expect(gateRoundRefusal(gate({ viewerCanDecide: false, viewerCannotDecideReason: 'You are the author' })))
    .toBe("Waiting for a person to decide the gate; you can't decide it (You are the author).")
  expect(gateRoundRefusal(gate({ allowedDecisions: ['Approve'] }))).toBe('The gate does not offer Another round; decide it on the gate.')
})

test('C310_review_latest_changes_at_a_gate_is_disabled_with_the_reason_for_a_viewer_who_cannot_decide_it', async () => {
  const behind = { ...open(), behindHeadSha: HEAD, behindCommits: 3 }
  const { unmount } = renderWithProviders(
    <ReviewLatestButton run={behind} gate={gate({ viewerCanDecide: false, viewerCannotDecideReason: 'You are the author' })} />)
  const button = screen.getByTestId('review-run-review-latest')
  expect(button).toBeDisabled()
  unmount()

  const calls = serveRun(behind)
  renderWithProviders(<ReviewLatestButton run={behind} gate={gate()} />)
  const user = userEvent.setup()
  const enabled = screen.getByTestId('review-run-review-latest')
  expect(enabled).toBeEnabled()
  await user.hover(enabled)
  expect(await screen.findByText(/Decides the open gate as Another round, as you/)).toBeInTheDocument()
  await user.click(enabled)
  await vi.waitFor(() => expect(calls).toEqual([{ path: 'rounds', body: {} }]))
})

