import { useEffect, useRef } from 'react'
import { useSearchParams } from 'react-router'
import type { ReviewRunStatus } from '../../../api/reviewEngine'
import { readUrlEnum, readUrlFlag, readUrlList } from '../../../shared/useUrlState'
import { RUN_STATUS_META } from '../reviewMeta'
import { EMPTY_RUNS_FILTERS, useReviewUiStore, type RunsFilters, type RunsView } from '../useReviewUiStore'

/**
 * GitHub #265: the runs list's filters, search and view in the URL (`status`, `humans`, `deep`, `model`, `repo`, `q`, `view`). The
 * filters also live in the review UI store, so they survive opening a run and coming back; the URL and the store are kept in step:
 * a URL that changed from outside (the first load of a link, back or forward) wins, and a filter changed on the page is written back,
 * replacing the history entry.
 */
const RUNS_KEYS = ['status', 'humans', 'deep', 'model', 'repo', 'q', 'view'] as const
const RUN_VIEWS: readonly RunsView[] = ['table', 'board']

export interface RunsUrlState {
  filters: RunsFilters
  view: RunsView
}

export function readRunsUrlState(params: URLSearchParams): RunsUrlState {
  return {
    filters: {
      statuses: readUrlList(params, 'status', Object.keys(RUN_STATUS_META)) as ReviewRunStatus[],
      humans: readUrlFlag(params, 'humans'),
      deepRounds: readUrlFlag(params, 'deep'),
      models: readUrlList(params, 'model'),
      repo: params.get('repo') || null,
      q: params.get('q') ?? '',
    },
    view: readUrlEnum(params, 'view', RUN_VIEWS, 'table'),
  }
}

/** `params` with the runs keys set from `state`: only values that differ from the defaults are written. */
export function writeRunsUrlState(params: URLSearchParams, state: RunsUrlState): URLSearchParams {
  const next = new URLSearchParams(params)
  for (const key of RUNS_KEYS) next.delete(key)
  const { filters, view } = state
  if (filters.statuses.length > 0) next.set('status', filters.statuses.join(','))
  if (filters.humans) next.set('humans', '1')
  if (filters.deepRounds) next.set('deep', '1')
  if (filters.models.length > 0) next.set('model', filters.models.join(','))
  if (filters.repo) next.set('repo', filters.repo)
  if (filters.q !== EMPTY_RUNS_FILTERS.q) next.set('q', filters.q)
  if (view !== 'table') next.set('view', view)
  return next
}

/** The runs keys of `params` in a fixed order, to compare two states. */
function runsPart(params: URLSearchParams): string {
  return RUNS_KEYS.map((key) => `${key}=${params.get(key) ?? ''}`).join('&')
}

/** Keeps the store's runs filters and view in step with the URL (see the module comment). */
export function useRunsFiltersInUrl() {
  const [params, setParams] = useSearchParams()
  const filters = useReviewUiStore((s) => s.runsFilters)
  const view = useReviewUiStore((s) => s.runsView)
  const synced = useRef<string | null>(null)
  useEffect(() => {
    const urlPart = runsPart(params)
    const storePart = runsPart(writeRunsUrlState(new URLSearchParams(), { filters, view }))
    if (urlPart === storePart) {
      synced.current = urlPart
      return
    }
    const emptyUrl = urlPart === runsPart(new URLSearchParams())
    if (urlPart !== synced.current && !(synced.current === null && emptyUrl)) {
      // The URL moved on its own (a link, back or forward): it wins.
      const fromUrl = readRunsUrlState(params)
      useReviewUiStore.setState({ runsFilters: fromUrl.filters, runsView: fromUrl.view })
      synced.current = urlPart
      return
    }
    // A filter changed on the page, or the page opened bare while the store kept filters from earlier: write them to the URL.
    synced.current = storePart
    setParams((previous) => writeRunsUrlState(previous, { filters, view }), { replace: true })
  }, [params, filters, view, setParams])
}
