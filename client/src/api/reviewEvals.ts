import { apiGet } from './client'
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
