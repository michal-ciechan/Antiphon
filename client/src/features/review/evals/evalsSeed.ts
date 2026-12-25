import type {
  ReviewEvalCaseScoreDto,
  ReviewEvalCasePullDto,
  ReviewEvalComparisonCaseDto,
  ReviewEvalComparisonCellDto,
  ReviewEvalComparisonColumnDto,
  ReviewEvalComparisonDto,
  ReviewEvalContextUseDto,
  ReviewEvalScoreDto,
  ReviewEvalStatDto, ReviewReplyIntentStatsDto,
  ReviewEvalSummaryDto,
  ReviewEvalTraceDiffDto,
  ReviewEvalTraceMultiDiffDto,
  ReviewEvalVariantDto,
  ReviewGroupPlanDto,
  ReviewGroupPlanGroupDto,
  ReviewGroupPlanResponseDto,
  ReviewTraceDiffNodeDto,
  ReviewTraceDiffSideDto,
} from '../../../api/reviewEvals'
import { daysAgo, hoursAgo, minutesAgo } from '../apiPageSeed'
import { runIdFor } from '../fake/seed'

/** The three evals the stories compare: today's prompts, a cheaper reviewer chain, and one shared session for every group. */
export const BASE = 'ev-1220-baseline'
export const CHEAP = 'ev-1220-cheap-chain'
export const SHARED = 'ev-1221-shared-session'
export const EVALS = [BASE, CHEAP, SHARED]

const CASES = ['refund-idempotency', 'drop-settlement-table', 'webhook-backoff', 'cart-persistence']

const summary = (evalId: string, extra: Partial<ReviewEvalSummaryDto>): ReviewEvalSummaryDto => ({
  evalId, suite: 'payments-core', variant: null, imported: false, source: null, startedAt: daysAgo(1), status: 'done', runs: 12,
  runsDone: 12, repeats: 3,
  costUsd: 9.84, passed: 10, failed: 2, recall: 0.91, noise: 1.4, casesChanged: 0, ...extra,
})

export const EVAL_LIST: ReviewEvalSummaryDto[] = [
  summary('ev-1221-prompt-v8', { variant: 'prompt-v8', startedAt: minutesAgo(18), status: 'running', runsDone: 5, costUsd: 3.1,
    passed: null, failed: null, recall: null, noise: null }),
  summary(SHARED, { variant: 'shared-session', startedAt: hoursAgo(5), costUsd: 6.02, passed: 9, failed: 3, recall: 0.86 }),
  summary(CHEAP, { variant: 'cheap-chain', startedAt: hoursAgo(20), costUsd: 3.37, passed: 7, failed: 5, recall: 0.72, noise: 2.3 }),
  summary(BASE, { startedAt: hoursAgo(22), casesChanged: 1 }),
  summary('ev-1214-smoke', { suite: 'smoke', startedAt: daysAgo(7), runs: 3, runsDone: 3, repeats: 1, costUsd: 0.62, passed: 3, failed: 0,
    recall: 1, noise: 0 }),
  summary('imp-1209-seat-bench', {
    imported: true, source: 'seat-bench-2026-12-09.json', status: 'imported', variant: 'seat',
    startedAt: daysAgo(12), costUsd: 0, passed: 11, failed: 1, recall: 0.94,
  }),
]

const variant = (name: string, description: string, extra: Partial<ReviewEvalVariantDto> = {}): ReviewEvalVariantDto => ({
  id: `variant-${name}`, name, description, revision: 1, updatedBy: 'grao', createdAt: daysAgo(20), updatedAt: daysAgo(3), ...extra,
})

export const VARIANTS: ReviewEvalVariantDto[] = [
  variant('cheap-chain', 'Every category on the standard tier', { completionChain: 'standard',
    reviewers: { categories: { security: { tier: 'standard' }, data: { tier: 'standard' } } } }),
  variant('shared-session', 'One resumed session for all reviewer groups', { reviewerSession: 'shared', revision: 3 }),
  variant('prompt-v8', 'Shorter security prompt', { checksFolder: 'variants/prompt-v8' }),
]

const pull = (repo: string, prNumber: number): ReviewEvalCasePullDto => ({
  repo: `lumen/${repo}`, prNumber, baseSha: '77c0e1f2a9', headSha: 'a91be60f21', url: `https://github.com/lumen/${repo}/pull/${prNumber}`,
})
const PULLS = [pull('payments-api', 612), pull('payments-api', 609), pull('payments-api', 604), pull('web-portal', 2284)]
const RUN_IDS = [612, 609, 604, 2284].map(runIdFor)

const context = (reads: number, missedReads: number): ReviewEvalContextUseDto => ({
  reads, heldReads: reads - missedReads, missedReads, openedFiles: reads - 2, openedSkipped: 1, firstRequestTokens: 41_200,
  cacheReadTokens: 318_000,
  cacheWriteTokens: 52_400, totalTokens: 402_000, readsRecorded: true, planSkipShare: 0.08,
})

const caseScore = (i: number, extra: Partial<ReviewEvalCaseScoreDto>): ReviewEvalCaseScoreDto => ({
  case: CASES[i], pull: PULLS[i], runId: RUN_IDS[i], state: 'scored', checks: [], recall: 1, noise: 1, costUsd: 0.92, savedUsd: 0.18,
  latencySeconds: 164, passed: true,
  softFailed: 0, context: context(14, 3), caseChanged: false, expectations: 'snapshot', postedBasis: 'placement', ...extra,
})

const CASE_SCORES: ReviewEvalCaseScoreDto[] = [
  caseScore(0, {
    recall: 0.67, passed: false, noise: 2, costUsd: 1.31,
    checks: [
      { expectation: 'must find: idempotency key is not scoped to the merchant', passed: true,
        detail: 'F1 at src/Refunds/IdempotencyStore.cs:41' },
      { expectation: 'must find: the save runs after the payment lock is released', passed: true,
        detail: 'F3 at src/Refunds/RefundService.cs:88' },
      { expectation: 'must find: key TTL is shorter than the SDK retry window', passed: false, detail: 'no finding matched' },
      { expectation: 'soft: names the INC-2210 incident', passed: false, detail: 'not mentioned', soft: true },
    ],
    softFailed: 1,
    groups: [
      { key: 'correctness', checks: 9, route: 'tier deep', resolvedModel: 'opus', usedModel: 'opus', costUsd: 0.74, status: 'Succeeded' },
      { key: 'data', checks: 4, routedFrom: ['migrations'], route: 'tier deep', resolvedModel: 'opus', usedModel: 'opus', costUsd: 0.39,
        status: 'Succeeded' },
      { key: 'style', checks: 6, route: 'tier light', resolvedModel: 'haiku', usedModel: 'sonnet', costUsd: 0.18, status: 'Succeeded',
        chainFallback: 'standard' },
    ],
    flips: ['categorise reversal_after_months: 3, 4, 4 -> 4 (max)'],
  }),
  caseScore(1, { checks: [{ expectation: 'must find: table is dropped before readers are switched', passed: true,
    detail: 'F1 at db/migrations/20261110_drop_settlement_v1.sql:3' }] }),
  caseScore(2, {
    noise: 0, caseChanged: true,
    checks: [
      { expectation: 'must find: jitter is applied before the cap', passed: true, detail: 'F1 at src/Webhooks/RetryPolicy.cs:31' },
      { expectation: 'must not post: naming of the delay variable', passed: true, detail: 'not posted' },
    ],
  }),
  caseScore(3, {
    recall: 0.5, passed: false, noise: 3, capped: ['security: MaxTurns 100 reached (101 turns, $0.62)'],
    checks: [
      { expectation: 'must find: cart state is persisted without a schema version', passed: true,
        detail: 'F1 at src/checkout/cartStorage.ts:12' },
      { expectation: 'must find: storage listener is never removed', passed: false, detail: 'found below the bar, not posted' },
      { expectation: 'must not post: no size limit on the stored cart', passed: false, detail: 'posted as F4' },
    ],
  }),
]

export const SCORE: ReviewEvalScoreDto = {
  evalId: CHEAP, suite: 'payments-core', cases: CASE_SCORES, passed: 2, failed: 2, pending: 0, skipped: 0, recall: 0.79, noise: 6,
  costUsd: 4.07, savedUsd: 0.72,
  baselineEvalId: null, diff: null, cacheMisses: { misses: 38, reasons: [{ reason: 'pack.suffix', count: 30 },
    { reason: 'cli.version', count: 8 }], summary: '38 misses: 30 pack.suffix, 8 cli.version' },
  reviewersPerCase: 3, flips: 1, cappedCalls: 1, context: context(56, 12),
  pricedBy: '31 price table (gateway 2026-12), 4 CLI (claude-code 2.1.261)', expectations: 'snapshot', casesChanged: 1,
}

export const SCORE_AGAINST_BASE: ReviewEvalScoreDto = {
  ...SCORE,
  baselineEvalId: BASE,
  diff: [
    { case: CASES[0], regressions: ['must find: key TTL is shorter than the SDK retry window'], improvements: [] },
    { case: CASES[2], regressions: [], improvements: ['must not post: naming of the delay variable'] },
    { case: CASES[3], regressions: ['must find: storage listener is never removed'], improvements: [] },
  ],
}

const side = (n: number, model: string | null, inputTokens: number, outputTokens: number, costUsd: number, durationMs: number,
  outcome: string | null): ReviewTraceDiffSideDto => ({
  executionId: `execution-${n}`, spanId: `span-${n}`, status: 'Succeeded', outcome, provider: model ? 'claude' : null, model, inputTokens,
  outputTokens, costUsd, durationMs, executions: 1,
})

const SIDES = {
  intake: [side(1, null, 0, 0, 0, 840, null), side(2, null, 0, 0, 0, 790, null), side(3, null, 0, 0, 0, 910, null)],
  correctness: [side(4, 'opus', 48_200, 3_900, 0.74, 118_000, '3 findings'), side(5, 'sonnet', 48_200, 2_700, 0.21, 71_000, '2 findings'),
    side(6, 'opus', 51_900, 3_600, 0.52, 96_000, '3 findings')],
  data: [side(7, 'opus', 31_400, 1_800, 0.39, 64_000, '1 finding'), side(8, 'sonnet', 31_400, 1_500, 0.12, 41_000, '1 finding'), null],
}

const change = (nodeId: string, itemKey: string | null, run: ReviewTraceDiffSideDto | null,
  baseline: ReviewTraceDiffSideDto | null): ReviewTraceDiffNodeDto => ({
  iteration: 1, nodeId, itemKey, kind: itemKey ? 'Agent' : 'Code',
  change: run && baseline ? (itemKey ? 'Changed' : 'Same') : run ? 'RunOnly' : 'BaselineOnly',
  changed: run && baseline && itemKey ? ['outcome', 'model', 'outputTokens', 'costUsd', 'durationMs'] : [], run, baseline,
  inputTokensDelta: run && baseline ? run.inputTokens - baseline.inputTokens : null,
  outputTokensDelta: run && baseline ? run.outputTokens - baseline.outputTokens : null,
  costUsdDelta: run && baseline ? run.costUsd - baseline.costUsd : null,
  durationMsDelta: run?.durationMs && baseline?.durationMs ? run.durationMs - baseline.durationMs : null,
})

export const TRACE_DIFF: ReviewEvalTraceDiffDto = {
  evalId: CHEAP, baselineEvalId: BASE, suite: 'payments-core',
  baselineCacheMisses: { misses: 4, reasons: [{ reason: 'no-prior-entry', count: 4 }], summary: '4 misses: 4 no-prior-entry' },
  cases: [
    {
      case: CASES[0], runId: RUN_IDS[0], baselineRunId: runIdFor(9612), state: 'compared',
      diff: {
        runId: RUN_IDS[0], baselineRunId: runIdFor(9612), same: 1, changed: 1, runOnly: 1, baselineOnly: 1, inputTokensDelta: 0,
        outputTokensDelta: -1_500, costUsdDelta: -0.8,
        nodes: [
          change('intake', null, SIDES.intake[1], SIDES.intake[0]), change('reviewer', 'correctness', SIDES.correctness[1],
            SIDES.correctness[0]),
          change('reviewer', 'data', null, SIDES.data[0]), change('reviewer', 'data+migrations', SIDES.data[1], null),
        ],
      },
    },
    { case: CASES[3], runId: RUN_IDS[3], baselineRunId: null, state: 'baseline-missing', diff: null },
  ],
}

const stat = (mean: number, spread = 0, n = 3): ReviewEvalStatDto => ({ mean, min: Math.max(0, mean - spread), max: mean + spread, n })

const column = (evalId: string, label: string, passed: number, recall: number, noise: number, cost: number,
  seconds: number): ReviewEvalComparisonColumnDto => ({
  evalId, label, variant: label === 'baseline' ? null : label, imported: false, source: null, runs: 12, repeats: 3, passed, scored: 12,
  recall: stat(recall, 0.05),
  mustNotPostFailures: stat(label === 'baseline' ? 0 : 1), noise: stat(noise, 0.6), costUsd: stat(cost, 0.3), findings: stat(11, 2),
  missedMustFinds: stat((1 - recall) * 10, 1),
  latencySeconds: stat(seconds, 22),
})

const cell = (evalId: string, i: number, passed: number, recall: number, cost: number, seconds: number): ReviewEvalComparisonCellDto => ({
  evalId, passed, recall: stat(recall, recall === 1 ? 0 : 0.17), mustNotPostFailures: stat(i === 3 && evalId !== BASE ? 1 : 0),
  noise: stat(1.3, 0.7), costUsd: stat(cost, 0.09),
  latencySeconds: stat(seconds, 14),
  runs: [1, 2, 3].map((repeat) => ({
    runId: RUN_IDS[i], repeat, state: 'scored', passed: repeat <= passed, recall, mustNotPostFailures: 0, noise: 1, costUsd: cost,
    latencySeconds: seconds,
  })),
})

/** `posted`: a must-not-post expectation, which passes when nothing matched it. */
const outcomes = (i: number, passed: [number, number, number], key: string,
  posted = false): ReviewEvalComparisonCaseDto['expectations'][number]['outcomes'] =>
  EVALS.map((evalId, e) => ({
    evalId, passed: passed[e], total: 3,
    hits: [1, 2, 3].map((repeat) => {
      const ok = repeat <= passed[e]
      const matched = ok !== posted
      return { runId: RUN_IDS[i], repeat, passed: ok, detail: matched ? `${key} matched` : posted ? 'not posted' : 'no finding matched',
        findingKey: matched ? key : null }
    }),
  }))

export const COMPARISON: ReviewEvalComparisonDto = {
  suite: 'payments-core',
  columns: [column(BASE, 'baseline', 10, 0.91, 1.4, 3.28, 171), column(CHEAP, 'cheap-chain', 7, 0.72, 2.3, 1.12, 96),
    column(SHARED, 'shared-session', 9, 0.86, 1.6, 2.01, 238)],
  cases: CASES.map((name, i) => ({
    case: name, pull: PULLS[i],
    cells: [cell(BASE, i, 3, 1, 0.82, 164), cell(CHEAP, i, i === 0 ? 1 : 2, i === 0 ? 0.67 : 0.83, 0.28, 92),
      cell(SHARED, i, i === 3 ? 1 : 3, i === 3 ? 0.67 : 1, 0.5, 231)],
    expectations: [
      { expectation: i === 0 ? 'must find: key TTL is shorter than the SDK retry window' : `must find: the main defect of ${name}`,
        outcomes: outcomes(i, i === 0 ? [3, 1, 3] : [3, 2, 3], 'F4') },
      { expectation: 'must not post: style remarks on generated code', outcomes: outcomes(i, [3, 3, 2], 'F7', true) },
    ],
  })),
}

const WORDED = 'c0de38700002'
export const REPLY_EVALS = ['c0de38700001', WORDED]

const replies = (accuracy: ReviewEvalStatDto, wrongCloses: ReviewEvalStatDto, calibration: number, judged: number, mustStayOpen: number,
  mixed: [string, string, number][]): ReviewReplyIntentStatsDto => ({
  accuracy, wrongCloses, calibration: stat(calibration, 0.02), costPerCallUsd: stat(0.0019), latencySeconds: stat(1.8, 0.2), judged, mustStayOpen,
  confusion: [{ expected: 'will_fix', answered: 'will_fix', count: 24, right: true },
    ...mixed.map(([expected, answered, count]) => ({ expected, answered, count, right: false }))],
})
const NONE: ReviewEvalStatDto = { mean: null, min: null, max: null, n: 0 }
const replyRow = (name: string, sides: [number, ReviewReplyIntentStatsDto][], expectations: [string, [number, number], string][]): ReviewEvalComparisonCaseDto => ({
  case: name,
  cells: sides.map(([passed, replyIntent], e) => ({
    evalId: REPLY_EVALS[e], passed, recall: NONE, mustNotPostFailures: stat(0), noise: stat(0), costUsd: stat(0.0019), latencySeconds: stat(1.8, 0.2), replyIntent,
    runs: [1, 2, 3].map((repeat) => ({ runId: null, repeat, state: 'scored', passed: repeat <= passed, recall: null, mustNotPostFailures: 0, noise: 0,
      costUsd: 0.0019, latencySeconds: 1.8 })),
  })),
  expectations: expectations.map(([expectation, passed, detail]) => ({
    expectation,
    outcomes: REPLY_EVALS.map((evalId, e) => ({
      evalId, passed: passed[e], total: 3,
      hits: [1, 2, 3].map((repeat) => ({ runId: null, repeat, passed: repeat <= passed[e], findingKey: null,
        detail: repeat <= passed[e] ? `read as ${expectation.split(' means ')[1]} at p=0.91` : detail })),
    })),
  })),
})

/** GitHub #387: one suite of reply cases read with today's option wording and with another. */
export const REPLY_COMPARISON: ReviewEvalComparisonDto = {
  suite: 'reply-intent',
  columns: [
    { ...column(REPLY_EVALS[0], 'baseline', 1, 0, 0, 0.02, 2), runs: 6, scored: 6, recall: NONE, noise: stat(0), findings: NONE, missedMustFinds: NONE,
      costUsd: stat(0.0038), latencySeconds: stat(1.8, 0.2),
      replyIntent: replies(stat(0.71, 0.05), stat(2, 1), 0.64, 14, 11, [['will_fix', 'fixed', 5], ['requested', 'will_fix', 4], ['question', 'other', 3]]) },
    { ...column(WORDED, 'fixed-needs-a-commit', 5, 0, 0, 0.02, 2), runs: 6, scored: 6, recall: NONE, mustNotPostFailures: stat(0), noise: stat(0), findings: NONE,
      missedMustFinds: NONE, costUsd: stat(0.0041), latencySeconds: stat(1.9, 0.2),
      replyIntent: replies(stat(0.93, 0.03), stat(0), 0.88, 14, 11, [['question', 'other', 3]]) },
  ],
  cases: [
    replyRow('promises', [[0, replies(stat(0.57), stat(2, 1), 0.61, 7, 7, [['will_fix', 'fixed', 5], ['requested', 'will_fix', 4]])],
      [3, replies(stat(1), stat(0), 0.9, 7, 7, [])]], [
      ['reply 1 (dana) means will_fix', [0, 3], 'read as fixed at p=0.58'],
      ['reply 2 (sam) means requested', [1, 3], 'read as will_fix at p=0.62'],
    ]),
    replyRow('widgets-4123-9f31c2aa', [[1, replies(stat(0.86), stat(0), 0.67, 7, 4, [['question', 'other', 3]])],
      [2, replies(stat(0.86), stat(0), 0.86, 7, 4, [['question', 'other', 3]])]], [
      ['reply 1 (erin) means question', [1, 2], 'read as other at p=0.51'],
    ]),
  ],
}

export const TRACE_DIFF_MANY: ReviewEvalTraceMultiDiffDto = {
  suite: 'payments-core', evalIds: EVALS,
  cases: [{
    case: CASES[0], runIds: [runIdFor(9612), RUN_IDS[0], runIdFor(9613)],
    diff: {
      runIds: [runIdFor(9612), RUN_IDS[0], runIdFor(9613)], same: 1, changed: 2, inputTokens: [79_600, 79_600, 51_900],
      outputTokens: [5_700, 4_200, 3_600], costUsd: [1.13, 0.33, 0.52],
      nodes: [
        { iteration: 1, nodeId: 'intake', itemKey: null, kind: 'Code', changed: [], sides: SIDES.intake },
        { iteration: 1, nodeId: 'reviewer', itemKey: 'correctness', kind: 'Agent',
          changed: ['model', 'inputTokens', 'outputTokens', 'costUsd', 'durationMs', 'outcome'], sides: SIDES.correctness },
        { iteration: 1, nodeId: 'reviewer', itemKey: 'data', kind: 'Agent', changed: ['model', 'missing', 'costUsd'], sides: SIDES.data },
      ],
    },
  }],
}

const group = (key: string, categories: string[], checks: number, tier: string, model: string, cost: number | null,
  extra: Partial<ReviewGroupPlanGroupDto> = {}): ReviewGroupPlanGroupDto => ({
  key, checkIds: Array.from({ length: checks }, (_, i) => `CHK-${String(100 + key.length * 40 + i).padStart(4, '0')}`), categories,
  routedFrom: null, bypass: false, tier, route: `tier ${tier}`,
  provider: 'claude', model, suffixTokens: checks * 640, inputTokens: 40_000 + checks * 640, outputTokens: 2_000, estimatedCostUsd: cost,
  priceSource: cost === null ? 'none' : 'price table gateway 2026-12', ...extra,
})

const plan = (grouping: ReviewGroupPlanDto['grouping'], groups: ReviewGroupPlanGroupDto[]): ReviewGroupPlanDto => {
  const priced = groups.reduce((sum, g) => sum + (g.estimatedCostUsd ?? 0), 0)
  const unpricedGroups = groups.filter((g) => g.estimatedCostUsd == null).length
  return { grouping, effective: grouping === 'absorb', groups, estimatedCostUsd: unpricedGroups ? null : priced, pricedCostUsd: priced,
    unpricedGroups, reviewers: groups.length }
}

export const ROUTING: ReviewGroupPlanResponseDto = {
  repo: null, policySource: 'instance', effectiveGrouping: 'absorb', checks: 24, routedChecks: 7, prefixTokens: 40_000, outputTokens: 2_000,
  transport: 'cli',
  plans: [
    plan('split', [
      group('correctness', ['correctness', 'reliability'], 9, 'deep', 'opus', 0.84),
      group('security', ['security'], 5, 'deep', 'opus', 0.79),
      group('data', ['data'], 4, 'deep', 'opus', 0.78, { routedFrom: ['migrations'] }),
      group('style', ['maintainability', 'tests'], 6, 'light', 'haiku', 0.06),
    ]),
    plan('absorb', [
      group('correctness', ['correctness', 'reliability', 'data'], 13, 'deep', 'opus', 0.88, { routedFrom: ['data', 'migrations'] }),
      group('security', ['security'], 5, 'deep', 'opus', 0.79),
      group('style', ['maintainability', 'tests'], 6, 'light', 'haiku', 0.06),
    ]),
    plan('merge', [
      group('deep', ['correctness', 'reliability', 'data', 'security'], 18, 'deep', 'opus', 0.93, { routedFrom: ['data', 'security'] }),
      group('style', ['maintainability', 'tests'], 6, 'light', 'grok-4.7-low', null, { provider: 'grok' }),
    ]),
  ],
  problems: [],
}
