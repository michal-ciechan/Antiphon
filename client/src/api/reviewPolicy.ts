import { apiDelete, apiGet, apiPost, apiPut } from './client'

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

/** GitHub #160: a stored layer's scope. An org key is the owner, a team key is `org/team`, a graph key is a workflow name or revision id. */
export type PolicyLayerScope = 'org' | 'team' | 'graph'

/**
 * GitHub #160 follow-up: with `Review:Layers:PolicyEdits` `pull-request`, the bundle file an org or team layer is written to, and the
 * pull request a write opened there (null before any write).
 */
export interface PolicyBundleEdit {
  repo: string
  path: string
  baseRef?: string | null
  bundleSha?: string | null
  pullRequestNumber?: number | null
  pullRequestUrl?: string | null
  branch?: string | null
  note?: string | null
}

/** GitHub #160: one stored policy layer, or one of its revisions (who, when, why). */
export interface PolicyLayer {
  scope: PolicyLayerScope | string
  key: string
  revision: number
  policy: Record<string, PolicyJson> | null
  updatedBy: string
  updatedAt: string
  reason?: string | null
  deleted: boolean
  bundle?: PolicyBundleEdit | null
}

/** A policy write the activation eval gate queued (`202 Accepted`) instead of applying it. */
export interface ActivationHold {
  id: string
  source: string
  suite: string
  baselineEvalId: string
  candidateEvalId: string
  state: string
  reason?: string | null
  liveHash: string
  candidateHash: string
  at: string
}

/** GitHub #160: one changed path between two revisions of a layer. */
export interface PolicyDiffEntry {
  path: string
  before?: PolicyJson
  after?: PolicyJson
}

export interface PolicyLayerWrite {
  policy: Record<string, PolicyJson>
  reason?: string
}

/** A team key holds a `/`, so each segment is encoded. */
const layerPath = (scope: string, key: string) => `/review-policy/layers/${encodeURIComponent(scope)}/${encodeURIComponent(key)}`

export const reviewPolicyApi = {
  runPolicy: (runId: string) => apiGet<RunPolicy>(`/review-runs/${encodeURIComponent(runId)}/policy`),
  preview: (request: PolicyPreviewRequest) =>
    apiPost<Omit<RunPolicy, 'runId' | 'stamped'>>('/review-policy/preview', request),
  layers: () => apiGet<PolicyLayer[]>('/review-policy/layers'),
  revisions: (scope: string, key: string) => apiGet<PolicyLayer[]>(`${layerPath(scope, key)}/revisions`),
  diff: (scope: string, key: string, from?: number, to?: number) => {
    const query = new URLSearchParams()
    if (from !== undefined) query.set('from', String(from))
    if (to !== undefined) query.set('to', String(to))
    const suffix = query.toString() ? `?${query}` : ''
    return apiGet<PolicyDiffEntry[]>(`${layerPath(scope, key)}/diff${suffix}`)
  },
  /** 200 with the new revision, or 202 with the hold when the activation eval gate queued the write. */
  writeLayer: (scope: string, key: string, write: PolicyLayerWrite) => apiPut<PolicyLayer | ActivationHold>(layerPath(scope, key), write),
  /** 204 (undefined), or 202 with the hold when the activation eval gate queued the delete. */
  deleteLayer: (scope: string, key: string, reason?: string) =>
    apiDelete<ActivationHold | undefined>(`${layerPath(scope, key)}${reason ? `?reason=${encodeURIComponent(reason)}` : ''}`),
}

/** True when a write answered with the activation eval gate's hold rather than a stored layer. */
export function isActivationHold(result: PolicyLayer | ActivationHold | undefined): result is ActivationHold {
  return !!result && 'state' in result
}
