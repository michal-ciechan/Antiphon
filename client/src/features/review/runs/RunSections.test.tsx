import { afterEach, beforeEach, describe, expect, it } from 'vitest'
import { act, renderWithProviders, screen, userEvent, waitFor, within } from '../../../test/utils'
import { forceReviewApiMode } from '../reviewApi'
import { ReviewRunsPage } from '../ReviewRunsPage'
import { EMPTY_RUNS_FILTERS, useReviewUiStore } from '../useReviewUiStore'
import { RUN_SECTIONS_STORAGE_KEY } from './runSectionModel'

// GitHub #226: the runs list in sections by who must act, with a remembered flat-grid toggle and counts that match the rows.
beforeEach(() => {
  forceReviewApiMode('fake')
  useReviewUiStore.setState({ runsFilters: EMPTY_RUNS_FILTERS })
  window.localStorage.removeItem(RUN_SECTIONS_STORAGE_KEY)
  window.history.replaceState(null, '', '/reviews')
})

afterEach(() => {
  forceReviewApiMode(null)
  window.localStorage.removeItem(RUN_SECTIONS_STORAGE_KEY)
  window.history.replaceState(null, '', '/')
})

function expectCountsMatchRows() {
  for (const section of screen.getAllByTestId(/^review-run-section-(me|anyone|team)$/)) {
    const count = Number(within(section).getByTestId('review-run-section-count').textContent)
    expect(within(section).queryAllByTestId('review-run-section-row')).toHaveLength(count)
  }
}

describe('GH226 run sections', () => {
  it('GH226_sections_are_the_default_with_everything_else_collapsed_and_counts_match_the_rows', async () => {
    renderWithProviders(<ReviewRunsPage />)

    const sections = await screen.findByTestId('review-run-sections', {}, { timeout: 8000 })
    expect(within(sections).getByText('Waiting for me')).toBeInTheDocument()
    expect(within(sections).getByText('Waiting for anyone')).toBeInTheDocument()
    expect(within(screen.getByTestId('review-run-section-rest')).getByRole('button', { name: /^Everything else/ })).toHaveAttribute('aria-expanded', 'false')
    expectCountsMatchRows()

    // The filters apply inside every section: counts still match the rows shown.
    act(() => useReviewUiStore.getState().patchRunsFilters({ humans: true }))
    await waitFor(() => expectCountsMatchRows(), { timeout: 8000 })
  })

  it('GH226_the_flat_grid_toggle_works_and_is_remembered_per_person', async () => {
    const { unmount } = renderWithProviders(<ReviewRunsPage />)
    await screen.findByTestId('review-run-sections', {}, { timeout: 8000 })

    await userEvent.setup().click(within(screen.getByTestId('review-runs-sections-toggle')).getByText('Flat list'))

    await waitFor(() => expect(screen.queryByTestId('review-run-sections')).not.toBeInTheDocument(), { timeout: 8000 })
    const stored = JSON.parse(window.localStorage.getItem(RUN_SECTIONS_STORAGE_KEY) ?? '{}') as Record<string, { flat: boolean }>
    expect(Object.values(stored).map((p) => p.flat)).toEqual([true])
    unmount()

    renderWithProviders(<ReviewRunsPage />)
    await screen.findByTestId('review-runs-sections-toggle', {}, { timeout: 8000 })
    expect(screen.queryByTestId('review-run-sections')).not.toBeInTheDocument()
  })
})
