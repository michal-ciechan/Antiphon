import { HttpResponse, http } from 'msw'
import { Route, Routes } from 'react-router'
import { afterEach, beforeEach, describe, expect, test } from 'vitest'
import { renderWithProviders, screen, settleQueries, userEvent, within } from '../../../test/utils'
import { server } from '../../../test/mocks/server'
import type { DryRunWriteDto, ReviewRunDetailDto } from '../../../api/reviewEngine'
import { createSeed, runIdFor } from '../fake/seed'
import { ReviewRunPage } from '../ReviewRunPage'
import { forceReviewApiMode } from '../reviewApi'
import { canPublishDryRun, dryRunPublishPlan } from './dryRunPublish'

// GitHub #145 item 1: publish a dry run from its run header, seeing the recorded writes first.
const now = Date.parse('2026-12-04T12:00:00Z')
const HEAD = 'a'.repeat(40)
const recordedReview: DryRunWriteDto = {
  at: '2026-12-04T11:00:00Z',
  kind: 'review',
  sha: HEAD,
  summary: 'review with 1 inline comments',
  body: 'Antiphon review, round 1: one major finding.',
  comments: [{ path: 'src/Lease.cs', line: 42, body: 'Released before the save' }],
}
const recordedApproval: DryRunWriteDto = { at: '2026-12-04T11:01:00Z', kind: 'approve', sha: HEAD, summary: 'approval review', body: 'Approved by Antiphon.' }

function dryRun(writes: DryRunWriteDto[]): ReviewRunDetailDto {
  const seeded = createSeed(now).runs.find((run) => run.id === runIdFor(612))!
  return { ...seeded, status: 'Closed', stage: 'Done', waitingOn: null, gates: [], dryRun: true, dryRunWrites: writes }
}

/** Serves one run over MSW and records each publish's `approve` query value. */
function serveRun(initial: ReviewRunDetailDto, refuse?: { code: string; detail: string }) {
  let run = initial
  const publishes: (string | null)[] = []
  server.use(
    http.get('/api/review-me', () => HttpResponse.json({ login: 'asmith', displayName: 'A Smith', teams: [] })),
    http.get('/api/review-runs/:id', () => HttpResponse.json(run)),
    http.get('/api/review-runs/:id/findings', () => HttpResponse.json({ items: [], total: 0 })),
    http.post('/api/review-runs/:id/publish-dry-run', ({ request }) => {
      const approve = new URL(request.url).searchParams.get('approve')
      publishes.push(approve)
      if (refuse)
        return HttpResponse.json(
          { type: 'about:blank', title: 'Conflict', status: 409, detail: refuse.detail, code: refuse.code },
          { status: 409, headers: { 'Content-Type': 'application/problem+json' } },
        )
      const at = '2026-12-04T12:00:00Z'
      run = {
        ...run,
        dryRunWrites: [
          ...(run.dryRunWrites ?? []),
          { at, kind: 'published', sha: HEAD, summary: 'published review 1 with 1 comments (by asmith)' },
          ...(approve === 'true' ? [{ at, kind: 'published-approval', sha: HEAD, summary: 'published the approval (by asmith)' }] : []),
        ],
      }
      return HttpResponse.json(run)
    }),
  )
  return publishes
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

describe('GH145 publish a dry run', () => {
  test('GH145_plan_takes_the_last_review_with_content_and_the_approval_at_its_head', () => {
    const empty: DryRunWriteDto = { ...recordedReview, at: '2026-12-04T11:02:00Z', body: '  ', comments: [] }
    const plan = dryRunPublishPlan([recordedReview, recordedApproval, empty])
    expect(plan.review).toBe(recordedReview)
    expect(plan.approval).toBe(recordedApproval)
    expect(plan.sha).toBe(HEAD)
    expect([plan.reviewPublished, plan.approvalPublished]).toEqual([false, false])

    const published = dryRunPublishPlan([recordedReview, recordedApproval, { at: '', kind: 'published', sha: HEAD.toUpperCase(), summary: '' }])
    expect([published.reviewPublished, published.approvalPublished]).toEqual([true, false])
    expect(dryRunPublishPlan([]).review).toBeNull()
  })

  test('GH145_publish_is_offered_only_on_a_settled_dry_run_with_writes_left', () => {
    expect(canPublishDryRun(dryRun([recordedReview]))).toBe(true)
    expect(canPublishDryRun({ ...dryRun([recordedReview]), status: 'Running' })).toBe(false)
    expect(canPublishDryRun({ ...dryRun([recordedReview]), dryRun: false })).toBe(false)
    expect(canPublishDryRun(dryRun([]))).toBe(false)
    expect(canPublishDryRun(dryRun([recordedReview, { at: '', kind: 'published', sha: HEAD, summary: '' }]))).toBe(false)
    expect(canPublishDryRun(dryRun([recordedReview, recordedApproval, { at: '', kind: 'published', sha: HEAD, summary: '' }]))).toBe(true)
  })

  test('GH145_publish_and_approve_shows_the_recorded_writes_and_sends_approve_true', async () => {
    const run = dryRun([recordedReview, recordedApproval])
    const publishes = serveRun(run)
    const { queryClient } = renderRun(run)
    const user = userEvent.setup()
    await settleQueries(queryClient)

    await user.click(screen.getByRole('button', { name: 'Publish dry run' }))
    const review = await screen.findByTestId('publish-dry-run-review')
    expect(within(review).getByText(/one major finding/)).toBeInTheDocument()
    expect(within(review).getByText('src/Lease.cs:42')).toBeInTheDocument()
    expect(within(review).getByText('Released before the save')).toBeInTheDocument()
    expect(within(screen.getByTestId('publish-dry-run-approval')).getByText('Approved by Antiphon.')).toBeInTheDocument()

    await user.click(screen.getByTestId('publish-dry-run-approve'))
    await settleQueries(queryClient)

    expect(publishes).toEqual(['true'])
    expect(screen.queryByRole('button', { name: 'Publish dry run' })).not.toBeInTheDocument()
  })

  test('GH145_publish_review_sends_no_approve', async () => {
    const run = dryRun([recordedReview])
    const publishes = serveRun(run)
    const { queryClient } = renderRun(run)
    const user = userEvent.setup()
    await settleQueries(queryClient)

    await user.click(screen.getByRole('button', { name: 'Publish dry run' }))
    expect(await screen.findByTestId('publish-dry-run-approve')).toBeDisabled()
    await user.click(screen.getByTestId('publish-dry-run-submit'))
    await settleQueries(queryClient)

    expect(publishes).toEqual([null])
  })

  test('GH145_a_stale_dry_run_says_the_pr_moved_and_offers_a_live_run', async () => {
    const run = dryRun([recordedReview])
    serveRun(run, { code: 'review_dry_run_stale', detail: 'The PR head moved from the recorded aaaaaaa to bbbbbbb; start a new dry run.' })
    const { queryClient } = renderRun(run)
    const user = userEvent.setup()
    await settleQueries(queryClient)

    await user.click(screen.getByRole('button', { name: 'Publish dry run' }))
    await user.click(await screen.findByTestId('publish-dry-run-submit'))
    await settleQueries(queryClient)

    const error = await screen.findByTestId('publish-dry-run-error')
    expect(within(error).getByText('PR moved since this dry run: re-run live')).toBeInTheDocument()
    expect(within(error).getByText(/The PR head moved/)).toBeInTheDocument()
    expect(within(error).getByTestId('publish-dry-run-rerun-live')).toBeInTheDocument()
  })
})
