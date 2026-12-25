import { afterEach, beforeEach, describe, expect, it } from 'vitest'
import { renderWithProviders, screen, userEvent, waitFor, within } from '../../../test/utils'
import { queueSectionsApi } from '../queue/queueSections'
import { forceReviewApiMode } from '../reviewApi'
import { ReviewRunsPage } from '../ReviewRunsPage'
import { EMPTY_RUNS_FILTERS, useReviewUiStore } from '../useReviewUiStore'

beforeEach(() => {
  forceReviewApiMode('fake')
  useReviewUiStore.setState({ runsFilters: EMPTY_RUNS_FILTERS })
  window.localStorage.clear()
  window.history.replaceState(null, '', '/reviews')
})
afterEach(() => {
  forceReviewApiMode(null)
  window.localStorage.clear()
  window.history.replaceState(null, '', '/')
})

const page = () => renderWithProviders(<ReviewRunsPage />)
// The fake review API answers each call after 250 ms and the whole page renders in jsdom. On loaded server2 the page took
// 2.6 to 3.3 s to draw its sections, and a taken review 1.6 to 2.0 s to reach yours (a take, then the list again).
const SETTLE = { timeout: 8000 }

describe('the review list', () => {
  it('keeps the cards, with two-line rows in them', async () => {
    const user = userEvent.setup()
    page()
    const card = (await screen.findAllByTestId('review-run-section-team', {}, SETTLE))[0]
    expect(within(card).getAllByTestId('review-run-section-row').length).toBeGreaterThan(0)
    expect(within(card).getAllByTestId('review-run-line-wait').length).toBeGreaterThan(0)
    const fold = within(card).getByRole('button', { expanded: true })
    await user.click(fold)
    expect(fold).toHaveAttribute('aria-expanded', 'false')
  })

  it('takes a review from the row, and it moves to yours', async () => {
    const user = userEvent.setup()
    page()
    const team = (await screen.findAllByTestId('review-run-section-team', {}, SETTLE))[0]
    const row = within(team).getAllByTestId('review-run-section-row')[0]
    const id = row.getAttribute('data-run')
    await user.click(within(row).getByTestId('review-run-pick-up'))
    await waitFor(() => {
      const yours = screen.getByTestId('review-run-section-me')
      expect(within(yours).getAllByTestId('review-run-section-row').map((r) => r.getAttribute('data-run'))).toContain(id)
    }, SETTLE)
  })

  it('keeps the numbers as filters in the short strip', async () => {
    const user = userEvent.setup()
    page()
    const people = await screen.findByRole('button', { name: /Waiting for people/ }, SETTLE)
    await user.click(people)
    expect(people).toHaveAttribute('aria-pressed', 'true')
    expect(useReviewUiStore.getState().runsFilters.humans).toBe(true)
  })

  it('filters by a saved filter from its chip, and deletes one of your own', async () => {
    const user = userEvent.setup()
    await queueSectionsApi.put({ personal: [{ name: 'Portal', query: 'web-portal' }], state: {} })
    try {
      page()
      const chip = await screen.findByRole('checkbox', { name: /^Portal \d+$/ }, SETTLE)
      await waitFor(() => expect(chip).toHaveAccessibleName(/^Portal [1-9]/))
      const count = Number(/\d+/.exec(chip.closest('.mantine-Chip-root')!.textContent!)![0])
      await user.click(chip)
      await waitFor(() => expect(window.location.search).toContain('saved=my%3Aportal'))
      await waitFor(() => expect(new Set(screen.getAllByTestId('review-run-section-row').map((r) => r.dataset.run)).size).toBe(count))

      await user.click(screen.getByRole('button', { name: 'Delete the Portal filter' }))
      await waitFor(() => expect(screen.queryByRole('checkbox', { name: /^Portal/ })).not.toBeInTheDocument())
      expect(window.location.search).not.toContain('saved=')
    } finally {
      await queueSectionsApi.put({ personal: [], state: {} })
    }
  })
})
