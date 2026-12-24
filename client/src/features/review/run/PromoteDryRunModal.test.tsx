import { HttpResponse, http } from 'msw'
import { Route, Routes } from 'react-router'
import { afterEach, beforeEach, describe, expect, test } from 'vitest'
import { renderWithProviders, screen, settleQueries, userEvent, within } from '../../../test/utils'
import { server } from '../../../test/mocks/server'
import type { DryRunWriteDto, ReviewRunDetailDto } from '../../../api/reviewEngine'
import { createSeed, runIdFor } from '../fake/seed'
import { ReviewRunPage } from '../ReviewRunPage'
import { forceReviewApiMode } from '../reviewApi'
import { canPromoteDryRun, dryRunStop } from './dryRunPromote'

// GitHub #145 item 3: promote a dry run that stopped at a gate or wait to a live run.
const now = Date.parse('2026-12-04T12:00:00Z')
const HEAD = 'a'.repeat(40)
const review: DryRunWriteDto = {
  at: '2026-12-04T11:00:00Z', kind: 'review', sha: HEAD, summary: 'review with 1 inline comments', body: 'One finding.',
  comments: [{ path: 'src/Lease.cs', line: 42, body: 'Released before the save' }],
}
const approval: DryRunWriteDto = { at: '2026-12-04T11:01:00Z', kind: 'approve', sha: HEAD, summary: 'approval review', body: 'Approved.' }

/** A settled dry run whose last iteration stopped at `await-fixes` (or nowhere, with `stopped: false`). */
function dryRun(writes: DryRunWriteDto[], stopped = true): ReviewRunDetailDto {
  const seeded = createSeed(now).runs.find((run) => run.id === runIdFor(612))!
  const last = Math.max(0, ...seeded.nodes.map((n) => n.iteration))
  const template = seeded.nodes[0]
  const nodes = stopped
    ? [...seeded.nodes, { ...template, id: 'exec-wait', nodeId: 'await-fixes', kind: 'Wait' as const, iteration: last, itemKey: null, status: 'Succeeded' as const, outcome: 'would-wait' }]
    : seeded.nodes.map((n) => ({ ...n, outcome: n.outcome === 'would-wait' ? null : n.outcome }))
  return { ...seeded, status: 'Closed', stage: 'Done', waitingOn: null, gates: [], nodes, dryRun: true, dryRunWrites: writes }
}

function serveRun(initial: ReviewRunDetailDto, refuse?: { code: string; detail: string; openRunId?: string }) {
  let run = initial
  const promotes: (string | null)[] = []
  server.use(
    http.get('/api/review-me', () => HttpResponse.json({ login: 'asmith', displayName: 'A Smith', teams: [] })),
    http.get('/api/review-runs/:id', () => HttpResponse.json(run)),
    http.get('/api/review-runs/:id/findings', () => HttpResponse.json({ items: [], total: 0 })),
    http.post('/api/review-runs/:id/promote-dry-run', ({ request }) => {
      promotes.push(new URL(request.url).searchParams.get('approve'))
      if (refuse)
        return HttpResponse.json(
          { type: 'about:blank', title: 'Conflict', status: 409, detail: refuse.detail, code: refuse.code, ...(refuse.openRunId ? { openRunId: refuse.openRunId } : {}) },
          { status: 409, headers: { 'Content-Type': 'application/problem+json' } },
        )
      run = {
        ...run,
        dryRun: false,
        status: 'AwaitingFixes',
        stage: 'AwaitingFixes',
        waitingOn: 'Author',
        dryRunWrites: [...(run.dryRunWrites ?? []), { at: '2026-12-04T12:00:00Z', kind: 'promoted', sha: HEAD, summary: 'promoted to a live run; continues at await-fixes' }],
      }
      return HttpResponse.json(run)
    }),
  )
  return promotes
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

describe('GH145 promote a dry run', () => {
  test('GH145_promote_is_offered_only_on_a_closed_dry_run_that_stopped_at_a_gate_or_wait', () => {
    expect(dryRunStop(dryRun([review]))?.nodeId).toBe('await-fixes')
    expect(canPromoteDryRun(dryRun([review]))).toBe(true)
    expect(canPromoteDryRun(dryRun([review], false))).toBe(false)
    expect(canPromoteDryRun({ ...dryRun([review]), dryRun: false })).toBe(false)
    expect(canPromoteDryRun({ ...dryRun([review]), status: 'Failed' })).toBe(false)
  })

  test('GH145_promoting_a_dry_run_that_approved_sends_approve_and_the_run_reads_live', async () => {
    const run = dryRun([review, approval])
    const promotes = serveRun(run)
    const { queryClient } = renderRun(run)
    const user = userEvent.setup()
    await settleQueries(queryClient)

    await user.click(screen.getByTestId('run-more-actions'))
    await user.click(await screen.findByTestId('review-run-promote-dry-run'))
    const posts = await screen.findByTestId('promote-dry-run-posts')
    expect(within(posts).getByText('the recorded review (1 inline comments)')).toBeInTheDocument()
    expect(within(posts).getByText('the recorded approval')).toBeInTheDocument()
    expect(screen.getByTestId('promote-dry-run-submit')).toHaveTextContent('Promote and approve')
    await user.click(screen.getByTestId('promote-dry-run-submit'))
    await settleQueries(queryClient)

    expect(promotes).toEqual(['true'])
    expect(screen.queryByTestId('review-run-promote-dry-run')).not.toBeInTheDocument()
    expect(screen.getByTestId('review-run-promoted')).toBeInTheDocument()
  })

  test('GH145_an_open_live_run_refuses_the_promotion_and_links_to_it', async () => {
    const run = dryRun([review])
    const promotes = serveRun(run, { code: 'review_open_run_exists', detail: 'Review run live-1 is the PR\'s open run; close it before promoting this dry run.', openRunId: 'live-1' })
    const { queryClient } = renderRun(run)
    const user = userEvent.setup()
    await settleQueries(queryClient)

    await user.click(screen.getByTestId('run-more-actions'))
    await user.click(await screen.findByTestId('review-run-promote-dry-run'))
    expect(await screen.findByTestId('promote-dry-run-submit')).toHaveTextContent('Promote to live')
    await user.click(screen.getByTestId('promote-dry-run-submit'))
    await settleQueries(queryClient)

    expect(promotes).toEqual([null])
    const error = await screen.findByTestId('promote-dry-run-error')
    expect(within(error).getByText(/is the PR's open run/)).toBeInTheDocument()
    expect(within(error).getByRole('link', { name: 'Open the live run' })).toHaveAttribute('href', '/reviews/live-1')
  })
})
