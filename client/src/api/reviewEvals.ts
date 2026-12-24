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
  /** GitHub #207: a soft expectation's check (labelled `soft: `): reported, not counted in the case's pass or recall */
  soft?: boolean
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

/** GitHub #286: the pull request (or commit pair) an eval case reviews; `url` is its page or, without a PR, the compare view. */
export interface ReviewEvalCasePullDto {
  repo: string
  prNumber: number | null
  baseSha: string | null
  headSha: string | null
  url: string | null
}

export interface ReviewEvalCaseScoreDto {
  case: string
  /** GitHub #286: what the case reviews, with its link; absent when the case names no repo */
  pull?: ReviewEvalCasePullDto | null
  runId: string | null
  /** `scored`, `pending` or `missing` */
  state: string
  checks: ReviewEvalCheckDto[]
  recall: number | null
  noise: number
  costUsd: number
  savedUsd: number
  /** GitHub #94: the reviewers' wall time in seconds; absent when the run recorded no fan-out timestamps */
  latencySeconds?: number | null
  passed: boolean
  /** GitHub #207: soft checks that failed (reported, not counted in `passed`) */
  softFailed?: number
  /** GitHub #153: the run's reviewer groups; absent for runs that recorded none */
  groups?: ReviewGroupRecordDto[] | null
  /** GitHub #155: placement decisions against the case's `placement` expectations; absent when it states none */
  placement?: ReviewEvalPlacementDto | null
  /** GitHub #156: sampled answers whose samples disagreed ("categorise reversal_after_months: 3, 4, 4 → 4 (max)"); absent when none */
  flips?: string[] | null
  /** GitHub #164: reviewer calls stopped at a per-call cap ("security: MaxTurns 100 reached (101 turns, ...)"); absent when none */
  capped?: string[] | null
  /** GitHub #172: what the run's reviewers read and what its packs cost; absent for imported runs */
  context?: ReviewEvalContextUseDto | null
  /** GitHub #197: the named policyPaths entries that applied ("Path policy 'name' applied: reason (ref)"); absent when none */
  pathPolicies?: string[] | null
  /** GitHub #152 follow-up: the run's model calls by cost source and the table that priced them; absent when none recorded one */
  pricing?: ReviewPricedCallsDto[] | null
  /** GitHub #152 follow-up: pricing as one line ("3 price table (gateway 2026-12), 1 CLI (claude-code 2.1.261)") */
  pricedBy?: string | null
  /**
   * GitHub #206: what "posted" was scored from: `posted` (what publish posted) or `placement` (a dry run or a host that takes no
   * reviews: inline or summary would post, below the bar would not); absent when the run was not scored
   */
  postedBasis?: string | null
  /** GitHub #206: `snapshot` (the case as the eval started) or `current` (the suite's file now) */
  expectations?: string | null
  /** GitHub #206: the content hash of the case text scored against */
  caseHash?: string | null
  /** GitHub #206: the case file changed (or was removed) since this eval ran; absent when the eval kept no snapshot */
  caseChanged?: boolean | null  /** GitHub #212: the head SHA the case's run reviewed */
  reviewedHeadSha?: string | null
  /** GitHub #212: the pull request's head when the run started (differs from reviewedHeadSha when the run was pinned to the case's headSha) */
  pullRequestHeadSha?: string | null
  /** GitHub #212: a GitHub case pinning headSha whose pull request's head had moved from it when the run started */
  headMoved?: boolean | null
}

/**
 * GitHub #152 follow-up: how many calls one cost source ('cli', 'price-table', 'mixed', 'unpriced') and table (a
 * Review:Providers table's name, or the CLI and version whose built-in table priced them) priced, and what they cost.
 * GitHub #214: 'unrecorded' for calls that cost something without recording a source, so an eval case's rows sum to its costUsd.
 */
export interface ReviewPricedCallsDto {
  source: string
  table: string | null
  calls: number
  costUsd: number
}

/**
 * GitHub #172: reviewer Read / Grep calls on files (from the retained transcripts): on files the pack held, and on files it did
 * not (it should have); files opened that the context plan marked skip; the packs' tokens (each reviewer's first request), the
 * prompt cache's reads and writes and every node's tokens.
 */
export interface ReviewEvalContextUseDto {
  reads: number
  heldReads: number
  missedReads: number
  openedFiles: number
  openedSkipped: number
  firstRequestTokens: number
  cacheReadTokens: number
  cacheWriteTokens: number
  totalTokens: number
  readsRecorded: boolean
  planSkipShare: number | null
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
  /** GitHub #94: cases the spend ceiling skipped; absent when the score did not count them */
  skipped?: number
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
  /** GitHub #172: the cases' reads, plan quality and pack and cache tokens, summed */
  context?: ReviewEvalContextUseDto | null
  /** GitHub #152 follow-up: the cases' model calls by cost source and table, summed */
  pricing?: ReviewPricedCallsDto[] | null
  /** GitHub #152 follow-up: pricing as one line */
  pricedBy?: string | null
  /** GitHub #206: `snapshot` (each case as the eval started) or `current` (the suite's files now) */
  expectations?: string | null
  /** GitHub #206: cases whose file changed (or was removed) since the eval ran */
  casesChanged?: number
  /** GitHub #212: GitHub cases whose pull request's head had moved from the pinned headSha when their run started */
  headsMoved?: number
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

// ---------------------------------------------------------------- GitHub #165: the eval list, variants, N-way comparison

/** One eval on the eval list: a local eval (its case runs) or an imported run. */
export interface ReviewEvalSummaryDto {
  evalId: string
  suite: string
  variant: string | null
  imported: boolean
  source: string | null
  startedAt: string
  /** `running`, `done` or `imported` */
  status: string
  runs: number
  runsDone: number
  repeats: number
  costUsd: number
  /** the headline score; null when the suite can no longer be read */
  passed: number | null
  failed: number | null
  recall: number | null
  noise: number | null
  /** GitHub #206: cases whose file changed since the eval ran (the headline is scored as it started); null when not scored */
  casesChanged?: number | null
}

/** A model route over Review:Reviewers (GitHub #143, #153): exactly one of tier, chain or profile. */
export interface ReviewModelRouteDto {
  tier?: string | null
  chain?: string | null
  profile?: string | null
  fallback?: string | null
}

/** A named eval variant: what one arm of an A/B eval changes for each case run, applied to that run alone. */
export interface ReviewEvalVariantDto {
  id: string
  name: string
  description?: string | null
  revision: number
  updatedBy: string
  createdAt: string
  updatedAt: string
  checksFolder?: string | null
  checkIds?: string[] | null
  policyOverrides?: Record<string, unknown> | null
  decisionChain?: string | null
  completionChain?: string | null
  reviewers?: { categories?: Record<string, ReviewModelRouteDto>; paths?: Record<string, ReviewModelRouteDto>; chainFallback?: string | null } | null
  workflowRevisionId?: string | null
  cliProfile?: string | null
  credentialProfile?: string | null
  modelCache?: string | null
  /** GitHub #173: the reviewer transport of every group of the case runs (cli, api or delegation), for a CLI-vs-API A/B */
  reviewerTransport?: string | null
  /** GitHub #173 follow-up: the api reviewers' tool loop for the case runs (off: single shot, plan: when the context plan says the pack is insufficient, on) */
  reviewerToolLoop?: string | null
  /**
   * GitHub #270: `per-group` (one CLI call per reviewer group) or `shared` (the groups as follow-ups in one resumed session). GitHub #342:
   * `fork` (one base session per chain holds the pack; every group runs at once as a fork of it).
   */
  reviewerSession?: string | null
  /** GitHub #275: the per-group prefetch arms of an A/B */
  contextPrefetchMode?: string | null
  contextPrefetchGroupTokens?: number | null
  contextPrefetchMinPullRequests?: number | null
  contextPrefetchPlacement?: string | null
  /** GitHub #275 follow-up: `opened` (default) or `used`. */
  contextPrefetchEvidence?: string | null
  /** GitHub #275 follow-up: the most files prefetched for one group (1 to 50). */
  contextPrefetchMaxItemsPerGroup?: number | null
  contextPlanSharedTokens?: number | null
}

/** GitHub #173 follow-up: one run's reviewer calls for the CLI-vs-API A/B (tokens split; turns and tool-loop calls from the fan-out). */
export interface ReviewEvalReviewerUsageDto {
  calls: number
  turns: number
  toolCalls: number
  toolLoopCalls: number
  uncachedInputTokens: number
  cacheWriteTokens: number
  cacheReadTokens: number
  outputTokens: number
  costUsd: number
}

/** GitHub #173 follow-up: the reviewer calls over repeats, each measure as mean and range. */
export interface ReviewEvalReviewerStatsDto {
  calls: ReviewEvalStatDto
  turns: ReviewEvalStatDto
  toolCalls: ReviewEvalStatDto
  toolLoopCalls: ReviewEvalStatDto
  uncachedInputTokens: ReviewEvalStatDto
  cacheWriteTokens: ReviewEvalStatDto
  cacheReadTokens: ReviewEvalStatDto
  outputTokens: ReviewEvalStatDto
  costUsd: ReviewEvalStatDto
}

/** A measure over repeats: mean and range, and how many values went in (0: none). */
export interface ReviewEvalStatDto {
  mean: number | null
  min: number | null
  max: number | null
  n: number
}

/** GitHub #387: the reply classifier over a suite's `replyIntent` cases: figures per repeat, and what replies were read as over every repeat. */
export interface ReviewReplyIntentStatsDto {
  /** right answers / judged replies */
  accuracy: ReviewEvalStatDto
  /** replies read as closing their finding that must stay open */
  wrongCloses: ReviewEvalStatDto
  /** the chance that a right answer is surer than a wrong one: 1 best, 0.5 a coin */
  calibration: ReviewEvalStatDto
  costPerCallUsd: ReviewEvalStatDto
  latencySeconds: ReviewEvalStatDto
  judged: number
  mustStayOpen: number
  confusion: { expected: string; answered: string; count: number; right: boolean }[]
}

export interface ReviewEvalComparisonRunDto {
  runId: string | null
  repeat: number
  state: string
  passed: boolean
  recall: number | null
  mustNotPostFailures: number
  noise: number
  costUsd: number
  /** GitHub #172 */
  context?: ReviewEvalContextUseDto | null
  /** GitHub #173: findings raised, must-finds missed and the reviewers' wall time */
  findings?: number
  missedMustFinds?: number
  latencySeconds?: number | null
  /** GitHub #173 follow-up: the run's reviewer calls */
  reviewers?: ReviewEvalReviewerUsageDto | null
}

export interface ReviewEvalComparisonHitDto {
  runId: string | null
  repeat: number
  passed: boolean
  detail: string
  /** the finding the expectation matched (a must-find's hit, a must-not-post's posted finding) */
  findingKey: string | null
}

export interface ReviewEvalComparisonOutcomeDto {
  evalId: string
  passed: number
  total: number
  hits: ReviewEvalComparisonHitDto[]
}

export interface ReviewEvalComparisonCellDto {
  evalId: string
  runs: ReviewEvalComparisonRunDto[]
  passed: number
  recall: ReviewEvalStatDto
  mustNotPostFailures: ReviewEvalStatDto
  noise: ReviewEvalStatDto
  costUsd: ReviewEvalStatDto
  /** GitHub #173 */
  findings?: ReviewEvalStatDto
  missedMustFinds?: ReviewEvalStatDto
  latencySeconds?: ReviewEvalStatDto
  /** GitHub #387: only with `replyIntent` cases */
  replyIntent?: ReviewReplyIntentStatsDto
  /** GitHub #173 follow-up: the reviewer calls over the repeats of the case */
  reviewers?: ReviewEvalReviewerStatsDto | null
}

export interface ReviewEvalComparisonCaseDto {
  case: string
  /** GitHub #286: the pull request (or commit pair) the case reviews, with its link */
  pull?: ReviewEvalCasePullDto | null
  cells: ReviewEvalComparisonCellDto[]
  expectations: { expectation: string; outcomes: ReviewEvalComparisonOutcomeDto[] }[]
}

export interface ReviewEvalComparisonColumnDto {
  evalId: string
  label: string
  variant: string | null
  imported: boolean
  source: string | null
  runs: number
  repeats: number
  passed: number
  scored: number
  recall: ReviewEvalStatDto
  mustNotPostFailures: ReviewEvalStatDto
  noise: ReviewEvalStatDto
  costUsd: ReviewEvalStatDto
  /** GitHub #172: reviewer Read / Grep calls per repeat, on files the pack held, and on files it did not */
  reads?: ReviewEvalStatDto
  heldReads?: ReviewEvalStatDto
  missedReads?: ReviewEvalStatDto
  /** GitHub #172: the first column's mean reads minus this column's; null without reads in either */
  readsAvoided?: number | null
  /** GitHub #172: the share of opened files the context plan had marked skip */
  planSkipShare?: ReviewEvalStatDto
  firstRequestTokens?: ReviewEvalStatDto
  cacheReadTokens?: ReviewEvalStatDto
  cacheWriteTokens?: ReviewEvalStatDto
  totalTokens?: ReviewEvalStatDto
  /** GitHub #173: findings raised and must-finds missed per repeat, and the reviewers' wall time per case (seconds) */
  findings?: ReviewEvalStatDto
  missedMustFinds?: ReviewEvalStatDto
  latencySeconds?: ReviewEvalStatDto
  /** GitHub #387: only with `replyIntent` cases */
  replyIntent?: ReviewReplyIntentStatsDto
  /** GitHub #173 follow-up: the reviewer calls per repeat: turns, tool-loop calls, the uncached / cache write / cache read / output split and cost */
  reviewers?: ReviewEvalReviewerStatsDto | null
}

/** N evals of one suite, variants by case. */
export interface ReviewEvalComparisonDto {
  suite: string
  columns: ReviewEvalComparisonColumnDto[]
  cases: ReviewEvalComparisonCaseDto[]
}

/** One aligned row of an N-way trace diff: a side per run (null where it has no execution of the key). */
export interface ReviewTraceMultiDiffNodeDto {
  iteration: number
  nodeId: string
  itemKey: string | null
  kind: NodeKind
  /** fields in which the present sides differ; `missing` when a run lacks the node */
  changed: (ReviewTraceDiffField | 'missing')[]
  sides: (ReviewTraceDiffSideDto | null)[]
}

export interface ReviewTraceMultiDiffDto {
  runIds: (string | null)[]
  nodes: ReviewTraceMultiDiffNodeDto[]
  same: number
  changed: number
  inputTokens: number[]
  outputTokens: number[]
  costUsd: number[]
}

export interface ReviewEvalTraceMultiDiffDto {
  suite: string
  evalIds: string[]
  cases: { case: string; runIds: (string | null)[]; diff: ReviewTraceMultiDiffDto }[]
}

const enc = encodeURIComponent

export const reviewEvalKeys = {
  score: (evalId: string, baseline: string | null, expectations: string | null = null) =>
    ['review-eval-score', evalId, baseline ?? '', expectations ?? ''] as const,
  traceDiff: (evalId: string, baseline: string) => ['review-eval-trace-diff', evalId, baseline] as const,
  list: (suite: string | null, variant: string | null) => ['review-eval-list', suite ?? '', variant ?? ''] as const,
  variants: ['review-eval-variants'] as const,
  compare: (evals: string[]) => ['review-eval-compare', evals.join(',')] as const,
  traceDiffMany: (evals: string[]) => ['review-eval-trace-diff-many', evals.join(',')] as const,
}

function evalQuery(params: Record<string, string | null | undefined>): string {
  const entries = Object.entries(params).filter((e): e is [string, string] => !!e[1])
  return entries.length ? `?${entries.map(([k, v]) => `${k}=${enc(v)}`).join('&')}` : ''
}

/** GitHub #165: the most recently started evals, local and imported, by suite and variant. */
export function listReviewEvals(suite: string | null, variant: string | null): Promise<ReviewEvalSummaryDto[]> {
  return apiGet(`/review-evals/runs${evalQuery({ suite, variant })}`)
}

/** GitHub #165: the stored eval variants. */
export function listReviewEvalVariants(): Promise<ReviewEvalVariantDto[]> {
  return apiGet('/review-evals/variants')
}

/** GitHub #165: N evals of one suite, variants by case. */
export function compareReviewEvals(evals: string[]): Promise<ReviewEvalComparisonDto> {
  return apiGet(`/review-evals/compare${evalQuery({ evals: evals.join(',') })}`)
}

/** GitHub #165: the trace diff across N evals, case by case. */
export function getReviewEvalTraceDiffMany(evals: string[]): Promise<ReviewEvalTraceMultiDiffDto> {
  return apiGet(`/review-evals/compare/trace-diff${evalQuery({ evals: evals.join(',') })}`)
}

/** GitHub #206: `expectations: 'current'` re-scores against the suite's files now instead of the cases as the eval started. */
export function getReviewEvalScore(evalId: string, baseline: string | null, expectations: string | null = null): Promise<ReviewEvalScoreDto> {
  return apiGet(`/review-evals/runs/${enc(evalId)}${evalQuery({ baseline, expectations })}`)
}

export function getReviewEvalTraceDiff(evalId: string, baseline: string): Promise<ReviewEvalTraceDiffDto> {
  return apiGet(`/review-evals/runs/${enc(evalId)}/trace-diff?baseline=${enc(baseline)}`)
}

/** GitHub #153: the projected reviewer group plan for a check set, under every routed grouping. Never calls a model. */
export function planReviewRouting(request: ReviewGroupPlanRequest): Promise<ReviewGroupPlanResponseDto> {
  return apiPost('/review-routing/plan', request)
}
