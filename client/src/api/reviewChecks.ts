import { apiGet } from './client'
import type { EffectiveField, EffectiveLayer, EffectiveModelRow } from './reviewConfig'

/** GitHub #202: one section of a check file (`# @model: Prompt`, `# @humans: Why`). */
export interface CheckSection {
  audience: string
  name: string
  body: string
}

export interface CheckFinding {
  runId: string
  key: string
  title: string
  severity: string
  status: string
}

/** GitHub #202: a recent run where the check was weighed by the select step or raised findings. */
export interface CheckRecentRun {
  runId: string
  /** GitHub #286: the pull request on the code host */
  url?: string | null
  repo: string
  prNumber?: number | null
  title: string
  status: string
  at?: string | null
  /** null: the select step did not weigh it there (only its findings are known) */
  selected?: boolean | null
  reason?: string | null
  findings: number
  dismissed: number
  /** null: no shadow property, or the check was not a shadow check on the latest selection */
  shadowSelected?: boolean | null
}

export interface CheckStats {
  windowDays: number
  runsSelected: number
  runsWithFindings: number
  findingRate?: number | null
  findings: number
  dismissed: number
  disputed: number
  dismissalRate?: number | null
  /** Null when the loaded runs have no shadow record. */
  shadowRuns?: number | null
  shadowCandidateRuns?: number | null
  candidateRate?: number | null
  shadowSelectedRuns?: number | null
  shadowSelectedRate?: number | null
  shadowPass?: number | null
  shadowFinding?: number | null
  shadowUnverified?: number | null
  shadowNotApplicable?: number | null
  /**
   * GitHub #366: eval case runs and dry runs in the window where the check was a candidate or raised findings. The other figures
   * and the recent runs count live runs only.
   */
  evalRuns?: number
  /** GitHub #335: people's reactions on the check's findings in the window. */
  reactionsPositive?: number
  reactionsNegative?: number
  /** GitHub #335: positive over positive and negative; null without any. */
  reactionPrecision?: number | null
}

/** GitHub #202: the check on one run: why it was selected and its result. */
export interface CheckRunContext {
  runId: string
  iteration?: number | null
  /** null: the check was not a candidate on this run */
  selected?: boolean | null
  trigger?: string | null
  probability?: number | null
  reason?: string | null
  /** pass | finding | n/a | unverified | not selected; null when no reviewer reported it */
  result?: string | null
  resultDetail?: string | null
  findings: CheckFinding[]
}

/** `GET /api/review-checks/{id}?runId=`. */
export interface CheckDetail {
  id: string
  title: string
  category: string
  severity: string
  status: string
  requiresHuman: boolean
  flags: string[]
  triggers: { globs: string[]; languages: string[]; tags: string[]; symbols: string[] }
  relatedFiles: string[]
  model?: string | null
  route?: EffectiveModelRow | null
  purpose: string
  layer: string
  layerKind: string
  action: string
  source: string
  file?: string | null
  link?: string | null
  commit?: string | null
  commitLink?: string | null
  promptHash: string
  derivedFrom?: string | null
  replaced?: string | null
  patchedBy: string[]
  fields: EffectiveField[]
  lock?: string | null
  guard?: string | null
  layers: EffectiveLayer[]
  sections: CheckSection[]
  text: string
  /** run | instance */
  from: string
  configRunId?: string | null
  /** GitHub #366: live | eval | dry-run, the kind of configRunId; null for the instance catalogue. */
  configRunKind?: string | null
  run?: CheckRunContext | null
  recentRuns: CheckRecentRun[]
  stats: CheckStats
  problems: string[]
}

export const reviewCheckKeys = {
  detail: (id: string, runId?: string | null) => ['reviewCheck', id, runId ?? null] as const,
}

export const reviewChecksApi = {
  get: (id: string, runId?: string | null) =>
    apiGet<CheckDetail>(`/review-checks/${encodeURIComponent(id)}${runId ? `?runId=${encodeURIComponent(runId)}` : ''}`),
}
