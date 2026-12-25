import { HttpResponse, http } from 'msw'
import { Route, Routes } from 'react-router'
import { afterEach, beforeEach, expect, test, vi } from 'vitest'
import { renderWithProviders, screen, settleQueries, userEvent } from '../../../../test/utils'
import { server } from '../../../../test/mocks/server'
import { createSeed } from '../../fake/seed'
import { ReviewRunPage } from '../../ReviewRunPage'
import { forceReviewApiMode } from '../../reviewApi'
import { groupByMeaning } from './meaningGroups'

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
  const defaultKey = groupByMeaning(run.items, run.r.subject.host === 'Local').groups[0].items[0].key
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

// GitHub #265 in two page mounts, one per test: both in one test took 13.7 s in a full run, the file's first mount among them.
const gh265 = (() => {
  const defaultKey = groupByMeaning(run.items, run.r.subject.host === 'Local').groups[0].items[0].key
  const others = run.items.filter((f) => f.key !== defaultKey)
  return { others, linked: others[0], picked: others[1] ?? run.items.find((f) => f.key === defaultKey)! }
})()
/** The address selecting the linked finding writes: the first test checks it exactly, the second opens it. */
const linkedAddress = () => [['tab', 'findings'], ['finding', gh265.linked.key]]
const openFindingsPage = () => {
  server.use(
    http.get('/api/review-me', () => HttpResponse.json({ login: 'asmith', displayName: 'A Smith', teams: [] })),
    http.get('/api/review-runs/:id', () => HttpResponse.json(run.r)),
    http.get('/api/review-runs/:id/findings', () => HttpResponse.json({ items: run.items, total: run.items.length })),
  )
  return renderWithProviders(
    <Routes>
      <Route path="/reviews/:runId" element={<ReviewRunPage />} />
    </Routes>,
  )
}

test('GH265_selecting_a_finding_writes_it_to_the_url', async () => {
  const { linked } = gh265
  expect(gh265.others.length).toBeGreaterThan(0)
  window.history.replaceState(null, '', `/reviews/${run.r.id}?tab=findings`)
  const { queryClient } = openFindingsPage()
  await settleQueries(queryClient)
  const historyLength = window.history.length

  // Selecting a finding writes its key to the address, replacing the history entry and keeping the other parameters.
  await userEvent.click(screen.getByTestId(`review-finding-${linked.key}`))
  const params = new URLSearchParams(window.location.search)
  expect(params.get('finding')).toBe(linked.key)
  expect(params.get('tab')).toBe('findings')
  expect([...params]).toEqual(linkedAddress())
  expect(window.history.length).toBe(historyLength)
})

test('GH265_a_reload_of_that_address_shows_the_finding_and_picking_another_does_not_scroll', async () => {
  const { linked, picked } = gh265
  window.history.replaceState(null, '', `/reviews/${run.r.id}?${new URLSearchParams(linkedAddress())}`)

  // A reload of that address shows the same finding; picking another from a linked page selects it without scrolling to it.
  const scrolled = vi.spyOn(HTMLElement.prototype, 'scrollIntoView')
  const { queryClient } = openFindingsPage()
  await settleQueries(queryClient)
  expect(screen.getByTestId(`review-finding-${linked.key}`)).toHaveAttribute('aria-current', 'true')
  const scrolls = scrolled.mock.calls.length
  await userEvent.click(screen.getByTestId(`review-finding-${picked.key}`))
  expect(new URLSearchParams(window.location.search).get('finding')).toBe(picked.key)
  expect(screen.getByTestId(`review-finding-${picked.key}`)).toHaveAttribute('aria-current', 'true')
  expect(scrolled.mock.calls.length).toBe(scrolls)
})

test('GH317_the_selected_finding_links_its_deck', async () => {
  const linked = run.items[run.items.length - 1]
  server.use(
    http.get('/api/review-me', () => HttpResponse.json({ login: 'asmith', displayName: 'A Smith', teams: [] })),
    http.get('/api/review-runs/:id', () => HttpResponse.json(run.r)),
    http.get('/api/review-runs/:id/findings', () => HttpResponse.json({ items: run.items, total: run.items.length })),
  )
  vi.spyOn(HTMLElement.prototype, 'scrollIntoView').mockImplementation(() => {})
  window.history.replaceState(null, '', `/reviews/${run.r.id}?tab=findings&finding=${encodeURIComponent(linked.key)}`)
  const { queryClient } = renderWithProviders(
    <Routes>
      <Route path="/reviews/:runId" element={<ReviewRunPage />} />
    </Routes>,
  )
  await settleQueries(queryClient)

  const link = screen.getByTestId(`finding-${linked.key}-deck`)
  expect(link).toHaveTextContent('Explain in a deck')
  expect(link).toHaveAttribute('href', `/reviews/${run.r.id}/decks/current?kind=finding&finding=${encodeURIComponent(linked.key)}`)
  expect(link).toHaveAttribute('target', '_blank')
})

test.each([
  ['another repo', 'https://github.com/evil/api/pull/7'],
  ['an http URL', 'http://evil.example/acme/api/pull/7'],
])('C2537_finding_body_refs_link_only_through_a_checked_subject_url (%s)', async (_name, url) => {
  const finding = { ...run.items[0], body: 'Same bug as #12.' }
  const subject = { ...run.r.subject, host: 'GitHub' as const, repo: 'acme/api', prNumber: 7, url }
  server.use(
    http.get('/api/review-me', () => HttpResponse.json({ login: 'asmith', displayName: 'A Smith', teams: [] })),
    http.get('/api/review-runs/:id', () => HttpResponse.json({ ...run.r, subject })),
    http.get('/api/review-runs/:id/findings', () => HttpResponse.json({ items: [finding], total: 1 })),
  )
  window.history.replaceState(null, '', `/reviews/${run.r.id}?tab=findings&finding=${encodeURIComponent(finding.key)}`)
  const { queryClient } = renderWithProviders(
    <Routes>
      <Route path="/reviews/:runId" element={<ReviewRunPage />} />
    </Routes>,
  )
  await settleQueries(queryClient)

  expect(screen.getByTestId('review-finding-detail').querySelector('a[href*="/pull/12"]')).toHaveAttribute('href', 'https://github.com/acme/api/pull/12')
})
