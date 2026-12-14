import { apiGet, apiPost } from './client'

/** GitHub #160: the layer an effective policy value came from. GitHub #196: `tier` is the run's risk tier's policy block. */
export type PolicySourceLayer = 'default' | 'instance' | 'org' | 'team' | 'graph' | 'repo' | 'tier' | 'run'

export type PolicyJson = string | number | boolean | null | PolicyJson[] | { [key: string]: PolicyJson }

/**
 * GitHub #197: what a layer entry says about itself (a `policyPaths` entry's `name`, `reason` and `ref`, a link to a doc or
 * ticket). GitHub #196's risk tiers carry the same shape.
 */
export interface LayerLabel {
  name?: string | null
  reason?: string | null
  ref?: string | null
}

export interface PolicyValue {
  path: string
  value?: PolicyJson
  source: PolicySourceLayer | string
  detail?: string | null
  /** GitHub #197: the label of the layer that set this value, when it has one. */
  label?: LayerLabel | null
}

export interface PolicyLayerRef {
  layer: string
  key: string
  revision?: number | null
  applied: boolean
  detail?: string | null
  note?: string | null
  label?: LayerLabel | null
}

/** GitHub #196: one risk-tier path declaration the run considered, and the layer that declared it. */
export interface RiskTierDeclaration {
  match: string[]
  tier: string
  source: string
  detail: string
  label?: LayerLabel | null
  rank?: number | null
  /** GitHub #248: the alias the declaration named its tier by; `tier` is then the canonical name */
  alias?: string | null
}

/**
 * GitHub #196: the risk tier the change was put in, stamped at intake: its `label` (the tier's name, the reason and a ref, the #197
 * shape), the files that put the change in it, each tier a mixed change touched, and what the tier's policy block did.
 */
export interface RiskTier {
  tier: string
  rank: number
  label: LayerLabel
  /** paths | default | label | fact */
  decidedBy: string
  isDefault: boolean
  defaultTier: string
  files: string[]
  fileCount: number
  countedFiles: number
  mix: string[]
  change?: string | null
  /** GitHub #248: the aliases that named the tier (`cat-d` for `tooling`); absent when its name did */
  namedAs?: string[] | null
  declarations: RiskTierDeclaration[]
  guarded: boolean
  applied: boolean
  effect?: string | null
}

/** `GET /api/review-runs/{id}/policy`: the policy stamped on the run, each value with its source layer. */
export interface RunPolicy {
  runId: string
  stamped: boolean
  hash: string
  source: string
  policy: Record<string, PolicyJson>
  values: PolicyValue[]
  layers: PolicyLayerRef[]
  warnings: string[]
  /** GitHub #196: absent when no risk tier was declared */
  riskTier?: RiskTier | null
}

export interface PolicyPreviewRequest {
  repo: string
  team?: string
  workflowName?: string
  workflowRevisionId?: string
  baseSha?: string
  repoPolicyYaml?: string
  changedPaths?: string[]
  policyOverrides?: Record<string, PolicyJson>
}

export const reviewPolicyApi = {
  runPolicy: (runId: string) => apiGet<RunPolicy>(`/review-runs/${encodeURIComponent(runId)}/policy`),
  preview: (request: PolicyPreviewRequest) =>
    apiPost<Omit<RunPolicy, 'runId' | 'stamped'>>('/review-policy/preview', request),
}
