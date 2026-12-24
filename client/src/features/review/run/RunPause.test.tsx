import { HttpResponse, http } from 'msw'
import { Route, Routes } from 'react-router'
import { afterEach, beforeEach, expect, test, vi } from 'vitest'
import { act, pasteInto, renderWithProviders, screen, settleQueries, userEvent, within } from '../../../test/utils'
import { server } from '../../../test/mocks/server'
import { reviewEngineKeys, type GateKind, type ReviewGateDto, type ReviewRunDetailDto, type ReviewRunSummaryDto } from '../../../api/reviewEngine'
import { createSeed, runIdFor } from '../fake/seed'
import { ReviewRunPage } from '../ReviewRunPage'
import { ReviewQueuePage } from '../ReviewQueuePage'
import { forceReviewApiMode } from '../reviewApi'
import { RunsTable } from '../runs/RunsTable'
import { BehindBadge } from '../triggers/RunTriggerDetails'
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
  const calls: { path: string; body?: unknown; gateId?: string | null }[] = []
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
      calls.push({ path: 'rounds', body: await request.json(), gateId: request.headers.get('X-Review-Gate-Id') })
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

  await user.click(screen.getByTestId('run-more-actions'))
  await user.click(await screen.findByTestId('review-run-pause'))
  await pasteIntoDialog('review-pause-reason', 'pairing on it')
  await user.click(screen.getByTestId('review-pause-submit'))
  await settleQueries(queryClient)

  expect(calls).toEqual([{ path: 'pause', body: { reason: 'pairing on it' } }])
  const banner = screen.getByTestId('review-run-paused')
  expect(banner).toHaveTextContent('asmith')
  expect(banner).toHaveTextContent('pairing on it')
  expect(banner).toHaveTextContent('New commits start no review')
  await user.click(screen.getByTestId('run-more-actions'))
  expect(await screen.findByRole('menuitem', { name: 'Resume automatic rounds' })).toBeInTheDocument()
  expect(screen.queryByTestId('review-run-pause')).not.toBeInTheDocument()
  await user.keyboard('{Escape}')

  await user.click(within(banner).getByTestId('review-run-resume'))
  expect(screen.getByTestId('review-resume-reason')).toHaveAttribute('maxlength', '500')
  expect(screen.queryByTestId('review-pause-until')).not.toBeInTheDocument()
  await pasteIntoDialog('review-resume-reason', '  ready for @team  ')
  await user.click(screen.getByTestId('review-resume-submit'))
  await settleQueries(queryClient)
  expect(calls.map((c) => c.path)).toEqual(['pause', 'resume'])
  expect(calls[1].body).toEqual({ reason: 'ready for @team' })
  expect(screen.queryByTestId('review-run-paused')).not.toBeInTheDocument()
  await user.click(screen.getByTestId('run-more-actions'))
  expect(await screen.findByTestId('review-run-pause')).toBeInTheDocument()
})

test('C2555_resume_waits_for_confirmation_and_the_reason_is_optional', async () => {
  const run = { ...open(), paused: PAUSE }
  const calls = serveRun(run)
  const { queryClient } = renderRun(run)
  const user = userEvent.setup()
  await settleQueries(queryClient)
  await user.click(screen.getByTestId('review-run-resume'))
  await pasteIntoDialog('review-resume-reason', 'cancelled')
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
  expect(header).toHaveTextContent('New commits since the last review (ef50a8c)')

  await user.click(within(header).getByRole('button', { name: 'Review latest changes' }))
  await settleQueries(queryClient)
  expect(calls).toEqual([{ path: 'rounds', body: {}, gateId: behind.gates[0].id }])
  // The round leaves the PR paused: the banner stays, and the button goes once the run reviews the head.
  expect(screen.getByTestId('review-run-paused')).toHaveTextContent('pairing on it')
  expect(within(header).queryByRole('button', { name: 'Review latest changes' })).not.toBeInTheDocument()

  await user.click(sync)
  await settleQueries(queryClient)
  expect(calls.map((c) => c.path)).toEqual(['rounds', 'refresh'])
})

test('C2540_review_latest_changes_shows_when_the_head_moved_whatever_the_pause', async () => {
  const behind = { ...open(), behindHeadSha: HEAD, behindSince: '2026-11-30T11:30:00Z' }
  const calls = serveRun(behind)
  const { queryClient } = renderRun(behind)
  await settleQueries(queryClient)
  const header = screen.getByTestId('review-run-header')
  expect(within(header).getByRole('button', { name: 'Review latest changes' })).toBeInTheDocument()
  expect(screen.queryByTestId('review-run-paused')).not.toBeInTheDocument()

  // A live update while typing must not redirect a steered request to a different gate.
  const user = userEvent.setup()
  await user.click(screen.getByTestId('run-more-actions'))
  await user.click(await screen.findByTestId('review-run-request-round'))
  await pasteIntoDialog('review-round-steer', 'Check the latest push')
  queryClient.setQueryData(reviewEngineKeys.run(behind.id), {
    ...behind, behindHeadSha: null, gates: [gate({ id: 'later-gate', runId: behind.id })],
  })
  await settleQueries(queryClient)
  expect(within(header).queryByTestId('review-run-review-latest')).not.toBeInTheDocument()
  await user.click(screen.getByTestId('review-round-submit'))
  await settleQueries(queryClient)
  expect(calls).toEqual([{ path: 'rounds', body: { steerPrompt: 'Check the latest push' }, gateId: behind.gates[0].id }])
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

  await user.click(screen.getByTestId('run-more-actions'))
  await user.click(await screen.findByTestId('review-run-pause'))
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
  expect(screen.getByTestId('review-run-header')).toHaveTextContent('3 new commits since the last review (ef50a8c)')
  expect(newCommitsText({ behindCommits: 1 })).toBe('1 new commit since the last review')
  expect(newCommitsText({ behindCommits: null })).toBe('New commits since the last review')
})

test('C297_a_queue_row_pauses_with_the_same_form_and_resumes_a_paused_run', async () => {
  const calls = serveRun(open())
  const user = userEvent.setup()
  const { unmount } = renderWithProviders(<QueuePauseAction run={open()} />)
  await user.click(screen.getByRole('button', { name: 'Automatic rounds' }))
  await user.click(screen.getByTestId('review-queue-pause'))
  await pasteIntoDialog('review-pause-reason', 'big refactor')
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
  await pasteIntoDialog('review-pause-reason', 'pairing on it')
  await user.click(screen.getByTestId('review-pause-submit'))
  await settleQueries(queryClient)
  expect(row.getByTestId('review-run-paused-badge')).toBeInTheDocument()
  await user.click(row.getByRole('button', { name: 'Automatic rounds' }))
  await user.click(await screen.findByRole('menuitem', { name: 'Resume' }))
  await pasteIntoDialog('review-resume-reason', '  pairing finished  ')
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
  await pasteIntoDialog('review-resume-reason', 'ready now')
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
  const enabledView = renderWithProviders(<ReviewLatestButton run={behind} gate={gate()} />)
  const user = userEvent.setup()
  const enabled = screen.getByTestId('review-run-review-latest')
  expect(enabled).toBeEnabled()
  await user.hover(enabled)
  expect(await screen.findByText(/Decides the open gate as Another round, as you/)).toBeInTheDocument()
  await user.click(enabled)
  await vi.waitFor(() => expect(calls).toEqual([{ path: 'rounds', body: {}, gateId: 'g1' }]))
  await settleQueries(enabledView.queryClient)
  enabledView.unmount()

  for (const [authorLogin, reason] of [
    ['asmith', 'You are the author'],
    ['other', null],
    ['other', 'asmith needs write permission'],
  ] as const) {
    const run = {
      ...behind, subject: { ...behind.subject, authorLogin }, openGate: summaryGate('ReviewGate'),
      gates: [gate({ runId: behind.id, viewerCanDecide: !reason, viewerCannotDecideReason: reason })],
    }
    const writes = recordWrites(run, '/review-queue')
    const view = renderWithProviders(<ReviewQueuePage />)
    await settleQueries(view.queryClient)
    const row = within(screen.getByTestId(`review-queue-row-${run.id}`))
    expect(!!row.queryByTestId('review-queue-author-actions')).toBe(authorLogin === 'asmith')
    const latest = row.getByRole('button', { name: 'Review latest changes' })
    if (reason) {
      expect(latest).toBeDisabled()
      expect(await tooltip(latest.parentElement!)).toContain(reason)
      await settleQueries(view.queryClient)
      expect(writes).toEqual([])
    } else {
      expect(latest).toBeEnabled()
      await user.click(latest)
      await settleQueries(view.queryClient)
      expect(writes).toEqual([roundPost(run.id, run.gates[0].id)])
    }
    expect(window.location.pathname).toBe('/review-queue')
    view.unmount()
  }
})

const since = '2026-11-30T11:30:00Z'
const pendingRound = {
  latestHead: HEAD, reviewedHead: open().subject.headSha, dueAt: '2026-11-30T12:05:00Z', maxDueAt: null,
  debounceSeconds: 300, updatesSinceReview: 1, lastPushAt: since, lastPushBy: 'other', paused: false,
}
const summaryGate = (kind: GateKind) => ({
  id: 'g1', kind, nodeId: kind === 'ApprovalGate' ? 'human-approve' : kind === 'ReviewGate' ? 'human-review' : 'merge-gate',
  title: 'Open gate', assignee: null, openedAt: since,
})
const rights = { allowedDecisions: gate().allowedDecisions, viewerCanDecide: true }

// A list row has no detail gates to fall back on.
function summary(): ReviewRunSummaryDto {
  const { id, subject, status, stage, round, botOnlyRounds, needsHumanApproval, openFindings, openBlockers,
    models, costUsd, costActualUsd, costEstimatedUsd, startedAt, updatedAt, waitingOn } = open()
  return {
    id, subject: { ...subject, authorLogin: 'other' }, status, stage, round, botOnlyRounds, needsHumanApproval, openFindings,
    openBlockers, models, costUsd, costActualUsd, costEstimatedUsd, startedAt, updatedAt, waitingOn,
    blastRadius: null, behindHeadSha: HEAD, behindSince: since,
  }
}

const roundPost = (id: string, gateId: string | null) => ({ method: 'POST', path: `/api/review-runs/${id}/rounds`, body: {}, gateId })

function recordWrites(run: ReviewRunDetailDto, path = '/reviews') {
  window.history.replaceState(null, '', path)
  server.resetHandlers()
  serveRun(run)
  const writes: { method: string; path: string; body: unknown; gateId: string | null }[] = []
  // Observe all writes before the normal handlers, including a second POST to refresh or decide.
  server.use(http.all('/api/*', async ({ request }) => {
    if (request.method === 'GET') return
    const body = await request.clone().text()
    writes.push({ method: request.method, path: new URL(request.url).pathname, body: body ? JSON.parse(body) : null,
      gateId: request.headers.get('X-Review-Gate-Id') })
  }))
  return writes
}

// Keep fake time local to the hover. An absent tooltip should fail immediately, without waiting on a query.
async function tooltip(target: HTMLElement, other?: HTMLElement) {
  vi.useFakeTimers()
  try {
    await act(async () => {
      // The timer tooltip can still be visible when the next wrapper is hovered.
      other?.dispatchEvent(new MouseEvent('mouseenter'))
      target.dispatchEvent(new MouseEvent('mouseenter'))
      await vi.advanceTimersByTimeAsync(350)
    })
    const id = target.getAttribute('aria-describedby')
    const hint = screen.getAllByRole('tooltip').find((element) => element.id === id)
    expect(hint).toBeInTheDocument()
    return hint!.textContent
  } finally {
    try {
      await act(async () => {
        target.dispatchEvent(new MouseEvent('mouseleave'))
        other?.dispatchEvent(new MouseEvent('mouseleave'))
        await vi.advanceTimersByTimeAsync(350)
      })
    } finally {
      vi.useRealTimers()
    }
  }
}

test('C2570_table_click_decides_once', async () => {
  const approval = { ...summaryGate('ApprovalGate'), id: 'table-approval', ...rights }
  const behind = { ...summary(), openGate: approval }
  const current = { ...behind, id: runIdFor(613), subject: { ...behind.subject, title: 'No new commits' }, behindHeadSha: null, behindSince: null }
  const merge = { ...summary(), id: runIdFor(614), subject: { ...behind.subject, title: 'Awaiting merge' }, openGate: summaryGate('MergeGate') }
  const writes = recordWrites(open())
  const table = renderWithProviders(<RunsTable runs={[current, behind, merge]} now={now} />)
  await settleQueries(table.queryClient)
  const latest = screen.getByRole('button', { name: 'Review latest changes' })
  const row = screen.getByRole('link', { name: behind.subject.title })
  expect(latest).toBeEnabled()
  expect(latest.closest('tr')).toContainElement(row)
  expect(await tooltip(latest)).toContain('Decides the open gate as Another round')
  const user = userEvent.setup()
  await user.click(latest)
  await settleQueries(table.queryClient)
  expect(window.location.pathname).toBe('/reviews')
  expect(writes).toEqual([roundPost(behind.id, approval.id)])
  await user.click(row.closest('td')!)
  expect(window.location.pathname).toBe(`/reviews/${behind.id}`)
  table.unmount()

  for (const openGate of [approval, null]) {
    const pending = { ...current, id: behind.id, openGate, pendingRound }
    const posts = recordWrites(open())
    const view = renderWithProviders(<RunsTable runs={[pending]} now={now} />)
    await settleQueries(view.queryClient)
    const timer = screen.getByTestId('review-run-pending-round')
    expect(timer).toBeEnabled()
    await user.click(timer)
    await settleQueries(view.queryClient)
    expect(window.location.pathname).toBe('/reviews')
    expect(posts).toEqual([roundPost(pending.id, openGate?.id ?? null)])
    view.unmount()
  }
})

test('C2570_table_refuses_latest_and_timer', async () => {
  const review = summaryGate('ReviewGate')
  const denial = 'asmith needs write permission'
  const denied = { ...review, ...rights, viewerCanDecide: false, viewerCannotDecideReason: denial }
  const missing = 'Gate permissions are unavailable'
  for (const [openGate, reason, pendingOnly] of [
    [denied, denial, true],
    [denied, denial, false],
    [review, missing, false],
    [{ ...review, allowedDecisions: rights.allowedDecisions }, missing, false],
    [{ ...review, viewerCanDecide: true, allowedDecisions: gate({ allowedDecisions: ['Approve', 'Close'] }).allowedDecisions },
      'The gate does not offer Another round', false],
  ] as const) {
    const run = { ...summary(), openGate, pendingRound, behindHeadSha: pendingOnly ? null : HEAD, behindSince: pendingOnly ? null : since }
    const writes = recordWrites(open())
    const view = renderWithProviders(<RunsTable runs={[run]} now={now} />)
    await settleQueries(view.queryClient)
    const timer = screen.getByTestId('review-run-pending-round')
    expect(timer).toBeDisabled()
    const latest = screen.queryByTestId('review-run-review-latest')
    if (pendingOnly) expect(latest).toBeNull()
    else expect(latest).toBeDisabled()
    const user = userEvent.setup()
    for (const button of latest ? [timer, latest] : [timer]) {
      const wrapper = button.parentElement!
      const hint = await tooltip(wrapper, button === latest ? timer.parentElement! : undefined)
      expect(hint).toContain(reason)
      expect(hint).not.toContain('Click to review')
      await user.click(wrapper)
      await user.unhover(wrapper)
    }
    await settleQueries(view.queryClient)
    expect(writes).toEqual([])
    expect(window.location.pathname).toBe('/reviews')
    view.unmount()
  }
})

test('C2570_behind_guidance_follows_the_gate', async () => {
  const user = userEvent.setup()
  const advice = 'New commits since the review. Choose Another round at the gate to review them.'
  const approval = summaryGate('ApprovalGate')
  const detail = { ...open(), behindHeadSha: HEAD, behindSince: since, openGate: approval,
    gates: [gate({ id: 'another', allowedDecisions: ['Close'] }), gate({ kind: 'ApprovalGate' })] }
  const restricted = { ...approval, viewerCanDecide: true, allowedDecisions: gate({ allowedDecisions: ['Approve', 'Close'] }).allowedDecisions }
  for (const [run, expected] of [
    [{ ...summary(), openGate: { ...approval, ...rights } }, advice],
    [{ ...summary(), openGate: { ...summaryGate('ReviewGate'), ...rights } }, advice],
    [detail, advice],
    [{ ...summary(), openGate: restricted }, 'Open the gate'],
    [{ ...summary(), openGate: summaryGate('MergeGate') }, '/antiphon recheck'],
    [summary(), '/antiphon recheck'],
  ] as const) {
    for (const expanded of [true, false]) {
      const view = renderWithProviders(<BehindBadge run={run} detail={expanded} />)
      if (!expanded) await user.hover(screen.getByText('Behind'))
      const text = expanded ? screen.getByText(/Head ef50a8/).textContent : (await screen.findByRole('tooltip')).textContent
      expect(text).toContain(HEAD)
      expect(text).toContain(new Date(since).toLocaleString())
      expect(text).toContain(expected)
      if (expected !== '/antiphon recheck') expect(text).not.toContain('recheck')
      if (expected === 'Open the gate') expect(text).not.toContain('Another round')
      view.unmount()
    }
  }
})

/**
 * The pause and resume dialogs open from a menu, which returns focus to its target after a short delay; a paste that clicked the reason
 * before that ran sometimes typed into the menu button instead. Let the menu's focus return run, then click and paste.
 */
async function pasteIntoDialog(testId: string, text: string) {
  const reason = await screen.findByTestId(testId)
  await act(() => new Promise((resolve) => setTimeout(resolve, 50)))
  await pasteInto(reason, text)
  expect(reason).toHaveValue(text)
}
