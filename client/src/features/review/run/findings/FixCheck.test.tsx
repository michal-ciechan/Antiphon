import { HttpResponse, http } from 'msw'
import { Route, Routes } from 'react-router'
import { afterEach, beforeEach, expect, test, vi } from 'vitest'
import type { ReviewFindingDto, ReviewFindingFixCheckDto, ReviewRunDetailDto } from '../../../../api/reviewEngine'
import { renderWithProviders, screen, settleQueries, userEvent, waitFor, within } from '../../../../test/utils'
import { server } from '../../../../test/mocks/server'
import { createSeed } from '../../fake/seed'
import { ReviewRunPage } from '../../ReviewRunPage'
import { forceReviewApiMode } from '../../reviewApi'
import { fixBucket, fixVerdictText } from './fixStatus'

const now = Date.parse('2026-11-30T12:00:00Z')
const seed = createSeed(now)
const picked = seed.runs
  .map((r) => ({ r, items: seed.findings.filter((f) => f.runId === r.id) }))
  .sort((a, b) => b.items.length - a.items.length)[0]
// A live PR review waiting for fixes, so Check fixes applies.
const run: ReviewRunDetailDto = { ...picked.r, status: 'AwaitingFixes', dryRun: false, subject: { ...picked.r.subject, prNumber: picked.r.subject.prNumber ?? 12 } }

function check(over: Partial<ReviewFindingFixCheckDto>): ReviewFindingFixCheckDto {
  return {
    verdict: 'unverified', leaning: 'fixed', confidence: 0.65, threshold: 0.8, commit: null, citation: 'src/A.cs:42', head: 'abcdef1234567',
    detail: null, excerpt: '@@ -40,3 +40,3 @@\n-old\n+new', checkedAt: '2026-11-30T11:00:00Z', decision: null, decidedBy: null, decidedAt: null,
    canDecide: true, ...over,
  }
}

// Three of the run's findings with verdicts: one unconfirmed, one verified fixed, one still present; the rest unchecked.
const items: ReviewFindingDto[] = picked.items.map((f, i) =>
  i === 0 ? { ...f, status: 'Open', fixCheck: check({}) }
  : i === 1 ? { ...f, status: 'Fixed', fixCheck: check({ verdict: 'fixed', leaning: null, confidence: 0.92, canDecide: false }) }
  : i === 2 ? { ...f, status: 'Open', fixCheck: check({ verdict: 'not-fixed', leaning: null, confidence: 0.9, canDecide: false }) }
  : { ...f, fixCheck: null, status: f.status === 'Fixed' || f.status === 'Outdated' ? 'Open' : f.status },
)

beforeEach(() => forceReviewApiMode('http'))
afterEach(() => {
  forceReviewApiMode(null)
  vi.restoreAllMocks()
})

function serve() {
  server.use(
    http.get('/api/review-me', () => HttpResponse.json({ login: 'asmith', displayName: 'A Smith', teams: [] })),
    http.get('/api/review-runs/:id', () => HttpResponse.json(run)),
    http.get('/api/review-runs/:id/findings', () => HttpResponse.json({ items, total: items.length })),
  )
}

async function open(findingKey?: string) {
  vi.spyOn(HTMLElement.prototype, 'scrollIntoView').mockImplementation(() => {})
  window.history.replaceState(null, '', `/reviews/${run.id}?tab=findings${findingKey ? `&finding=${encodeURIComponent(findingKey)}` : ''}`)
  const { queryClient } = renderWithProviders(
    <Routes>
      <Route path="/reviews/:runId" element={<ReviewRunPage />} />
    </Routes>,
  )
  await settleQueries(queryClient)
}

test('GH320_fix_counts_over_all_findings_filter_the_list', async () => {
  expect(items.length).toBeGreaterThan(3)
  serve()
  await open()

  const counts = screen.getByTestId('review-fix-counts')
  expect(within(counts).getByTestId('review-fix-filter-fixed')).toHaveTextContent('Fixed 1')
  expect(within(counts).getByTestId('review-fix-filter-unconfirmed')).toHaveTextContent('Unconfirmed 1')
  expect(within(counts).getByTestId('review-fix-filter-not-fixed')).toHaveTextContent('Not fixed 1')
  expect(within(counts).getByTestId('review-fix-filter-partly')).toHaveTextContent('Partly fixed 0')
  expect(within(counts).getByTestId('review-fix-filter-unchecked')).toHaveTextContent(`Not checked ${items.length - 3}`)

  await userEvent.click(screen.getByTestId('review-fix-filter-unconfirmed'))
  expect(screen.getByTestId(`review-finding-${items[0].key}`)).toBeInTheDocument()
  expect(screen.queryByTestId(`review-finding-${items[1].key}`)).not.toBeInTheDocument()
  expect(screen.queryByTestId(`review-finding-${items[3].key}`)).not.toBeInTheDocument()

  await userEvent.click(screen.getByTestId('review-fix-filter-unconfirmed'))
  expect(screen.getByTestId(`review-finding-${items[3].key}`)).toBeInTheDocument()
})

test('GH320_confirm_fixed_answers_an_unconfirmed_verdict_in_one_click', async () => {
  serve()
  const posted: unknown[] = []
  server.use(
    http.post('/api/review-findings/:id/fix-verdict', async ({ params, request }) => {
      posted.push({ id: params.id, body: await request.json() })
      return HttpResponse.json({ ...items[0], status: 'Fixed', fixCheck: check({ decision: 'fixed', decidedBy: 'A Smith', canDecide: false }) })
    }),
  )
  await open(items[0].key)

  const panel = screen.getByTestId('review-finding-fix-check')
  expect(panel).toHaveTextContent('looks addressed, not confirmed (p=0.65, below the 0.80 bar)')
  expect(panel).toHaveTextContent('src/A.cs:42')
  expect(panel).toHaveTextContent('+new')
  await userEvent.click(within(panel).getByTestId('review-finding-confirm-fixed'))
  await waitFor(() => expect(posted).toEqual([{ id: items[0].id, body: { decision: 'fixed' } }]))
})

test('GH320_decided_and_decisive_verdicts_offer_no_buttons', async () => {
  serve()
  await open(items[1].key)
  const panel = screen.getByTestId('review-finding-fix-check')
  expect(panel).toHaveTextContent('verified fixed (p=0.92)')
  expect(within(panel).queryByTestId('review-finding-confirm-fixed')).not.toBeInTheDocument()
  expect(within(panel).queryByTestId('review-finding-still-present')).not.toBeInTheDocument()
})

test('GH320_check_fixes_posts_only_the_fix_check_with_the_steer', async () => {
  serve()
  const posted: unknown[] = []
  server.use(
    http.post('/api/review-runs/:id/fix-check', async ({ params, request }) => {
      posted.push({ id: params.id, body: await request.json() })
      return HttpResponse.json({ method: 'diff', note: null, since: 'a', head: 'b', verdicts: [{ key: 'F1', verdict: 'fixed', confidence: 0.9 }] })
    }),
  )
  await open()
  await userEvent.click(screen.getByTestId('review-run-check-fixes'))
  await userEvent.type(screen.getByTestId('review-fix-check-steer'), 'focus on F29')
  await userEvent.click(screen.getByTestId('review-fix-check-submit'))
  await waitFor(() => expect(posted).toEqual([{ id: run.id, body: { steerPrompt: 'focus on F29' } }]))
})

test('GH320_a_person_answer_wins_over_the_verdict_it_answered', () => {
  const base = items[0]
  expect(fixBucket({ ...base, fixCheck: check({ decision: 'fixed' }) })).toBe('fixed')
  expect(fixBucket({ ...base, fixCheck: check({ decision: 'present' }) })).toBe('not-fixed')
  expect(fixBucket({ ...base, fixCheck: check({ verdict: 'outdated', leaning: null }) })).toBe('fixed')
  expect(fixBucket({ ...base, fixCheck: check({ verdict: 'untouched', leaning: null, confidence: null }) })).toBe('unchecked')
  expect(fixBucket({ ...base, status: 'Fixed', fixCheck: null })).toBe('fixed')
})

test('GH386_a_finding_exempted_by_configuration_is_not_counted_as_fixed', () => {
  const exempted = check({ verdict: 'exempted', leaning: null, confidence: null, canDecide: false, citation: '.editorconfig' })
  expect(fixBucket({ ...picked.items[0], status: 'Disputed', fixCheck: exempted })).toBe('not-fixed')
  expect(fixVerdictText(exempted)).toBe('exempted by configuration, not fixed')
})
