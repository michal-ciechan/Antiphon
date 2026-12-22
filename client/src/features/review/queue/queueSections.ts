import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { useCallback, useMemo } from 'react'
import { useSearchParams } from 'react-router'
import { apiGet, apiPut } from '../../../api/client'
import type { ReviewRunSummaryDto } from '../../../api/reviewEngine'
import { currentReviewApiMode } from '../reviewApi'

/**
 * GitHub #281: the runs list's and review queue's sections. The built-in ones (waiting for me, one per team, waiting for anyone, everything
 * else) are always there; `Review:Policy:QueueSections` and its org and team layers add sections or change a built-in one, and each person
 * adds their own. A section is a query in the review list query syntax: the server tags each run with the sections it matches
 * (`sections` on the run), and the list places the run in the first one, or in every one that repeats. Collapsed and hidden choices are
 * kept per person and in the URL.
 */
/** GitHub #285 added the other owner teams, the rest split by state (awaiting fixes, running, queued, failed, finished) and evals. */
export type BuiltInSection = 'me' | 'my-prs' | 'teams' | 'other-teams' | 'anyone' | 'fixes' | 'running' | 'queued' | 'failed' | 'evals' | 'rest' | 'finished'

export interface QueueSectionDto {
  /** a built-in's name (`me`, `teams`, `rest`, ...), `s:<name>` (configured) or `my:<name>` (the viewer's own), names lower-cased */
  key: string
  name: string
  query?: string | null
  builtIn?: BuiltInSection | null
  order: number
  /** the configured default; the viewer's choice is in the state */
  collapsed: boolean
  hidden: boolean
  repeat: boolean
  /** `built-in`, `instance`, `org:<org>`, `team:<org/team>` or `mine` */
  source: string
}

export interface QueueSectionState {
  collapsed?: boolean | null
  hidden?: boolean | null
  /** GitHub #344: what the section does with the PRs the viewer ignores; absent is `hide` */
  ignored?: IgnoredMode | null
}

/** GitHub #344: a section hides the viewer's ignored PRs (the default), shows them dimmed and marked, or lists only them. */
export type IgnoredMode = 'hide' | 'show' | 'only'

/**
 * GitHub #344: the runs a section shows in `mode`, and how many of its runs the viewer ignores. A query that names `ignored:` already says
 * which ignored PRs to list, so with one the default is `show`.
 */
export function splitIgnored<T>(items: T[], runOf: (item: T) => ReviewRunSummaryDto, mode: IgnoredMode): { shown: T[]; ignored: number } {
  const ignored = items.filter((item) => !!runOf(item).ignoredByMe).length
  const shown =
    mode === 'show' ? items : mode === 'only' ? items.filter((item) => !!runOf(item).ignoredByMe) : items.filter((item) => !runOf(item).ignoredByMe)
  return { shown, ignored }
}

/** GitHub #344: the query names the `ignored:` qualifier (so it, not the sections, decides which ignored PRs show). */
export function queryNamesIgnored(query: string | null | undefined): boolean {
  return /(^|[\s(-])ignored:/i.test(query ?? '')
}

export interface QueueSectionsDto {
  sections: QueueSectionDto[]
  state: Record<string, QueueSectionState>
}

export interface OwnQueueSection {
  name: string
  query: string
  order?: number | null
  collapsed?: boolean | null
  hidden?: boolean | null
  repeat?: boolean
}

export interface QueueSectionsUpdate {
  personal?: OwnQueueSection[]
  state?: Record<string, QueueSectionState>
}

export const QUEUE_SECTIONS_KEY = ['reviewQueueSections'] as const
export const COLLAPSED_PARAM = 'collapsed'
export const HIDDEN_PARAM = 'hidden'
const NONE = 'none'
const MINE = 'mine'

/** The built-in sections as the server lists them with no configuration. */
export const BUILT_IN_SECTIONS: QueueSectionDto[] = [
  { key: 'me', name: 'Mine: waiting for me', builtIn: 'me', order: 10, collapsed: false, hidden: false, repeat: false, source: 'built-in' },
  { key: 'my-prs', name: 'Mine: waiting for approval', builtIn: 'my-prs', order: 20, collapsed: false, hidden: false, repeat: false, source: 'built-in' },
  { key: 'teams', name: 'Waiting for my teams', builtIn: 'teams', order: 30, collapsed: false, hidden: false, repeat: false, source: 'built-in' },
  { key: 'other-teams', name: 'Waiting for other teams', builtIn: 'other-teams', order: 35, collapsed: true, hidden: false, repeat: false, source: 'built-in' },
  { key: 'anyone', name: 'Unauthored or unowned', builtIn: 'anyone', order: 40, collapsed: false, hidden: false, repeat: false, source: 'built-in' },
  { key: 'fixes', name: 'Awaiting fixes', builtIn: 'fixes', order: 70, collapsed: true, hidden: false, repeat: false, source: 'built-in' },
  { key: 'running', name: 'Running', builtIn: 'running', order: 72, collapsed: true, hidden: false, repeat: false, source: 'built-in' },
  { key: 'queued', name: 'Queued', builtIn: 'queued', order: 74, collapsed: true, hidden: false, repeat: false, source: 'built-in' },
  { key: 'failed', name: 'Failed', builtIn: 'failed', order: 76, collapsed: false, hidden: false, repeat: false, source: 'built-in' },
  { key: 'evals', name: 'Evals and dry runs', builtIn: 'evals', order: 90, collapsed: true, hidden: false, repeat: false, source: 'built-in' },
  { key: 'rest', name: 'Everything else', builtIn: 'rest', order: 100, collapsed: true, hidden: false, repeat: false, source: 'built-in' },
  { key: 'finished', name: 'Finished', builtIn: 'finished', order: 110, collapsed: true, hidden: false, repeat: false, source: 'built-in' },
]

const ownSection = (s: OwnQueueSection): QueueSectionDto => ({
  key: `my:${s.name.trim().toLowerCase()}`,
  name: s.name.trim(),
  query: s.query.trim(),
  builtIn: null,
  order: s.order ?? 60,
  collapsed: s.collapsed ?? false,
  hidden: s.hidden ?? false,
  repeat: !!s.repeat,
  source: MINE,
})

const ordered = (sections: QueueSectionDto[]) =>
  sections
    .map((section, index) => ({ section, index }))
    .sort((a, b) => a.section.order - b.section.order || a.index - b.index)
    .map((s) => s.section)

/** The fake API has no configured sections: the built-in ones, plus the viewer's own (kept for the session). */
let fakeOwn: OwnQueueSection[] = []
let fakeState: Record<string, QueueSectionState> = {}
const fakeSections = (): QueueSectionsDto => ({ sections: ordered([...BUILT_IN_SECTIONS, ...fakeOwn.map(ownSection)]), state: fakeState })

export const queueSectionsApi = {
  get: (): Promise<QueueSectionsDto> =>
    currentReviewApiMode() === 'http' ? apiGet<QueueSectionsDto>('/review-queue-sections') : Promise.resolve(fakeSections()),
  put: (update: QueueSectionsUpdate): Promise<QueueSectionsDto> => {
    if (currentReviewApiMode() === 'http') return apiPut<QueueSectionsDto>('/review-queue-sections', update)
    fakeOwn = update.personal ?? fakeOwn
    fakeState = update.state ?? fakeState
    return Promise.resolve(fakeSections())
  },
}

export function useQueueSections() {
  return useQuery({ queryKey: QUEUE_SECTIONS_KEY, queryFn: queueSectionsApi.get, staleTime: 60_000 })
}

export function useSaveQueueSections() {
  const client = useQueryClient()
  return useMutation({
    mutationFn: queueSectionsApi.put,
    onSuccess: (data) => client.setQueryData(QUEUE_SECTIONS_KEY, data),
  })
}

/** The section keys in a `collapsed` or `hidden` URL value; null when the URL does not say. */
export function readKeysParam(raw: string | null): string[] | null {
  if (raw === null) return null
  if (raw === NONE || raw === '') return []
  return raw
    .split(',')
    .map((key) => key.trim().toLowerCase())
    .filter((key) => key.length > 0)
}

/** The URL value for these keys, or null when they are the configured defaults. */
export function writeKeysParam(keys: string[], defaults: string[]): string | null {
  const same = keys.length === defaults.length && keys.every((key) => defaults.includes(key))
  if (same) return null
  return keys.length === 0 ? NONE : keys.join(',')
}

/**
 * The fake API cannot read the query syntax: there a section takes the runs whose PR number, title, branch, repo or author contains every
 * free word of its query (qualifiers are ignored; a query with no free word takes nothing).
 */
function fakeMatches(run: ReviewRunSummaryDto, query: string): boolean {
  const words = query
    .replace(/[()]/g, ' ')
    .split(/\s+/)
    .map((t) => t.replace(/"/g, '').toLowerCase())
    .filter((t) => t.length > 0 && t !== 'or' && !t.startsWith('-') && !t.includes(':'))
  if (words.length === 0) return false
  const s = run.subject
  const text = `#${s.prNumber ?? ''} ${s.title} ${s.headRef} ${s.repo} ${s.authorLogin}`.toLowerCase()
  return words.every((w) => text.includes(w))
}

/** The keys of the configured and own sections the run matches: the server's tags, or the fake API's free-text stand-in. */
export function sectionKeysOf(run: ReviewRunSummaryDto, custom: QueueSectionDto[]): string[] {
  if (currentReviewApiMode() === 'http') return run.sections ?? []
  return custom.filter((section) => fakeMatches(run, section.query ?? '')).map((section) => section.key)
}

export interface SectionPlacement<T> {
  /** each configured or own section's items, by key */
  sections: Map<string, T[]>
  /** the items no section took, for the built-in sections */
  rest: T[]
}

/**
 * Places items in the configured and own sections, in order: an item goes to the first section it matches and stops there, unless that
 * section repeats. A hidden section keeps its items (hiding it hides them). The server's `groupBy=sections` places runs the same way.
 */
export function placeInSections<T>(items: T[], runOf: (item: T) => ReviewRunSummaryDto, custom: QueueSectionDto[]): SectionPlacement<T> {
  const sections = new Map(custom.map((section) => [section.key, [] as T[]]))
  const rest: T[] = []
  for (const item of items) {
    const keys = sectionKeysOf(runOf(item), custom)
    let taken = false
    for (const section of custom) {
      if (!keys.includes(section.key)) continue
      sections.get(section.key)?.push(item)
      if (!section.repeat) {
        taken = true
        break
      }
    }
    if (!taken) rest.push(item)
  }
  return { sections, rest }
}

/** A team's own section (`team:<org/team>`) falls back to the built-in `teams` section's default and choice. */
// A team section's choices fall back to its built-in's: `team:<team>` to `teams`, `other-team:<team>` to `other-teams` (GitHub #285).
const fallbackOf = (key: string) => (key.startsWith('team:') ? 'teams' : key.startsWith('other-team:') ? 'other-teams' : null)

/**
 * The viewer's sections in order, with what is collapsed and hidden: the URL's `collapsed` and `hidden` win; a bare URL takes the
 * viewer's remembered choices over each section's configured default. A change writes the URL (only while it differs from the defaults)
 * and is remembered for the viewer. `keys` are the sections on screen (team sections included), which the URL value lists.
 */
export function useSectionView() {
  const query = useQueueSections()
  const save = useSaveQueueSections()
  const [params, setParams] = useSearchParams()
  const data = query.data
  const sections = useMemo(() => data?.sections ?? BUILT_IN_SECTIONS, [data])
  const custom = useMemo(() => sections.filter((s) => !s.builtIn), [sections])
  const own = useMemo(() => sections.filter((s) => s.source === MINE), [sections])
  const state = useMemo(() => data?.state ?? {}, [data])
  const urlCollapsed = readKeysParam(params.get(COLLAPSED_PARAM))
  const urlHidden = readKeysParam(params.get(HIDDEN_PARAM))

  const configured = useCallback(
    (key: string, field: 'collapsed' | 'hidden') => {
      const section = sections.find((s) => s.key === key) ?? sections.find((s) => s.key === fallbackOf(key))
      return section?.[field] ?? false
    },
    [sections],
  )
  const remembered = useCallback(
    (key: string, field: 'collapsed' | 'hidden') => {
      const fallback = fallbackOf(key)
      return state[key]?.[field] ?? (fallback ? state[fallback]?.[field] : null) ?? configured(key, field)
    },
    [state, configured],
  )
  const isCollapsed = useCallback(
    (key: string) => (urlCollapsed ? urlCollapsed.includes(key) : remembered(key, 'collapsed')),
    [urlCollapsed, remembered],
  )
  const isHidden = useCallback((key: string) => (urlHidden ? urlHidden.includes(key) : remembered(key, 'hidden')), [urlHidden, remembered])

  const set = useCallback(
    (field: 'collapsed' | 'hidden', key: string, value: boolean, keys: string[]) => {
      const current = field === 'collapsed' ? isCollapsed : isHidden
      const all = keys.includes(key) ? keys : [...keys, key]
      const next = all.filter((k) => (k === key ? value : current(k)))
      const defaults = all.filter((k) => configured(k, field))
      const param = field === 'collapsed' ? COLLAPSED_PARAM : HIDDEN_PARAM
      setParams(
        (previous) => {
          const updated = new URLSearchParams(previous)
          const written = writeKeysParam(next, defaults)
          if (written === null) updated.delete(param)
          else updated.set(param, written)
          return updated
        },
        { replace: true },
      )
      const nextState: Record<string, QueueSectionState> = {}
      for (const [k, v] of Object.entries(state)) nextState[k] = { ...v }
      const entry = { ...(nextState[key] ?? {}), [field]: value === configured(key, field) ? null : value }
      if (entry.collapsed == null && entry.hidden == null && entry.ignored == null) delete nextState[key]
      else nextState[key] = entry
      save.mutate({ state: nextState })
    },
    [isCollapsed, isHidden, configured, setParams, state, save],
  )

  const setCollapsed = useCallback((key: string, value: boolean, keys: string[]) => set('collapsed', key, value, keys), [set])
  const setHidden = useCallback((key: string, value: boolean, keys: string[]) => set('hidden', key, value, keys), [set])

  // GitHub #344: the ignored mode is remembered per person and section (a team section falls back to its built-in's), not put in the URL:
  // a query with `ignored:me` or `-ignored:me` carries it there.
  const urlQuery = params.get('q')
  const ignoredMode = useCallback(
    (key: string): IgnoredMode => {
      const fallback = fallbackOf(key)
      const remembered = state[key]?.ignored ?? (fallback ? state[fallback]?.ignored : null)
      return remembered ?? (queryNamesIgnored(urlQuery) ? 'show' : 'hide')
    },
    [state, urlQuery],
  )
  const setIgnoredMode = useCallback(
    (key: string, mode: IgnoredMode) => {
      const nextState: Record<string, QueueSectionState> = {}
      for (const [k, v] of Object.entries(state)) nextState[k] = { ...v }
      const entry = { ...(nextState[key] ?? {}), ignored: mode === 'hide' ? null : mode }
      if (entry.collapsed == null && entry.hidden == null && entry.ignored == null) delete nextState[key]
      else nextState[key] = entry
      save.mutate({ state: nextState })
    },
    [state, save],
  )

  const toOwn = (s: QueueSectionDto): OwnQueueSection => ({
    name: s.name,
    query: s.query ?? '',
    order: s.order,
    collapsed: s.collapsed,
    hidden: s.hidden,
    repeat: s.repeat,
  })
  const addSection = useCallback(
    (section: OwnQueueSection) =>
      save.mutateAsync({ personal: [...own.filter((s) => s.name.toLowerCase() !== section.name.trim().toLowerCase()).map(toOwn), section] }),
    [own, save],
  )
  const removeSection = useCallback((key: string) => save.mutateAsync({ personal: own.filter((s) => s.key !== key).map(toOwn) }), [own, save])

  return {
    sections,
    custom,
    isCollapsed,
    isHidden,
    setCollapsed,
    setHidden,
    ignoredMode,
    setIgnoredMode,
    addSection,
    removeSection,
    loading: query.isLoading,
    saving: save.isPending,
    saveError: save.error,
  }
}

export type SectionView = ReturnType<typeof useSectionView>

/** Suggestion `runs-saved-filters`: the URL parameter with the keys of the custom sections in use as filters. */
export const SAVED_PARAM = 'saved'

export const savedKeysOf = (params: URLSearchParams) => readKeysParam(params.get(SAVED_PARAM)) ?? []
