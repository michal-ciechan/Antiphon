import { HttpResponse, http } from 'msw'
import { Route, Routes } from 'react-router'
import { afterEach, beforeEach, expect, test, vi } from 'vitest'
import { renderWithProviders, screen, settleQueries } from '../../../../test/utils'
import { server } from '../../../../test/mocks/server'
import { createSeed } from '../../fake/seed'
import { ReviewRunPage } from '../../ReviewRunPage'
import { forceReviewApiMode } from '../../reviewApi'
import { groupFindings } from './findingGroups'

const now = Date.parse('2026-11-30T12:00:00Z')
const seed = createSeed(now)
// the seeded run with the most findings, so the linked one is not the default selection
const run = seed.runs
  .map((r) => ({ r, items: seed.findings.filter((f) => f.runId === r.id) }))
  .sort((a, b) => b.items.length - a.items.length)[0]

beforeEach(() => forceReviewApiMode('http'))
afterEach(() => {
  forceReviewApiMode(null)
  vi.restoreAllMocks()
})

test('GH59_finding_query_selects_that_finding', async () => {
  expect(run.items.length).toBeGreaterThan(1)
  const defaultKey = groupFindings(run.items, run.r.subject.host === 'Local')[0].items[0].key
  const linked = run.items.find((f) => f.key !== defaultKey)!
  server.use(
    http.get('/api/review-me', () => HttpResponse.json({ login: 'asmith', displayName: 'A Smith', teams: [] })),
    http.get('/api/review-runs/:id', () => HttpResponse.json(run.r)),
    http.get('/api/review-runs/:id/findings', () => HttpResponse.json({ items: run.items, total: run.items.length })),
  )
  const scrolled = vi.spyOn(HTMLElement.prototype, 'scrollIntoView')
  window.history.replaceState(null, '', `/reviews/${run.r.id}?tab=findings&finding=${encodeURIComponent(linked.key)}`)
  const { queryClient } = renderWithProviders(
    <Routes>
      <Route path="/reviews/:runId" element={<ReviewRunPage />} />
    </Routes>,
  )
  await settleQueries(queryClient)

  const item = screen.getByTestId(`review-finding-${linked.key}`)
  expect(item).toHaveAttribute('aria-current', 'true')
  expect(screen.getByTestId(`review-finding-${defaultKey}`)).toHaveAttribute('aria-current', 'false')
  expect(scrolled.mock.contexts).toContain(item)
})
