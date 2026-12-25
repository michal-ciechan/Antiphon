import { apiDelete, apiGet, apiPut } from './client'

/** GitHub #274: a map item's kind: a file, a folder (a file's folder or a searched directory), or a grep or glob pattern. */
export type ContextMapKind = 'file' | 'folder' | 'pattern'
export type ContextMapPinAction = 'pin' | 'exclude'

export interface ContextMapEvidence {
  runId: string
  repo: string
  prNumber: number | null
  at: string
}

/** One item of a repository's context-miss map (`GET /api/review-context/map`). */
export interface ContextMapItem {
  kind: ContextMapKind
  key: string
  /** Distinct pull requests, each weighted 0.5^(age / half-life) by its latest lookup. */
  score: number
  pullRequests: number
  runs: number
  calls: number
  outsidePackRuns: number
  heldRuns: number
  heldShare: number
  heldAndUsed: boolean
  repoWide: boolean
  groups: string[]
  firstSeen: string | null
  lastSeen: string | null
  pin: ContextMapPinAction | null
  evidence: ContextMapEvidence[]
  /** GitHub #275: prefetches of the file (run iteration and group), and of them those used; the rest lower its score. */
  prefetched?: number
  prefetchUsed?: number
}

export interface ContextMap {
  repo: string
  repos: string[]
  halfLifeDays: number
  minPullRequests: number
  since: string
  truncated: boolean
  items: ContextMapItem[]
}

const query = (values: Record<string, string | undefined>) => {
  const params = new URLSearchParams()
  for (const [k, v] of Object.entries(values)) if (v) params.set(k, v)
  return params.toString()
}

export const reviewContextMapApi = {
  map: (repo: string, kind?: ContextMapKind, limit?: number) =>
    apiGet<ContextMap>(`/review-context/map?${query({ repo, kind, limit: limit?.toString() })}`),
  pin: (repo: string, kind: ContextMapKind, key: string, action: ContextMapPinAction) =>
    apiPut(`/review-context/map/pins`, { repo, kind, key, action }),
  unpin: (repo: string, kind: ContextMapKind, key: string) => apiDelete(`/review-context/map/pins?${query({ repo, kind, key })}`),
}
