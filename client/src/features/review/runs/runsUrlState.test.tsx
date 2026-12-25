import { afterEach, beforeEach, describe, expect, it } from 'vitest'
import { act, renderHookWithProviders } from '../../../test/utils'
import { EMPTY_RUNS_FILTERS, useReviewUiStore } from '../useReviewUiStore'
import { readRunsUrlState, useRunsFiltersInUrl, writeRunsUrlState } from './runsUrlState'

beforeEach(() => useReviewUiStore.setState({ runsFilters: EMPTY_RUNS_FILTERS, runsView: 'table' }))
afterEach(() => window.history.replaceState(null, '', '/'))

describe('the runs list keeps its filters, search and view in the URL (GitHub #265)', () => {
  it('reads and writes only what differs from the defaults and ignores unknown statuses', () => {
    const state = readRunsUrlState(new URLSearchParams('status=AtGate,Bogus,Running&humans=1&deep=yes&model=opus&repo=acme/w&q=lease&view=board&gate=MergeGate'))
    expect(state).toEqual({
      filters: { statuses: ['AtGate', 'Running'], humans: true, deepRounds: false, models: ['opus'], repo: 'acme/w', q: 'lease' },
      view: 'board',
    })
    const written = writeRunsUrlState(new URLSearchParams('gate=MergeGate&q=old'), state)
    expect(Object.fromEntries(written)).toEqual({
      gate: 'MergeGate', status: 'AtGate,Running', humans: '1', model: 'opus', repo: 'acme/w', q: 'lease', view: 'board',
    })
    expect(writeRunsUrlState(new URLSearchParams('gate=MergeGate&q=old'), { filters: EMPTY_RUNS_FILTERS, view: 'table' }).toString())
      .toBe('gate=MergeGate')
  })

  it('a link fills the filters, a change on the page is written back, and back or forward wins again', () => {
    window.history.replaceState(null, '', '/reviews?status=AtGate&q=lease&view=board&humans=1')
    renderHookWithProviders(() => useRunsFiltersInUrl())
    expect(useReviewUiStore.getState().runsFilters).toMatchObject({ statuses: ['AtGate'], q: 'lease', humans: true })
    expect(useReviewUiStore.getState().runsView).toBe('board')

    act(() => useReviewUiStore.getState().patchRunsFilters({ q: '', humans: false }))
    expect(Object.fromEntries(new URLSearchParams(window.location.search))).toEqual({ status: 'AtGate', view: 'board' })

    act(() => {
      window.history.pushState(null, '', '/reviews?repo=acme/w')
      window.dispatchEvent(new PopStateEvent('popstate'))
    })
    expect(useReviewUiStore.getState().runsFilters).toMatchObject({ statuses: [], repo: 'acme/w' })
    expect(useReviewUiStore.getState().runsView).toBe('table')
  })

  it('a bare address keeps the filters the store held from before (coming back from a run) and shows them in the URL', () => {
    useReviewUiStore.setState({ runsFilters: { ...EMPTY_RUNS_FILTERS, statuses: ['Running'] } })
    window.history.replaceState(null, '', '/reviews')
    renderHookWithProviders(() => useRunsFiltersInUrl())
    expect(useReviewUiStore.getState().runsFilters.statuses).toEqual(['Running'])
    expect(new URLSearchParams(window.location.search).get('status')).toBe('Running')
  })
})
