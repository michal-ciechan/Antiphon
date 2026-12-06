import { apiGet, apiPost } from './client'

/** GitHub #160: the layer an effective policy value came from. */
export type PolicySourceLayer = 'default' | 'instance' | 'org' | 'team' | 'graph' | 'repo' | 'run'

export type PolicyJson = string | number | boolean | null | PolicyJson[] | { [key: string]: PolicyJson }

export interface PolicyValue {
  path: string
  value?: PolicyJson
  source: PolicySourceLayer | string
  detail?: string | null
}

export interface PolicyLayerRef {
  layer: string
  key: string
  revision?: number | null
  applied: boolean
  detail?: string | null
  note?: string | null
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
