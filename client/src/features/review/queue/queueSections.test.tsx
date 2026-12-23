import { HttpResponse, http } from 'msw'
import { afterEach, beforeEach, describe, expect, it } from 'vitest'
import type { ReviewRunSummaryDto } from '../../../api/reviewEngine'
import { server } from '../../../test/mocks/server'
import { renderWithProviders, screen, settleQueries, userEvent, waitFor, within } from '../../../test/utils'
import { createFakeReviewApi } from '../fake/fakeReviewApi'
import { forceReviewApiMode } from '../reviewApi'
import { ReviewQueuePage } from '../ReviewQueuePage'
import { ReviewRunsPage } from '../ReviewRunsPage'
import { EMPTY_RUNS_FILTERS, useReviewUiStore } from '../useReviewUiStore'
import { RUN_SECTIONS_STORAGE_KEY } from '../runs/runSectionModel'
import {
  BUILT_IN_SECTIONS,
  placeInSections,
  queryNamesIgnored,
  queueSectionsApi,
  readKeysParam,
  splitIgnored,
  writeKeysParam,
  type QueueSectionDto,
} from './queueSections'

// GitHub #281: sections defined by queries, placed first-match (or every one that repeats), collapsible and hideable, kept per person
// and in the URL.
const section = (key: string, order: number, repeat = false): QueueSectionDto => ({
  key,
  name: key,
  query: 'x',
  builtIn: null,
  order,
  collapsed: false,
  hidden: false,
  repeat,
  source: 'instance',
})

const run = (id: string, sections: string[]) => ({ id, sections }) as unknown as ReviewRunSummaryDto

describe('GH281 section placement', () => {
  afterEach(() => forceReviewApiMode(null))

  it('GH281_a_run_goes_to_its_first_matching_section_and_a_repeat_section_keeps_it_going', () => {
    forceReviewApiMode('http')
    const custom = [section('s:large', 10, true), section('s:deploys', 20), section('s:bots', 90)]
    const runs = [run('a', ['s:large', 's:deploys', 's:bots']), run('b', ['s:bots']), run('c', ['s:large']), run('d', [])]

    const placed = placeInSections(runs, (r) => r, custom)

    expect(placed.sections.get('s:large')?.map((r) => r.id)).toEqual(['a', 'c'])
    expect(placed.sections.get('s:deploys')?.map((r) => r.id)).toEqual(['a'])
    expect(placed.sections.get('s:bots')?.map((r) => r.id)).toEqual(['b'])
    // Only a repeat section lets a run through to the built-in sections.
    expect(placed.rest.map((r) => r.id)).toEqual(['c', 'd'])
  })

  it('GH281_the_url_value_lists_the_keys_only_while_they_differ_from_the_defaults', () => {
    expect(readKeysParam(null)).toBeNull()
    expect(readKeysParam('none')).toEqual([])
    expect(readKeysParam('me, MY:Portal')).toEqual(['me', 'my:portal'])
    expect(writeKeysParam(['rest'], ['rest'])).toBeNull()
    expect(writeKeysParam([], ['rest'])).toBe('none')
    expect(writeKeysParam(['me', 'rest'], ['rest'])).toBe('me,rest')
  })
})

describe('GH281 own sections on the runs list', () => {
  beforeEach(async () => {
    forceReviewApiMode('fake')
    await queueSectionsApi.put({ personal: [], state: {} })
    useReviewUiStore.setState({ runsFilters: EMPTY_RUNS_FILTERS })
    window.localStorage.removeItem(RUN_SECTIONS_STORAGE_KEY)
    window.history.replaceState(null, '', '/reviews')
  })

  afterEach(async () => {
    await queueSectionsApi.put({ personal: [], state: {} })
    forceReviewApiMode(null)
    window.history.replaceState(null, '', '/')
  })

  async function addPortalSection() {
    const user = userEvent.setup()
    await user.click(await screen.findByTestId('review-section-add', {}, { timeout: 8000 }))
    await user.type(screen.getByTestId('review-section-add-name'), 'Portal')
    await user.clear(screen.getByTestId('review-section-add-query'))
    await user.type(screen.getByTestId('review-section-add-query'), 'web-portal')
    await user.click(screen.getByTestId('review-section-add-submit'))
    return user
  }

  const portal = () => screen.queryAllByTestId('review-run-section-custom').find((s) => s.dataset.key === 'my:portal')

  it('GH281_an_own_section_takes_its_runs_out_of_the_built_in_sections_and_its_count_matches_the_rows', async () => {
    renderWithProviders(<ReviewRunsPage />)
    await screen.findByTestId('review-run-sections', {}, { timeout: 8000 })
    await addPortalSection()

    await waitFor(() => expect(portal()).toBeDefined(), { timeout: 8000 })
    const rows = within(portal()!).queryAllByTestId('review-run-section-row')
    expect(rows.length).toBeGreaterThan(0)
    expect(Number(within(portal()!).getByTestId('review-run-section-count').textContent)).toBe(rows.length)
    const taken = new Set(rows.map((r) => r.dataset.run))
    for (const builtIn of screen.getAllByTestId(/^review-run-section-(me|anyone|team)$/))
      for (const row of within(builtIn).queryAllByTestId('review-run-section-row')) expect(taken.has(row.dataset.run)).toBe(false)
  })

  it('GH281_a_hidden_section_stays_hidden_after_a_reload_and_shows_again_from_the_hidden_line', async () => {
    const { unmount } = renderWithProviders(<ReviewRunsPage />)
    await screen.findByTestId('review-run-sections', {}, { timeout: 8000 })
    const user = await addPortalSection()
    await waitFor(() => expect(portal()).toBeDefined(), { timeout: 8000 })

    await user.click(within(portal()!).getByTestId('review-run-section-hide'))

    await waitFor(() => expect(portal()).toBeUndefined())
    expect(new URLSearchParams(window.location.search).get('hidden')).toBe('my:portal')
    unmount()

    renderWithProviders(<ReviewRunsPage />)
    const hiddenLine = await screen.findByTestId('review-sections-hidden', {}, { timeout: 8000 })
    expect(portal()).toBeUndefined()
    await user.click(within(hiddenLine).getAllByTestId('review-sections-show').find((b) => b.dataset.key === 'my:portal')!)

    await waitFor(() => expect(portal()).toBeDefined())
    expect(new URLSearchParams(window.location.search).get('hidden')).toBeNull()
  })

  it('GH281_collapsing_a_section_is_kept_in_the_url', async () => {
    renderWithProviders(<ReviewRunsPage />)
    const me = await screen.findByTestId('review-run-section-me', {}, { timeout: 8000 })

    await userEvent.setup().click(within(me).getByRole('button', { name: /^Mine: waiting for me/ }))

    await waitFor(() => expect(within(me).getByRole('button', { name: /^Mine: waiting for me/ })).toHaveAttribute('aria-expanded', 'false'))
    expect(readKeysParam(new URLSearchParams(window.location.search).get('collapsed'))).toEqual(expect.arrayContaining(['me', 'rest']))
  })
})

describe('GH281 configured sections on the review queue', () => {
  afterEach(() => {
    forceReviewApiMode(null)
    window.history.replaceState(null, '', '/')
  })

  it('GH281_a_configured_section_takes_the_queue_items_the_server_tagged_out_of_the_queue_table', async () => {
    forceReviewApiMode('http')
    const fake = createFakeReviewApi({ latencyMs: 0, now: () => Date.parse('2026-12-15T12:00:00Z') })
    const queue = await fake.getQueue('All')
    const payments = queue.items.filter((i) => i.run.subject.repo === 'lumen/payments-api')
    expect(payments.length).toBeGreaterThan(0)
    // The server tags each run with the sections its query matches.
    const tagged = { ...queue, items: queue.items.map((i) => (payments.includes(i) ? { ...i, run: { ...i.run, sections: ['s:payments'] } } : i)) }
    const sections = [...BUILT_IN_SECTIONS, { ...section('s:payments', 20), name: 'Payments', query: 'repo:lumen/payments-api' }]
    server.use(
      http.get('/api/review-me', () => HttpResponse.json({ login: 'asmith', displayName: 'A Smith', teams: ['payments-core'] })),
      http.get('/api/review-queue', () => HttpResponse.json(tagged)),
      http.get('/api/review-queue-sections', () => HttpResponse.json({ sections, state: {} })),
      http.get('/api/review-queue-filters', () => HttpResponse.json({ filters: [], saved: [], on: {}, qualifiers: [] })),
    )
    useReviewUiStore.getState().setQueueScope('All')
    window.history.replaceState(null, '', '/review-queue')
    const { queryClient } = renderWithProviders(<ReviewQueuePage />)
    await settleQueries(queryClient)

    const block = await screen.findByTestId('review-queue-section', {}, { timeout: 8000 })
    expect(within(block).getByText('Payments')).toBeInTheDocument()
    expect(Number(within(block).getByTestId('review-run-section-count').textContent)).toBe(payments.length)
    for (const item of payments) {
      expect(within(block).getByTestId(`review-queue-row-${item.run.id}`)).toBeInTheDocument()
      expect(screen.getAllByTestId(`review-queue-row-${item.run.id}`)).toHaveLength(1)
    }
  })
})

// GitHub #344: a section's view of the viewer's ignored PRs.
describe('GH344 splitIgnored', () => {
  const r = (id: string, ignoredByMe: boolean) => ({ id, ignoredByMe }) as unknown as ReviewRunSummaryDto
  const items = [r('a', true), r('b', false), r('c', true)]

  it('GH344_hide_show_and_only_split_the_section_and_count_the_ignored', () => {
    expect(splitIgnored(items, (x) => x, 'hide')).toEqual({ shown: [items[1]], ignored: 2 })
    expect(splitIgnored(items, (x) => x, 'show').shown).toEqual(items)
    expect(splitIgnored(items, (x) => x, 'only').shown.map((x) => x.id)).toEqual(['a', 'c'])
  })

  it('GH344_a_query_naming_ignored_decides_for_itself', () => {
    expect(queryNamesIgnored('ignored:me')).toBe(true)
    expect(queryNamesIgnored('repo:acme/* -ignored:me')).toBe(true)
    expect(queryNamesIgnored('(ignored:ana OR author:@me)')).toBe(true)
    expect(queryNamesIgnored('notignored:me')).toBe(false)
    expect(queryNamesIgnored('ignores:>2')).toBe(false)
    expect(queryNamesIgnored(undefined)).toBe(false)
  })
})
