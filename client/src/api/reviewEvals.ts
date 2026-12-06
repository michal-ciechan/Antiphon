import { apiGet, apiPost } from './client'
import type { NodeKind, NodeStatus } from './reviewEngine'

/**
 * GitHub #94 / #130: regression eval reads. The score of an eval (optionally against a baseline eval) and the
 * trace diff of each case's run against the baseline eval's run (docs/features/012-review-engine/api.md).
 */

export interface ReviewEvalCheckDto {
  expectation: string
  passed: boolean
  detail: string
}

/**
 * GitHub #153: one reviewer group as the run's fan-out recorded it: the categories a route moved into it, its route, the
 * model the fan-out resolved and the one its usage recorded, its cost, and the chain fallback it took.
 */
export interface ReviewGroupRecordDto {
  key: string
  checks: number
  routedFrom?: string[] | null
  route: string
  resolvedModel?: string | null
  usedModel?: string | null
  costUsd: number
  status: string
  chainFallback?: string | null
  /** GitHub #164: the cap that stopped the group's reviewer, with its totals; absent or null when it finished */
  capped?: string | null
}

export interface ReviewEvalCaseScoreDto {
  case: string
  runId: string | null
  /** `scored`, `pending` or `missing` */
  state: string
  checks: ReviewEvalCheckDto[]
  recall: number | null
  noise: number
  costUsd: number
  savedUsd: number
  passed: boolean
  /** GitHub #153: the run's reviewer groups; absent for runs that recorded none */
  groups?: ReviewGroupRecordDto[] | null
  /** GitHub #155: placement decisions against the case's `placement` expectations; absent when it states none */
  placement?: ReviewEvalPlacementDto | null
  /** GitHub #156: sampled answers whose samples disagreed ("categorise reversal_after_months: 3, 4, 4 → 4 (max)"); absent when none */
  flips?: string[] | null
  /** GitHub #164: reviewer calls stopped at a per-call cap ("security: MaxTurns 100 reached (101 turns, ...)"); absent when none */
  capped?: string[] | null
}

/** GitHub #155: stated placements, how many the run got right, and how many of the matched findings the facts score placed. */
export interface ReviewEvalPlacementDto {
  expected: number
  correct: number
  byFacts: number
}

export interface ReviewEvalCaseDiffDto {
  case: string
  regressions: string[]
  improvements: string[]
}

/** GitHub #136: one miss reason (a key component such as `pack.suffix`, or `no-prior-entry`, `entry-gone`, `no-manifest`, `unexplained`) and its count. */
export interface ReviewEvalCacheMissReasonDto {
  reason: string
  count: number
}

/** GitHub #136: an eval's model-cache misses by reason. A miss counts once under each component it differed in. */
export interface ReviewEvalCacheMissesDto {
  misses: number
  reasons: ReviewEvalCacheMissReasonDto[]
  summary: string
}

export interface ReviewEvalScoreDto {
  evalId: string
  suite: string
  cases: ReviewEvalCaseScoreDto[]
  passed: number
  failed: number
  pending: number
  recall: number | null
  noise: number
  costUsd: number
  savedUsd: number
  baselineEvalId: string | null
  diff: ReviewEvalCaseDiffDto[] | null
  /** GitHub #136: the eval's model-cache misses by reason ("38 misses: 30 pack.suffix, 8 cli.version") */
  cacheMisses?: ReviewEvalCacheMissesDto | null
  /** GitHub #153: reviewer groups per case that recorded its groups */
  reviewersPerCase?: number | null
  /** GitHub #155: placement decisions across the cases that state any */
  placement?: ReviewEvalPlacementDto | null
  /** GitHub #155: the share of stated placements the eval got right */
  placementAccuracy?: number | null
  /** GitHub #156: sampled answers whose samples disagreed, across the cases */
  flips?: number
  /** GitHub #164: reviewer calls stopped at a per-call cap, across the cases */
  cappedCalls?: number
}

/** GitHub #153: `split` (default), `absorb` or `merge` (Review:Policy:RoutedGrouping). */
export type ReviewRoutedGrouping = 'split' | 'absorb' | 'merge'

export interface ReviewGroupPlanRequest {
  checkIds?: string[]
  categories?: string[]
  repo?: string
  grouping?: ReviewRoutedGrouping
  prefixTokens?: number
  outputTokens?: number
}

export interface ReviewGroupPlanGroupDto {
  key: string
  checkIds: string[]
  categories: string[]
  routedFrom?: string[] | null
  bypass: boolean
  tier: string
  route: string
  chainFallback?: string | null
  provider?: string | null
  model?: string | null
  suffixTokens: number
  inputTokens: number
  outputTokens: number
  /** null when no price row prices the model: unknown, never guessed */
  estimatedCostUsd?: number | null
  priceSource: string
}

export interface ReviewGroupPlanDto {
  grouping: ReviewRoutedGrouping
  /** the effective policy's grouping */
  effective: boolean
  groups: ReviewGroupPlanGroupDto[]
  /** null when any group is unpriced */
  estimatedCostUsd?: number | null
  pricedCostUsd: number
  unpricedGroups: number
  reviewers: number
}

export interface ReviewGroupPlanResponseDto {
  repo?: string | null
  policySource: string
  effectiveGrouping: ReviewRoutedGrouping
  checks: number
  routedChecks: number
  prefixTokens: number
  outputTokens: number
  transport: string
  plans: ReviewGroupPlanDto[]
  problems: string[]
}

export type ReviewTraceDiffChange = 'Same' | 'Changed' | 'RunOnly' | 'BaselineOnly'

/** The fields a changed row can name in `changed`. */
export type ReviewTraceDiffField =
  | 'status'
  | 'outcome'
  | 'provider'
  | 'model'
  | 'inputTokens'
  | 'outputTokens'
  | 'costUsd'
  | 'durationMs'
  | 'executions'

export interface ReviewTraceDiffSideDto {
  executionId: string
  /** the node's span id in the run's #112 trace */
  spanId: string
  status: NodeStatus
  outcome: string | null
  provider: string | null
  model: string | null
  inputTokens: number
  outputTokens: number
  costUsd: number
  durationMs: number | null
  executions: number
}

export interface ReviewTraceDiffNodeDto {
  iteration: number
  nodeId: string
  itemKey: string | null
  kind: NodeKind
  change: ReviewTraceDiffChange
  changed: ReviewTraceDiffField[]
  run: ReviewTraceDiffSideDto | null
  baseline: ReviewTraceDiffSideDto | null
  inputTokensDelta: number | null
  outputTokensDelta: number | null
  costUsdDelta: number | null
  durationMsDelta: number | null
}

export interface ReviewTraceRunDiffDto {
  runId: string
  baselineRunId: string
  nodes: ReviewTraceDiffNodeDto[]
  same: number
  changed: number
  runOnly: number
  baselineOnly: number
  inputTokensDelta: number
  outputTokensDelta: number
  costUsdDelta: number
}

export type ReviewEvalTraceDiffState = 'compared' | 'run-missing' | 'baseline-missing'

export interface ReviewEvalTraceDiffCaseDto {
  case: string
  runId: string | null
  baselineRunId: string | null
  state: ReviewEvalTraceDiffState
  diff: ReviewTraceRunDiffDto | null
}

export interface ReviewEvalTraceDiffDto {
  evalId: string
  baselineEvalId: string
  suite: string
  cases: ReviewEvalTraceDiffCaseDto[]
  /** GitHub #136: the eval's cache misses by reason */
  cacheMisses?: ReviewEvalCacheMissesDto | null
  /** GitHub #136: the baseline eval's cache misses by reason */
  baselineCacheMisses?: ReviewEvalCacheMissesDto | null
}

const enc = encodeURIComponent

export const reviewEvalKeys = {
  score: (evalId: string, baseline: string | null) => ['review-eval-score', evalId, baseline ?? ''] as const,
  traceDiff: (evalId: string, baseline: string) => ['review-eval-trace-diff', evalId, baseline] as const,
}

export function getReviewEvalScore(evalId: string, baseline: string | null): Promise<ReviewEvalScoreDto> {
  return apiGet(`/review-evals/runs/${enc(evalId)}${baseline ? `?baseline=${enc(baseline)}` : ''}`)
}

export function getReviewEvalTraceDiff(evalId: string, baseline: string): Promise<ReviewEvalTraceDiffDto> {
  return apiGet(`/review-evals/runs/${enc(evalId)}/trace-diff?baseline=${enc(baseline)}`)
}

/** GitHub #153: the projected reviewer group plan for a check set, under every routed grouping. Never calls a model. */
export function planReviewRouting(request: ReviewGroupPlanRequest): Promise<ReviewGroupPlanResponseDto> {
  return apiPost('/review-routing/plan', request)
}
