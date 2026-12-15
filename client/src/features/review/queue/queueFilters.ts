import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { useCallback, useMemo } from 'react'
import { useSearchParams } from 'react-router'
import { ApiError, apiGet, apiPut } from '../../../api/client'
import { currentReviewApiMode } from '../reviewApi'

/**
 * GitHub #280: the review queue's and runs list's named filter chips. Each chip is a query in the review list query syntax
 * (docs/features/012-review-engine/queue-filters.md); the server reads it (`q=`), so the chips and the search box send one query.
 */
export interface QueueFilterDto {
  name: string
  query: string
  defaultOn: boolean
  icon?: string | null
  /** `instance`, `org:<org>`, `team:<org/team>`, or `mine` for the viewer's own saved filter */
  source: string
}

export interface QualifierHelp {
  qualifier: string
  values: string
  example: string
  meaning: string
}

export interface QueueFiltersDto {
  filters: QueueFilterDto[]
  saved: QueueFilterDto[]
  /** the chips the viewer toggled, by name: on (true) or off (false) */
  on: Record<string, boolean>
  qualifiers: QualifierHelp[]
}

export interface SavedQueueFilter {
  name: string
  query: string
  default?: 'on' | 'off'
}

export interface QueueFiltersUpdate {
  saved?: SavedQueueFilter[]
  on?: Record<string, boolean>
}

export const QUEUE_FILTERS_KEY = ['reviewQueueFilters'] as const

/** The URL parameter holding the chips that are on, when that differs from the configured defaults; `none` is no chip. */
export const CHIPS_PARAM = 'chips'
const NONE = 'none'

/** The fake API has no configured filters: the chips row then offers only the viewer's own saved filters (kept for the session). */
let fakeFilters: QueueFiltersDto = { filters: [], saved: [], on: {}, qualifiers: [] }

export const queueFiltersApi = {
  get: (): Promise<QueueFiltersDto> =>
    currentReviewApiMode() === 'http' ? apiGet<QueueFiltersDto>('/review-queue-filters') : Promise.resolve(fakeFilters),
  put: (update: QueueFiltersUpdate): Promise<QueueFiltersDto> => {
    if (currentReviewApiMode() === 'http') return apiPut<QueueFiltersDto>('/review-queue-filters', update)
    fakeFilters = {
      ...fakeFilters,
      saved: update.saved
        ? update.saved.map((f) => ({ name: f.name, query: f.query, defaultOn: f.default === 'on', icon: null, source: 'mine' }))
        : fakeFilters.saved,
      on: update.on ?? fakeFilters.on,
    }
    return Promise.resolve(fakeFilters)
  },
}

export function useQueueFilters() {
  return useQuery({ queryKey: QUEUE_FILTERS_KEY, queryFn: queueFiltersApi.get, staleTime: 60_000 })
}

export function useSaveQueueFilters() {
  const client = useQueryClient()
  return useMutation({
    mutationFn: queueFiltersApi.put,
    onSuccess: (data) => client.setQueryData(QUEUE_FILTERS_KEY, data),
  })
}

/** The queries ANDed, each in parentheses, blank ones left out (as the server's ReviewRunQuery.Combine). */
export function combineQueries(parts: (string | null | undefined)[]): string {
  const kept = parts.map((p) => p?.trim() ?? '').filter((p) => p.length > 0)
  return kept.length === 1 ? kept[0] : kept.map((p) => `(${p})`).join(' ')
}

/** The chip names in a `chips` URL value; null when the URL does not say. */
export function readChipsParam(raw: string | null): string[] | null {
  if (raw === null) return null
  if (raw === NONE || raw === '') return []
  return raw
    .split(',')
    .map((name) => name.trim())
    .filter((name) => name.length > 0)
}

/** The `chips` URL value for these names, or null when they are the configured defaults. */
export function writeChipsParam(active: string[], defaults: string[]): string | null {
  const same = active.length === defaults.length && active.every((name) => defaults.includes(name))
  if (same) return null
  return active.length === 0 ? NONE : active.join(',')
}

/** A query the server refused (400 invalid_query): its message, for an inline error under the search box. */
export function invalidQueryMessage(error: unknown): string | null {
  if (!(error instanceof ApiError) || error.status !== 400) return null
  const body = error.body as { code?: unknown; detail?: unknown } | null
  if (!body || body.code !== 'invalid_query') return null
  return typeof body.detail === 'string' ? body.detail : 'The query does not read.'
}

export interface QueueChip extends QueueFilterDto {
  on: boolean
}

/**
 * The chips (configured, then the viewer's saved ones) and which are on. The URL's `chips` wins; a bare URL takes the viewer's
 * remembered toggles over each chip's default. A toggle writes the URL (only while it differs from the configured defaults) and is
 * remembered for the viewer.
 */
export function useQueueChips() {
  const filters = useQueueFilters()
  const save = useSaveQueueFilters()
  const [params, setParams] = useSearchParams()
  const data = filters.data
  const all = useMemo(() => [...(data?.filters ?? []), ...(data?.saved ?? [])], [data])
  const defaults = useMemo(() => all.filter((c) => c.defaultOn).map((c) => c.name), [all])
  const fromUrl = readChipsParam(params.get(CHIPS_PARAM))
  const activeNames = useMemo(
    () => (fromUrl ?? all.filter((c) => data?.on[c.name] ?? c.defaultOn).map((c) => c.name)).filter((name) => all.some((c) => c.name === name)),
    [fromUrl, all, data],
  )
  const chips: QueueChip[] = all.map((c) => ({ ...c, on: activeNames.includes(c.name) }))
  const query = combineQueries(chips.filter((c) => c.on).map((c) => c.query))

  const setActive = useCallback(
    (next: string[]) => {
      setParams(
        (previous) => {
          const updated = new URLSearchParams(previous)
          const value = writeChipsParam(next, defaults)
          if (value === null) updated.delete(CHIPS_PARAM)
          else updated.set(CHIPS_PARAM, value)
          return updated
        },
        { replace: true },
      )
      const on: Record<string, boolean> = {}
      for (const chip of all) {
        const isOn = next.includes(chip.name)
        if (isOn !== chip.defaultOn) on[chip.name] = isOn
      }
      save.mutate({ on })
    },
    [all, defaults, save, setParams],
  )

  const toggle = useCallback(
    (name: string) => setActive(activeNames.includes(name) ? activeNames.filter((n) => n !== name) : [...activeNames, name]),
    [activeNames, setActive],
  )

  const saveFilter = useCallback(
    (name: string, filterQuery: string) => {
      const saved = (data?.saved ?? []).filter((f) => f.name !== name).map(toSaved)
      return save.mutateAsync({ saved: [...saved, { name, query: filterQuery, default: 'off' }] })
    },
    [data, save],
  )

  const removeFilter = useCallback(
    (name: string) => save.mutateAsync({ saved: (data?.saved ?? []).filter((f) => f.name !== name).map(toSaved) }),
    [data, save],
  )

  return { chips, query, toggle, saveFilter, removeFilter, qualifiers: data?.qualifiers ?? [], loading: filters.isLoading, saving: save.isPending, saveError: save.error }
}

function toSaved(filter: QueueFilterDto): SavedQueueFilter {
  return { name: filter.name, query: filter.query, default: filter.defaultOn ? 'on' : 'off' }
}
