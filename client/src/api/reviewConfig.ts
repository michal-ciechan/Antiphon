import { apiGet, apiPost } from './client'
import type { PolicyJson, PolicyLayerRef, PolicyValue } from './reviewPolicy'

/** GitHub #178: the kinds of layer a value can come from, lowest first. */
export type ConfigLayerKind = 'system' | 'instance' | 'org' | 'team' | 'facet' | 'repo' | 'run'

export interface EffectiveLayer {
  label: string
  kind: ConfigLayerKind | string
  name?: string | null
  repo?: string | null
  path?: string | null
  sha?: string | null
  ref?: string | null
  pinned?: boolean | null
  hash?: string | null
  files?: number | null
  selected?: string | null
  candidate?: boolean | null
  /** the commit on the code host */
  link?: string | null
}

export interface EffectiveField {
  field: string
  value: string
  setBy: string
}

export interface EffectiveCheck {
  id: string
  title: string
  category: string
  severity: string
  status: string
  requiresHuman: boolean
  model?: string | null
  /** the layer whose definition the run reads */
  layer: string
  /** default | added | replaced | patched | disabled */
  action: string
  source: string
  replaced?: string | null
  file?: string | null
  link?: string | null
  promptHash: string
  derivedFrom?: string | null
  patchedBy: string[]
  fields: EffectiveField[]
  lock?: string | null
  /** GitHub #179: the guard that locks this check for the layers below it */
  guard?: string | null
}

export interface PromptSegment {
  text: string
  layer: string
  anchor?: string | null
  patchedBy: string[]
  /** the layer whose text the run reads here: the last patcher, else the writer */
  setBy: string
}

export interface PromptPatchRecord {
  target: string
  layer: string
  file: string
  op: string
  anchor?: string | null
  outcome: string
  problem?: string | null
  /** GitHub #179: for a refused operation, the guard and the layer that set it */
  guard?: string | null
  guardLayer?: string | null
}

export interface EffectivePrompt {
  target: string
  title: string
  text: string
  segments: PromptSegment[]
  layers: string[]
  patches: PromptPatchRecord[]
  conflict: boolean
  lock?: string | null
  hash: string
}

export interface EffectiveNode {
  id: string
  kind: string
  run?: string | null
  description?: string | null
  /** default | added | inserted | replaced | overridden | set | skipped | removed */
  change: string
  layer: string
  section?: string | null
  lock?: string | null
  /** GitHub #179: the guard that locks this node */
  guard?: string | null
}

export interface EffectiveWorkflow {
  name: string
  hash: string
  revisionId?: string | null
  nodes: EffectiveNode[]
  edges: string[]
  notes: string[]
}

export interface EffectiveModelRow {
  checkId: string
  category: string
  kind: string
  name: string
  rule: string
  ruleKey?: string | null
  setBy: string
  fallback?: string | null
  group?: string | null
  /** GitHub #179: why a guard's minimum tier raised this route */
  guard?: string | null
}

export interface EffectiveModels {
  checks: EffectiveModelRow[]
  rules: { section: string; key: string; route: string; setBy: string }[]
  groups: { key: string; tier: string; route: string; checkIds: string[] }[]
  problems: string[]
}

export interface EffectivePolicy {
  hash: string
  source: string
  stamped: boolean
  policy: Record<string, PolicyJson>
  values: PolicyValue[]
  layers: PolicyLayerRef[]
  warnings: string[]
}

export interface LayerItemState {
  layer: string
  file: string
  kind: string
  state: string
  target?: string | null
  action?: string | null
  reMerge?: string | null
  parts?: { name: string; state: string; locked?: string | null; now?: string | null }[]
}

/** GitHub #179: one guard in force and the layer that set it. */
export interface GuardRule {
  kind: string
  rule: string
  target: string
  layer: string
  layerIndex: number
  tier?: string | null
  scope?: string | null
  bounds?: string | null
  description: string
}

/** GitHub #179: a change a guard refused (or a model route it raised, or a PR change it would refuse), with the guard and both layers. */
export interface GuardDecision {
  kind: string
  guard: string
  guardLayer: string
  layer: string
  target: string
  change: string
  /** refused | raised | flagged */
  outcome: string
  message?: string | null
}

export interface FacetChoice {
  name: string
  reason: string
  selected?: boolean
}

/** `GET /api/review-runs/{id}/config` and `POST /api/review-config/preview`. */
export interface EffectiveConfig {
  mode: 'run' | 'preview'
  runId?: string | null
  host: string
  repo: string
  baseSha?: string | null
  changedPaths: string[]
  team?: string | null
  teamReason?: string | null
  facets: FacetChoice[]
  skippedFacets: FacetChoice[]
  layers: EffectiveLayer[]
  hashes: { configHash: string; kinds: Record<string, string> }
  recordedConfigHash?: string | null
  recordedKinds?: Record<string, string> | null
  workflowHash?: string | null
  policyHash?: string | null
  checks: EffectiveCheck[]
  checkSources: string
  prompts: EffectivePrompt[]
  workflow: EffectiveWorkflow
  models: EffectiveModels
  policy: EffectivePolicy
  items: LayerItemState[]
  drift: string[]
  problems: string[]
  /** GitHub #179: the guards in force and what they refused or raised */
  guards?: { rules: GuardRule[]; decisions: GuardDecision[] } | null
}

export interface ConfigPreviewRequest {
  repo: string
  host?: string
  baseSha?: string
  changedPaths?: string[]
  team?: string
  facets?: string[]
  excludeFacets?: string[]
  bundles?: { layer: string; name?: string; repo?: string; path?: string; ref?: string; sha?: string }[]
  workflowRevisionId?: string
  policyOverrides?: Record<string, PolicyJson>
  /** read the pull request's base SHA and changed files from the code host where none are given */
  prNumber?: number
}

export interface ConfigDiffSide {
  runId?: string
  preview?: ConfigPreviewRequest
}

export interface ConfigChange {
  kind: string
  key: string
  /** added | removed | changed */
  change: string
  left?: string | null
  right?: string | null
  leftSetBy?: string | null
  rightSetBy?: string | null
}

export interface ConfigDiff {
  left: string
  right: string
  same: boolean
  kinds: { kind: string; left?: string | null; right?: string | null; changed: boolean }[]
  changes: ConfigChange[]
}

export const reviewConfigApi = {
  runConfig: (runId: string) => apiGet<EffectiveConfig>(`/review-runs/${encodeURIComponent(runId)}/config`),
  preview: (request: ConfigPreviewRequest) => apiPost<EffectiveConfig>('/review-config/preview', request),
  diff: (left: ConfigDiffSide, right: ConfigDiffSide) => apiPost<ConfigDiff>('/review-config/diff', { left, right }),
}

/** The kind of layer a label names (as the server's ReviewEffectiveConfig.KindOf). */
export function layerKind(label: string | null | undefined): ConfigLayerKind {
  const text = (label ?? '').trim()
  if (!text || ['built-in', 'seed', 'default', 'system'].includes(text)) return 'system'
  for (const kind of ['org', 'team', 'facet', 'repo'] as const) {
    if (text === kind || text.startsWith(`${kind} `) || text.startsWith(`${kind}@`)) return kind
  }
  return text === 'run' || text === 'overrides' || text.startsWith('run ') ? 'run' : 'instance'
}

/** One colour per layer kind, shared by every config view (and the prompt text colouring). */
export const LAYER_COLORS: Record<ConfigLayerKind, string> = {
  system: 'gray',
  instance: 'blue',
  org: 'grape',
  team: 'violet',
  facet: 'cyan',
  repo: 'teal',
  run: 'orange',
}
