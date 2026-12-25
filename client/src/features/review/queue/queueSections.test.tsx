import { afterEach, beforeEach, describe, expect, it } from 'vitest'
import type { ReviewRunSummaryDto } from '../../../api/reviewEngine'
import { MOUNT, renderWithProviders, screen, userEvent, waitFor, within } from '../../../test/utils'
import { forceReviewApiMode } from '../reviewApi'
import { ReviewRunsPage } from '../ReviewRunsPage'
import { EMPTY_RUNS_FILTERS, useReviewUiStore } from '../useReviewUiStore'
import { RUN_SECTIONS_STORAGE_KEY, sectionRuns } from '../runs/runSectionModel'
import { RunSectionsView } from '../runs/RunSections'
import { queryNamesIgnored, queueSectionsApi, readKeysParam, splitIgnored, useSectionView, writeKeysParam } from './queueSections'

// GitHub #281: sections are collapsible and hideable, kept per person and in the URL.
describe('GH281 section keys in the URL', () => {
  it('GH281_the_url_value_lists_the_keys_only_while_they_differ_from_the_defaults', () => {
    expect(readKeysParam(null)).toBeNull()
    expect(readKeysParam('none')).toEqual([])
    expect(readKeysParam('me, MY:Portal')).toEqual(['me', 'my:portal'])
    expect(writeKeysParam(['rest'], ['rest'])).toBeNull()
    expect(writeKeysParam([], ['rest'])).toBe('none')
    expect(writeKeysParam(['me', 'rest'], ['rest'])).toBe('me,rest')
  })
})

/** The runs list's sections with the real section view (URL and per-person state), over one of the viewer's PRs waiting for approval. */
function Sections() {
  const view = useSectionView()
  const mine = {
    id: 'r1', status: 'AtGate', stage: 'Approval', waitingOn: 'Humans', openGate: null, costUsd: 0, updatedAt: '2026-12-15T09:00:00Z',
    subject: { repo: 'acme/api', prNumber: 1, title: 'PR 1', authorLogin: 'asmith', owners: [] },
  } as unknown as ReviewRunSummaryDto
  return <RunSectionsView builtIn={sectionRuns([mine], { login: 'asmith', teams: [] })} view={view} login="asmith" />
}

describe('GH281 sections on the runs list', () => {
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

  // The sections alone, not the whole page: two page mounts and their clicks took 10.4 s alone and 22.9 s at load 37. The page's use of
  // the same section view is the collapse test below.
  it('GH281_a_hidden_section_stays_hidden_after_a_reload_and_shows_again_from_the_hidden_line', async () => {
    const user = userEvent.setup()
    const { unmount } = renderWithProviders(<Sections />)
    const mine = await screen.findByTestId('review-run-section-my-prs', {}, MOUNT)

    await user.click(within(mine).getByTestId('review-run-section-hide'))

    await waitFor(() => expect(screen.queryByTestId('review-run-section-my-prs')).not.toBeInTheDocument())
    expect(new URLSearchParams(window.location.search).get('hidden')).toBe('my-prs')
    unmount()

    renderWithProviders(<Sections />)
    const hiddenLine = await screen.findByTestId('review-sections-hidden', {}, MOUNT)
    expect(screen.queryByTestId('review-run-section-my-prs')).not.toBeInTheDocument()
    await user.click(within(hiddenLine).getAllByTestId('review-sections-show').find((b) => b.dataset.key === 'my-prs')!)

    expect(await screen.findByTestId('review-run-section-my-prs')).toBeInTheDocument()
    expect(new URLSearchParams(window.location.search).get('hidden')).toBeNull()
  })

  it('GH281_collapsing_a_section_is_kept_in_the_url', async () => {
    renderWithProviders(<ReviewRunsPage />)
    const me = await screen.findByTestId('review-run-section-me', {}, MOUNT)

    await userEvent.setup().click(within(me).getByRole('button', { name: /^Mine: waiting for me/ }))

    await waitFor(() => expect(within(me).getByRole('button', { name: /^Mine: waiting for me/ })).toHaveAttribute('aria-expanded', 'false'))
    expect(readKeysParam(new URLSearchParams(window.location.search).get('collapsed'))).toEqual(expect.arrayContaining(['me', 'rest']))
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
