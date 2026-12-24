import type {
  CodeHostCall, CodeHostCallGroup, CodeHostCallReport, PrReconcileReport, ReviewStats, StatsNumbers, StatsPoint, ReplyReadings,
} from '../../../api/reviewStats'
import { daysAgo, minutesAgo, STORY_NOW } from '../apiPageSeed'
import { runIdFor } from '../fake/seed'

const pr = (repo: string, n: number) => `https://github.com/lumen/${repo}/pull/${n}`

/** A week of payments-core: 14 pull requests, one breached gate, 42% of the cost cap. */
export const WEEK: StatsNumbers = {
  since: daysAgo(7),
  until: STORY_NOW,
  empty: false,
  volume: {
    pullRequests: 14, rounds: 26, roundsPerPrMedian: 1.5, roundsPerPrP90: 4, approved: 11, approvedByBot: 6, approvedByPeople: 5,
    botApprovalShare: 0.545,
  },
  speed: {
    firstReviewHoursMedian: 0.3, firstReviewHoursP90: 1.1, approvalHoursMedian: 5.4, approvalHoursP90: 21.5, gatesDecided: 7,
    gateWaitWorkingHoursMedian: 2.2, slaWorkingHours: 4, slaBreaches: 2, waitingHours: 4, waitingAtEnd: 2,
    waiting: [
      { runId: runIdFor(617), repo: 'lumen/payments-api', prNumber: 617, title: 'Hotfix: correct VAT rounding on invoices',
        gate: 'Approval',
        workingHours: 6.1, url: pr('payments-api', 617) },
      { runId: runIdFor(609), repo: 'lumen/payments-api', prNumber: 609, title: 'Drop legacy settlement_v1 table', gate: 'Approval',
        workingHours: 5.6,
        url: pr('payments-api', 609) },
    ],
  },
  quality: {
    findings: 38, bySeverity: [{ key: 'blocker', count: 2 }, { key: 'major', count: 9 }, { key: 'minor', count: 19 },
      { key: 'nit', count: 8 }], fixed: 25,
    deferred: 4, dismissed: 7, disputed: 2, fixedShare: 0.658, deferredShare: 0.105, dismissedShare: 0.184, disputedShare: 0.053,
    missedByAntiphon: 1,
    verifierDrops: 6,
  },
  cost: {
    costUsd: 21.4, costPerPr: 1.53, costPerRound: 0.82, capUsd: 50, capShare: 0.428,
    topPrs: [
      { runId: runIdFor(612), repo: 'lumen/payments-api', prNumber: 612, title: 'Refunds: idempotency keys and partial refunds',
        author: 'asmith',
        costUsd: 5.9, url: pr('payments-api', 612) },
      { runId: runIdFor(618), repo: 'lumen/payments-api', prNumber: 618, title: 'Ledger: reconcile partial refunds nightly', author: 'cwei',
        costUsd: 4.35,
        url: pr('payments-api', 618) },
      { runId: runIdFor(604), repo: 'lumen/payments-api', prNumber: 604, title: 'Webhooks: retry delivery with jittered backoff',
        author: 'lnovak',
        costUsd: 2.1, url: pr('payments-api', 604) },
    ],
  },
  hotspots: {
    repos: [{ key: 'lumen/payments-api', count: 31 }, { key: 'lumen/ledger-jobs', count: 7 }],
    checks: [{ key: 'CHK-0510', count: 9 }, { key: 'CHK-0033', count: 7 }, { key: 'CHK-0087', count: 5 }],
    oftenDismissed: [{ checkId: 'CHK-0033', findings: 7, dismissed: 4, dismissalRate: 0.571 }],
    noisyByReactions: [{ checkId: 'CHK-0402', findings: 4, dismissed: 1, dismissalRate: 0.25, reactionsPositive: 1, reactionsNegative: 3,
      reactionPrecision: 0.25 }],
  },
  people: {
    topApprovers: [{ login: 'hmartin', count: 3, medianWorkingHours: 1.4 }, { login: 'ksato', count: 2, medianWorkingHours: 3.1 }],
    gatePickUps: [{ login: 'hmartin', count: 4, medianWorkingHours: 0.8 }, { login: 'asmith', count: 2, medianWorkingHours: 2.6 }],
    manyRounds: [{ login: 'cwei', pullRequests: 2, roundsPerPrMedian: 4 }],
  },
  handled: null,
}

const WEEK_BEFORE: StatsNumbers = {
  ...WEEK,
  since: daysAgo(14),
  until: daysAgo(7),
  volume: { ...WEEK.volume, pullRequests: 9, rounds: 21, roundsPerPrMedian: 2, approved: 8, approvedByBot: 3, botApprovalShare: 0.375 },
  speed: { ...WEEK.speed, firstReviewHoursMedian: 0.5, approvalHoursMedian: 8.2, gatesDecided: 6, gateWaitWorkingHoursMedian: 3.4,
    slaBreaches: 1 },
  quality: { ...WEEK.quality, findings: 29, fixed: 17, fixedShare: 0.586, dismissed: 8, dismissedShare: 0.276 },
  cost: { ...WEEK.cost, costUsd: 17.2, costPerPr: 1.91, costPerRound: 0.82, capShare: 0.344 },
}

/** One bucket per value set, each a day long, the last ending at STORY_NOW. */
const days = (values: [prs: number, rounds: number, findings: number, cost: number, gates: number][]): StatsPoint[] =>
  values.map(([pullRequests, rounds, findings, costUsd, gatesDecided], i) => ({
    since: daysAgo(values.length - i), until: daysAgo(values.length - i - 1), pullRequests, rounds, findings, costUsd, gatesDecided,
  }))

export const WEEK_SERIES = days([[2, 4, 6, 3.1, 1], [3, 5, 9, 4.6, 2], [1, 3, 4, 2.2, 1], [4, 7, 11, 6.4, 2], [3, 5, 7, 4.2, 1],
  [0, 0, 0, 0, 0], [1, 2, 1, 0.9, 0]])

/** Thirty days with quiet weekends and one expensive day. */
const MONTH_SERIES = days(Array.from({ length: 30 }, (_, i) => {
  if (i % 7 === 5 || i % 7 === 6) return [0, 0, 0, 0, 0]
  const prs = 2 + ((i * 5) % 4)
  return [prs, prs * 2 - (i % 2), prs * 3 + (i % 3), i === 16 ? 19.4 : prs * 1.45, i % 3]
}))

export const TEAM_STATS: ReviewStats = {
  kind: 'team', target: 'lumen/payments-core', current: WEEK, previous: WEEK_BEFORE, link: '/reviews/stats/teams/lumen/payments-core',
  truncated: false,
  series: WEEK_SERIES, profile: null,
}

/** The same team over MONTH_SERIES, with more runs than the report reads. */
export const TEAM_MONTH: ReviewStats = {
  ...TEAM_STATS,
  truncated: true,
  current: {
    ...WEEK, since: daysAgo(30), volume: { ...WEEK.volume, pullRequests: 74, rounds: 139, approved: 61, approvedByBot: 34,
      approvedByPeople: 27, botApprovalShare: 0.557 },
    cost: { ...WEEK.cost, costUsd: 122.5, costPerPr: 1.66, costPerRound: 0.88, capUsd: 200, capShare: 0.613 },
  },
  previous: {
    ...WEEK_BEFORE, since: daysAgo(60), until: daysAgo(30), volume: { ...WEEK_BEFORE.volume, pullRequests: 66, rounds: 151, approved: 52 },
    cost: { ...WEEK_BEFORE.cost, costUsd: 131.9, costPerPr: 2, costPerRound: 0.87, capShare: 0.66 },
  },
  series: MONTH_SERIES,
}

export const PERSON_STATS: ReviewStats = {
  ...TEAM_STATS,
  kind: 'personal',
  target: 'hmartin',
  link: '/reviews/stats/people/hmartin',
  profile: '/people/hmartin',
  current: {
    ...WEEK,
    volume: { ...WEEK.volume, pullRequests: 3, rounds: 5, roundsPerPrMedian: 1, roundsPerPrP90: 3, approved: 2, approvedByBot: 1,
      approvedByPeople: 1, botApprovalShare: 0.5 },
    speed: { ...WEEK.speed, gatesDecided: 2, slaBreaches: 1, waitingAtEnd: 1, waiting: WEEK.speed.waiting.slice(0, 1) },
    quality: {
      ...WEEK.quality, findings: 8, bySeverity: [{ key: 'major', count: 2 }, { key: 'minor', count: 6 }], fixed: 6, deferred: 1,
      dismissed: 1, disputed: 0,
      fixedShare: 0.75, deferredShare: 0.125, dismissedShare: 0.125, disputedShare: 0, missedByAntiphon: 0, verifierDrops: 1,
    },
    cost: { ...WEEK.cost, costUsd: 3.7, costPerPr: 1.23, costPerRound: 0.74, capUsd: null, capShare: null,
      topPrs: WEEK.cost.topPrs.slice(2) },
    people: { topApprovers: [], gatePickUps: [], manyRounds: [] },
    handled: { gates: 4, approvals: 3, pickUpWorkingHoursMedian: 0.8, team: 'lumen/payments-core', teamRoundsPerPrMedian: 1.5,
      teamCostPerPrMedian: 1.53 },
  },
  previous: {
    ...WEEK_BEFORE,
    volume: { ...WEEK_BEFORE.volume, pullRequests: 2, rounds: 4, approved: 2, approvedByBot: 1, approvedByPeople: 1,
      botApprovalShare: 0.5 },
    speed: { ...WEEK_BEFORE.speed, gatesDecided: 1, slaBreaches: 0 },
    quality: { ...WEEK_BEFORE.quality, findings: 6, fixed: 4, fixedShare: 0.667, dismissed: 1, dismissedShare: 0.167 },
    cost: { ...WEEK_BEFORE.cost, costUsd: 2.9, costPerPr: 1.45, costPerRound: 0.73 },
    handled: { gates: 3, approvals: 3, pickUpWorkingHoursMedian: 1.9, team: 'lumen/payments-core', teamRoundsPerPrMedian: 2,
      teamCostPerPrMedian: 1.91 },
  },
  series: days([[0, 0, 0, 0, 1], [1, 2, 3, 1.4, 1], [0, 0, 0, 0, 0], [1, 2, 4, 1.6, 1], [1, 1, 1, 0.7, 1], [0, 0, 0, 0, 0],
    [0, 0, 0, 0, 0]]),
}

const QUIET: StatsNumbers = {
  ...WEEK,
  empty: true,
  volume: { pullRequests: 0, rounds: 0, roundsPerPrMedian: 0, roundsPerPrP90: 0, approved: 0, approvedByBot: 0, approvedByPeople: 0,
    botApprovalShare: 0 },
  speed: {
    firstReviewHoursMedian: null, firstReviewHoursP90: null, approvalHoursMedian: null, approvalHoursP90: null, gatesDecided: 0,
    gateWaitWorkingHoursMedian: null, slaWorkingHours: 4, slaBreaches: 0, waitingHours: 4, waitingAtEnd: 0, waiting: [],
  },
  quality: {
    findings: 0, bySeverity: [], fixed: 0, deferred: 0, dismissed: 0, disputed: 0, fixedShare: 0, deferredShare: 0, dismissedShare: 0,
    disputedShare: 0,
    missedByAntiphon: 0, verifierDrops: 0,
  },
  cost: { costUsd: 0, costPerPr: 0, costPerRound: 0, topPrs: [], capUsd: 50, capShare: 0 },
  hotspots: { repos: [], checks: [], oftenDismissed: [], noisyByReactions: [] },
  people: { topApprovers: [], gatePickUps: [], manyRounds: [] },
}

/** A team with no review in the period. */
export const QUIET_STATS: ReviewStats = {
  ...TEAM_STATS, target: 'lumen/platform-sre', link: '/reviews/stats/teams/lumen/platform-sre', current: QUIET,
  previous: { ...QUIET, since: daysAgo(14), until: daysAgo(7) },
  series: days([[0, 0, 0, 0, 0], [0, 0, 0, 0, 0], [0, 0, 0, 0, 0], [0, 0, 0, 0, 0], [0, 0, 0, 0, 0], [0, 0, 0, 0, 0], [0, 0, 0, 0, 0]]),
}

const ENDPOINTS: [endpoint: string, caller: string, status: string, ms: number, bytes: number][] = [
  ['GET /repos/{owner}/{repo}/pulls/{number}', 'intake', '200', 142, 21_400],
  ['GET /repos/{owner}/{repo}/pulls/{number}/files', 'intake', '200', 388, 184_000],
  ['POST /graphql', 'finding-replies', '200', 512, 46_200],
  ['GET /repos/{owner}/{repo}/commits/{sha}/check-runs', 'await-checks', '200', 231, 38_900],
  ['POST /repos/{owner}/{repo}/pulls/{number}/reviews', 'publish', '200', 644, 5_300],
  ['GET /repos/{owner}/{repo}/pulls/{number}', 'polling', '304', 61, 0],
  ['POST /repos/{owner}/{repo}/statuses/{sha}', 'status', '403', 118, 290],
]

const RECENT: CodeHostCall[] = Array.from({ length: 16 }, (_, i) => {
  const [endpoint, caller, status, durationMs, responseBytes] = ENDPOINTS[(i * 3) % ENDPOINTS.length]
  return {
    sequence: 48_210 - i, at: minutesAgo(1 + i * 2), endpoint, caller, status, durationMs: durationMs + ((i * 37) % 90),
    requestBytes: endpoint.startsWith('POST') ? 1_900 : 0,
    responseBytes, runId: i % 3 === 0 ? runIdFor(612) : null, eventType: i % 2 === 0 ? 'pull_request' : null, deliveryId: null,
  }
})

const group = (key: string, count: number, p50Ms: number, p95Ms: number, maxMs: number, responseBytes: number) => ({
  key, count, totalMs: count * p50Ms, p50Ms, p95Ms, maxMs, requestBytes: count * 420, responseBytes,
})
/** The server lists the groups by total time, the longest first. */
const byTotal = (groups: CodeHostCallGroup[]) => [...groups].sort((a, b) => b.totalMs - a.totalMs)

export const CODE_HOST: CodeHostCallReport = {
  observed: 48_210, retained: 10_000, oldestAt: daysAgo(2), newestAt: minutesAgo(1), matched: 10_000,
  byEndpoint: byTotal([
    group('GET /repos/{owner}/{repo}/pulls/{number}', 4_120, 138, 402, 2_210, 61_300_000),
    group('POST /graphql', 2_304, 498, 1_640, 9_870, 88_400_000),
    group('GET /repos/{owner}/{repo}/commits/{sha}/check-runs', 1_890, 226, 611, 3_020, 71_200_000),
    group('GET /repos/{owner}/{repo}/pulls/{number}/files', 1_102, 372, 1_190, 6_440, 142_000_000),
    group('POST /repos/{owner}/{repo}/pulls/{number}/reviews', 301, 655, 1_420, 2_980, 1_400_000),
  ]),
  byCaller: byTotal([
    group('polling', 3_904, 88, 310, 2_210, 12_400_000), group('intake', 2_610, 294, 1_120, 6_440, 171_000_000),
    group('finding-replies', 2_304, 498, 1_640, 9_870, 88_400_000), group('await-checks', 1_890, 226, 611, 3_020, 71_200_000),
    group('publish', 301, 655, 1_420, 2_980, 1_400_000),
  ]),
  recent: RECENT,
  nextBefore: 48_194,
}

export const RECONCILE: PrReconcileReport = {
  startedAt: minutesAgo(330), finishedAt: minutesAgo(327), trigger: 'schedule', tracked: 64, checked: 61, drifted: 3, fixed: 2, recorded: 0,
  failed: 1, left: 3,
  items: [
    { repo: 'lumen/payments-api', pr: 604, runId: runIdFor(604), drift: ['title', 'labels'], action: 'refreshed', error: null },
    { repo: 'lumen/web-portal', pr: 2284, runId: runIdFor(2284), drift: ['head', 'run head'], action: 'refreshed', error: null },
    { repo: 'lumen/antiphon', pr: 1839, runId: runIdFor(1839), drift: [], action: 'failed', error: 'GitHub answered 502 Bad Gateway' },
  ],
}

/** GitHub #388: two weeks into a bar of 0.80, with the outcomes changed halfway. */
export const REPLY_READINGS: ReplyReadings = {
  since: daysAgo(7), until: daysAgo(0), team: 'lumen/payments-core', repo: null, truncated: false,
  groups: [
    { optionSet: '3f9c2a71be04', provider: 'cheap', model: 'jev-2', replies: 41, checked: 41, escalated: 15, judged: 14, agreed: 9, fixedFlipped: 4,
      judgeFailed: 1, escalationRate: 0.3659, agreementRate: 0.6429 },
    { provider: 'cheap', model: 'jev-2', replies: 25, checked: 18, escalated: 8, judged: 8, agreed: 4, fixedFlipped: 3, judgeFailed: 0, escalationRate: 0.4444,
      agreementRate: 0.5 },
    { provider: null, model: null, replies: 2, checked: 2, escalated: 2, judged: 2, agreed: 1, fixedFlipped: 0, judgeFailed: 0, escalationRate: 1, agreementRate: 0.5 },
  ],
}
