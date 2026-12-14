import { useEffect, useId } from 'react'
import { create } from 'zustand'

/**
 * GitHub #113: the BYOA (bring your own agent) page context provider API.
 *
 * Every page contributes what it shows in one schema (`useByoaPageContext`), and any panel on it can add what is
 * selected (`useByoaSelection`): a finding, a workflow node and its execution, a gate, a card. The header's BYOA drawer
 * merges them (`mergeByoaContext`) into a {@link ByoaPageContext}, which it shows as a prompt and copies as text or as
 * JSON. A page that adds a contribution later only has to call the hook; nothing else changes.
 *
 * The store holds plain JSON-safe data (no functions, no React nodes): the JSON copy is the same structure.
 */

export const BYOA_CONTEXT_SCHEMA = 'antiphon.byoa.page-context/v1'

/** Which guide (served at `/byoa/{guide}.md`) covers a page. */
export type ByoaGuideArea = 'reviews' | 'cards-and-agents' | 'experiments' | 'schedules'

export type ByoaArea = 'reviews' | 'review-queue' | 'boards' | 'cards' | 'agents' | 'experiments' | 'schedules' | 'other'

export type ByoaScalar = string | number | boolean | null
export type ByoaFieldValue = ByoaScalar | ByoaScalar[]

/** A deep link. `href` is a path on this site (`/reviews/123?tab=workflow`) or an absolute URL. */
export interface ByoaLink {
  label: string
  href: string
}

/** An API route the agent can call to fetch more. `path` starts with `/api/`. */
export interface ByoaApiRoute {
  method: 'GET' | 'POST' | 'PUT' | 'PATCH' | 'DELETE'
  path: string
  description: string
  /** the BYOA scope a key needs for it */
  scope?: string
}

/** One thing on the page: a selected item, or a visible row. */
export interface ByoaItem {
  /** finding, workflow-node, execution, gate, run, queue-item, card, board, agent, ... */
  kind: string
  id: string
  label: string
  fields: Record<string, ByoaFieldValue>
  /** long text (a finding body, an execution summary, a card description); left out unless "bodies" is on */
  body?: string | null
  /** a unified diff hunk; left out unless "diffs" is on */
  diff?: string | null
  link?: string | null
}

/** What a page contributes. Everything but `area`, `title` and `route` is optional. */
export interface ByoaPageContribution {
  area: ByoaArea
  title: string
  /** the route pattern, e.g. `/reviews/:runId` */
  route: string
  guide?: ByoaGuideArea
  tab?: string | null
  filters?: Record<string, ByoaFieldValue>
  sort?: { by: string; direction?: 'asc' | 'desc' } | null
  timeRange?: { from?: string | null; to?: string | null; label?: string | null } | null
  /** stable ids for everything on the page: `runId`, `boardId`, `cardId`, ... */
  ids?: Record<string, string>
  /** the visible state that matters: status, stage, round, the open gate, counts, ... */
  visible?: Record<string, ByoaFieldValue>
  /** error banners the page is showing */
  errors?: string[]
  /** the page's own selection (a selected row); panels add theirs with useByoaSelection */
  selection?: ByoaItem[]
  /** visible rows; dropped when "selected items only" is on */
  items?: ByoaItem[]
  links?: ByoaLink[]
  apiRoutes?: ByoaApiRoute[]
  /** what this page leaves out of its context, said plainly */
  omitted?: string[]
}

/** What a panel adds: its selection, with links and routes for it. */
export interface ByoaSelectionContribution {
  items: ByoaItem[]
  links?: ByoaLink[]
  apiRoutes?: ByoaApiRoute[]
}

/** The merged context, as shown in the drawer and copied as JSON. */
export interface ByoaPageContext {
  schema: typeof BYOA_CONTEXT_SCHEMA
  page: {
    area: ByoaArea
    title: string
    route: string
    /** pathname + search */
    path: string
    url: string
  }
  guide: ByoaGuideArea | null
  tab: string | null
  filters: Record<string, ByoaFieldValue>
  /**
   * GitHub #265: every view-state parameter the address carries (tab, selection, toggles, filters; `#` for a hash such as a deck
   * slide), so the prompt lists exactly the state a copied link reproduces.
   */
  urlState: Record<string, string>
  sort: { by: string; direction?: 'asc' | 'desc' } | null
  timeRange: { from?: string | null; to?: string | null; label?: string | null } | null
  ids: Record<string, string>
  visible: Record<string, ByoaFieldValue>
  errors: string[]
  selection: ByoaItem[]
  items: ByoaItem[]
  links: ByoaLink[]
  apiRoutes: ByoaApiRoute[]
  omitted: string[]
}

interface ByoaContextState {
  page: { key: string; contribution: ByoaPageContribution } | null
  selections: Record<string, ByoaSelectionContribution>
  setPage: (key: string, contribution: ByoaPageContribution) => void
  clearPage: (key: string) => void
  setSelection: (key: string, contribution: ByoaSelectionContribution) => void
  clearSelection: (key: string) => void
}

export const useByoaContextStore = create<ByoaContextState>((set) => ({
  page: null,
  selections: {},
  setPage: (key, contribution) => set({ page: { key, contribution } }),
  clearPage: (key) => set((s) => (s.page?.key === key ? { page: null } : s)),
  setSelection: (key, contribution) => set((s) => ({ selections: { ...s.selections, [key]: contribution } })),
  clearSelection: (key) =>
    set((s) => {
      if (!(key in s.selections)) return s
      const selections = { ...s.selections }
      delete selections[key]
      return { selections }
    }),
}))

/** Whether the BYOA drawer is open (header button and the Alt+Shift+B shortcut). */
interface ByoaUiState {
  opened: boolean
  open: () => void
  close: () => void
  toggle: () => void
}

export const useByoaUiStore = create<ByoaUiState>((set) => ({
  opened: false,
  open: () => set({ opened: true }),
  close: () => set({ opened: false }),
  toggle: () => set((s) => ({ opened: !s.opened })),
}))

/**
 * Contributes this page's context while the component is mounted. Pass null while the page has nothing to say yet
 * (still loading). Compared by value, so a new object with the same content does not churn the store.
 */
export function useByoaPageContext(contribution: ByoaPageContribution | null): void {
  const key = useId()
  const json = contribution ? JSON.stringify(contribution) : null
  const setPage = useByoaContextStore((s) => s.setPage)
  const clearPage = useByoaContextStore((s) => s.clearPage)
  useEffect(() => {
    if (json) setPage(key, JSON.parse(json) as ByoaPageContribution)
    else clearPage(key)
  }, [key, json, setPage, clearPage])
  useEffect(() => () => clearPage(key), [key, clearPage])
}

/** Adds what a panel has selected while it is mounted; null or no items removes it. */
export function useByoaSelection(contribution: ByoaSelectionContribution | null): void {
  const key = useId()
  const json = contribution && contribution.items.length > 0 ? JSON.stringify(contribution) : null
  const setSelection = useByoaContextStore((s) => s.setSelection)
  const clearSelection = useByoaContextStore((s) => s.clearSelection)
  useEffect(() => {
    if (json) setSelection(key, JSON.parse(json) as ByoaSelectionContribution)
    else clearSelection(key)
  }, [key, json, setSelection, clearSelection])
  useEffect(() => () => clearSelection(key), [key, clearSelection])
}

const FALLBACK_PAGE: ByoaPageContribution = {
  area: 'other',
  title: 'Antiphon',
  route: '(this page has not described itself yet)',
  omitted: ['This page contributes no BYOA context yet: only its address is included.'],
}

function dedupeBy<T>(values: T[], key: (value: T) => string): T[] {
  const seen = new Set<string>()
  return values.filter((value) => {
    const k = key(value)
    if (seen.has(k)) return false
    seen.add(k)
    return true
  })
}

/**
 * The page's contribution and every panel's selection, merged into one context. `location` is the page address
 * (pathname + search) and `origin` the site the person is using, for the absolute URL.
 */
export function mergeByoaContext(
  page: ByoaPageContribution | null,
  selections: ByoaSelectionContribution[],
  location: { pathname: string; search: string; hash?: string },
  origin: string,
): ByoaPageContext {
  const p = page ?? FALLBACK_PAGE
  const path = `${location.pathname}${location.search}${location.hash ?? ''}`
  const urlState = Object.fromEntries(new URLSearchParams(location.search))
  if (location.hash && location.hash !== '#') urlState['#'] = location.hash.slice(1)
  const selection = dedupeBy([...(p.selection ?? []), ...selections.flatMap((s) => s.items)], (i) => `${i.kind}:${i.id}`)
  return {
    schema: BYOA_CONTEXT_SCHEMA,
    page: { area: p.area, title: p.title, route: p.route, path, url: `${origin.replace(/\/$/, '')}${path}` },
    guide: p.guide ?? null,
    tab: p.tab ?? null,
    filters: p.filters ?? {},
    urlState,
    sort: p.sort ?? null,
    timeRange: p.timeRange ?? null,
    ids: p.ids ?? {},
    visible: p.visible ?? {},
    errors: p.errors ?? [],
    selection,
    items: p.items ?? [],
    links: dedupeBy([...(p.links ?? []), ...selections.flatMap((s) => s.links ?? [])], (l) => l.href),
    apiRoutes: dedupeBy([...(p.apiRoutes ?? []), ...selections.flatMap((s) => s.apiRoutes ?? [])], (r) => `${r.method} ${r.path}`),
    omitted: p.omitted ?? [],
  }
}
