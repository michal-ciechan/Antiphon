import { HttpResponse, http } from 'msw'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { httpReviewApi } from '../../../api/reviewEngine'
import { server } from '../../../test/mocks/server'
import { MOUNT, renderWithProviders, screen, userEvent, waitFor } from '../../../test/utils'
import { createFakeReviewApi } from '../fake/fakeReviewApi'
import { fakeReviewApi, forceReviewApiMode } from '../reviewApi'
import { ReviewRunsPage } from '../ReviewRunsPage'
import { EMPTY_RUNS_FILTERS, useReviewUiStore } from '../useReviewUiStore'
import { isFinishedRun } from './runFilters'
import { SHOW_FINISHED_STORAGE_KEY } from './showFinished'

// GitHub #116: the runs list hides finished runs by default, with a remembered "Show finished" toggle.
beforeEach(() => {
  forceReviewApiMode('fake')
  useReviewUiStore.setState({ runsFilters: EMPTY_RUNS_FILTERS })
  window.localStorage.removeItem(SHOW_FINISHED_STORAGE_KEY)
  window.history.replaceState(null, '', '/reviews')
})

afterEach(() => {
  forceReviewApiMode(null)
  vi.restoreAllMocks()
  window.localStorage.removeItem(SHOW_FINISHED_STORAGE_KEY)
  window.history.replaceState(null, '', '/')
})

/** The switch is in the Filters menu. */
async function openFilters() {
  await userEvent.setup().click(await screen.findByRole('button', { name: /^Filters/ }))
  return screen.findByTestId('review-runs-show-finished')
}

describe('GH116 show finished runs', () => {
  it('GH116_default_view_asks_for_active_runs_and_counts_the_hidden_ones', async () => {
    const list = vi.spyOn(fakeReviewApi, 'listRuns')
    const expected = (await fakeReviewApi.listRuns({ active: true })).finishedHidden
    expect(expected).toBeGreaterThan(0)
    list.mockClear()

    renderWithProviders(<ReviewRunsPage />)

    expect(await screen.findByText(new RegExp(` ${expected} finished hidden `), {}, MOUNT)).toBeInTheDocument()
    expect(await openFilters()).not.toBeChecked()
    expect(list).toHaveBeenCalledWith(expect.objectContaining({ active: true }))
    expect(list.mock.calls.every(([filter]) => filter?.active === true)).toBe(true)
    expect(screen.queryByRole('checkbox', { name: /^Merged/ })).not.toBeInTheDocument()
    expect(window.location.search).toBe('')
  })

  it('GH116_toggle_shows_finished_writes_url_and_local_storage', async () => {
    const list = vi.spyOn(fakeReviewApi, 'listRuns')
    renderWithProviders(<ReviewRunsPage />)
    const toggle = await openFilters()

    await userEvent.setup().click(toggle)

    await waitFor(() => expect(window.location.search).toBe('?finished=show'))
    expect(window.localStorage.getItem(SHOW_FINISHED_STORAGE_KEY)).toBe('show')
    await waitFor(() => expect(list).toHaveBeenCalledWith(expect.objectContaining({ active: undefined })))
    expect(screen.queryByText(/finished hidden/)).not.toBeInTheDocument()
    expect(screen.getByTestId('review-runs-show-finished')).toBeChecked()
  })

  it('GH116_url_wins_over_local_storage', async () => {
    window.localStorage.setItem(SHOW_FINISHED_STORAGE_KEY, 'show')
    window.history.replaceState(null, '', '/reviews?finished=hide')
    const list = vi.spyOn(fakeReviewApi, 'listRuns')

    renderWithProviders(<ReviewRunsPage />)

    expect(await openFilters()).not.toBeChecked()
    expect(list.mock.calls.every(([filter]) => filter?.active === true)).toBe(true)
    expect(window.location.search).toBe('?finished=hide')
  })

  it('GH116_remembered_show_goes_into_the_url_so_a_link_shows_the_same_view', async () => {
    window.localStorage.setItem(SHOW_FINISHED_STORAGE_KEY, 'show')
    window.history.replaceState(null, '', '/reviews?gate=MergeGate')

    renderWithProviders(<ReviewRunsPage />)

    expect(await openFilters()).toBeChecked()
    await waitFor(() => expect(new URLSearchParams(window.location.search).get('finished')).toBe('show'))
    expect(new URLSearchParams(window.location.search).get('gate')).toBe('MergeGate')
  })

  it('GH116_blocked_local_storage_falls_back_to_hidden_and_the_toggle_still_works', async () => {
    vi.spyOn(Storage.prototype, 'getItem').mockImplementation(() => {
      throw new Error('blocked')
    })
    vi.spyOn(Storage.prototype, 'setItem').mockImplementation(() => {
      throw new Error('blocked')
    })
    renderWithProviders(<ReviewRunsPage />)
    const toggle = await openFilters()
    expect(toggle).not.toBeChecked()

    await userEvent.setup().click(toggle)

    await waitFor(() => expect(window.location.search).toBe('?finished=show'))
    expect(screen.getByTestId('review-runs-show-finished')).toBeChecked()
  })

  it('GH116_http_api_sends_active_and_a_comma_separated_status_list', async () => {
    let seen: URL | undefined
    server.use(
      http.get('/api/review-runs', ({ request }) => {
        seen = new URL(request.url)
        return HttpResponse.json({ items: [], total: 0, activeOnly: true, finished: 4, finishedHidden: 4, failedActiveDays: 7 })
      }),
    )

    const result = await httpReviewApi.listRuns({ statuses: ['Queued', 'Failed', 'Queued'], active: true, repo: 'acme/widgets' })

    expect(seen?.searchParams.get('status')).toBe('Queued,Failed')
    expect(seen?.searchParams.get('active')).toBe('true')
    expect(seen?.searchParams.get('repo')).toBe('acme/widgets')
    expect(result.finishedHidden).toBe(4)
    await httpReviewApi.listRuns({})
    expect(seen?.search).toBe('')
  })

  it('GH116_fake_api_splits_active_and_finished_with_the_failed_window', async () => {
    const now = Date.parse('2026-12-03T12:00:00Z')
    const day = 24 * 60 * 60_000
    expect(isFinishedRun({ status: 'Merged', updatedAt: new Date(now).toISOString() }, now)).toBe(true)
    expect(isFinishedRun({ status: 'Closed', updatedAt: new Date(now).toISOString() }, now)).toBe(true)
    expect(isFinishedRun({ status: 'SkippedBudget', updatedAt: new Date(now).toISOString() }, now)).toBe(true)
    expect(isFinishedRun({ status: 'Failed', updatedAt: new Date(now - 6 * day).toISOString() }, now)).toBe(false)
    expect(isFinishedRun({ status: 'Failed', updatedAt: new Date(now - 8 * day).toISOString() }, now)).toBe(true)
    expect(isFinishedRun({ status: 'AwaitingMerge', updatedAt: new Date(now - 90 * day).toISOString() }, now)).toBe(false)

    const fake = createFakeReviewApi({ latencyMs: 0, now: () => now })
    const all = await fake.listRuns()
    const active = await fake.listRuns({ active: true })
    expect(active.items.some((r) => r.status === 'Merged' || r.status === 'Closed')).toBe(false)
    expect(active.items.length + (active.finishedHidden ?? 0)).toBe(all.items.length)
    expect(all.finishedHidden).toBe(0)
    expect(all.finished).toBe(active.finishedHidden)
    const listed = await fake.listRuns({ statuses: ['Merged', 'Closed'] })
    expect(new Set(listed.items.map((r) => r.status))).toEqual(new Set(['Merged', 'Closed']))
  })
})
