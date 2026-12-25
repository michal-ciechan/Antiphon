import { apiGet } from './client'

/** GitHub #298: a team's or a person's review stats over a period, against the previous period of the same length. */
export interface StatsCount { key: string; count: number }
export interface StatsPr { runId: string; repo: string; prNumber: number | null; title: string; author: string; costUsd: number; url?: string | null }
export interface StatsWaiting { runId: string; repo: string; prNumber: number | null; title: string; gate: string; workingHours: number; url?: string | null }
export interface StatsCheck {
  checkId: string
  findings: number
  dismissed: number
  dismissalRate: number
  /** GitHub #335: people's reactions on the check's findings, and positive over both (null without any). */
  reactionsPositive?: number
  reactionsNegative?: number
  reactionPrecision?: number | null
}
export interface StatsPerson { login: string; count: number; medianWorkingHours: number | null }
export interface StatsAuthorRounds { login: string; pullRequests: number; roundsPerPrMedian: number }

export interface StatsNumbers {
  since: string
  until: string
  empty: boolean
  volume: {
    pullRequests: number; rounds: number; roundsPerPrMedian: number; roundsPerPrP90: number; approved: number; approvedByBot: number
    approvedByPeople: number; botApprovalShare: number
  }
  speed: {
    firstReviewHoursMedian: number | null; firstReviewHoursP90: number | null; approvalHoursMedian: number | null; approvalHoursP90: number | null
    gatesDecided: number; gateWaitWorkingHoursMedian: number | null; slaWorkingHours: number; slaBreaches: number; waitingHours: number
    waitingAtEnd: number; waiting: StatsWaiting[]
  }
  quality: {
    findings: number; bySeverity: StatsCount[]; fixed: number; deferred: number; dismissed: number; disputed: number; fixedShare: number
    deferredShare: number; dismissedShare: number; disputedShare: number; missedByAntiphon: number; verifierDrops: number
  }
  cost: { costUsd: number; costPerPr: number; costPerRound: number; topPrs: StatsPr[]; capUsd: number | null; capShare: number | null }
  /** GitHub #335: noisyByReactions, the checks people's reactions call noisy. */
  hotspots: { repos: StatsCount[]; checks: StatsCount[]; oftenDismissed: StatsCheck[]; noisyByReactions?: StatsCheck[] }
  people: { topApprovers: StatsPerson[]; gatePickUps: StatsPerson[]; manyRounds: StatsAuthorRounds[] }
  handled: {
    gates: number; approvals: number; pickUpWorkingHoursMedian: number | null; team: string | null; teamRoundsPerPrMedian: number | null
    teamCostPerPrMedian: number | null
  } | null
}

/** GitHub #298: one bucket of the period's trend: the PRs that started in it, their rounds, findings and cost, and the gates decided in it. */
export interface StatsPoint {
  since: string
  until: string
  pullRequests: number
  rounds: number
  findings: number
  costUsd: number
  gatesDecided: number
}

export interface ReviewStats {
  kind: 'team' | 'personal'
  target: string
  current: StatsNumbers
  previous: StatsNumbers
  link: string
  truncated: boolean
  /** GitHub #298: the period cut into buckets (4 hours up to two days, a day up to 45 days, else a week), for the charts. */
  series?: StatsPoint[] | null
  /** GitHub #298 (#289): the person's profile page, on a personal report. */
  profile?: string | null
}

/** The period: since .. until (ISO), or the days before until (default now). */
export interface StatsPeriod { since?: string | null; until?: string | null; days?: number | null }

export interface CodeHostCallGroup {
  key: string
  count: number
  totalMs: number
  p50Ms: number
  p95Ms: number
  maxMs: number
  requestBytes: number
  responseBytes: number
}

export interface CodeHostCall {
  sequence: number
  at: string
  endpoint: string
  caller: string
  status: string
  durationMs: number
  requestBytes: number
  responseBytes: number
  runId?: string | null
  eventType?: string | null
  deliveryId?: string | null
}

export interface CodeHostCallReport {
  observed: number
  retained: number
  oldestAt: string | null
  newestAt: string | null
  matched: number
  byEndpoint: CodeHostCallGroup[]
  byCaller: CodeHostCallGroup[]
  recent: CodeHostCall[]
  nextBefore?: number | null
}

/** GitHub #324: one pull request the daily reconcile found drifted (or could not read), and what it did. */
export interface PrReconcileItem {
  repo: string
  pr: number
  runId: string
  /** `state`, `head`, `base`, `title`, `body`, `draft`, `labels`, `reviewers`, `run head`, `run state` */
  drift: string[]
  /** `refreshed`, `none` or `failed` */
  action: string
  error?: string | null
}

/** GitHub #324: one daily reconcile pass of the event-enrolled repositories' tracked pull requests. */
export interface PrReconcileReport {
  startedAt: string
  finishedAt: string
  trigger: string
  tracked: number
  checked: number
  drifted: number
  fixed: number
  recorded: number
  failed: number
  left: number
  items: PrReconcileItem[]
}

/** GitHub #388: how one first model did against the reply bar under one list of outcomes; `model` is absent for replies no model read first. */
export interface ReplyReadingGroup {
  /** hash of the policy's own outcomes; absent for the built-in list */
  optionSet?: string | null
  provider?: string | null
  model?: string | null
  replies: number
  /** held against a bar */
  checked: number
  /** under the bar, so the judge was asked */
  escalated: number
  /** the judge answered */
  judged: number
  agreed: number
  /** first read as fixed, and the judge read something else */
  fixedFlipped: number
  judgeFailed: number
  escalationRate?: number | null
  agreementRate?: number | null
}
export interface ReplyReadings { since: string; until: string; team?: string | null; repo?: string | null; groups: ReplyReadingGroup[]; truncated: boolean }

function query(period: StatsPeriod) {
  const params = new URLSearchParams()
  if (period.since) params.set('since', period.since)
  if (period.until) params.set('until', period.until)
  if (!period.since && period.days) params.set('days', String(period.days))
  const text = params.toString()
  return text ? `?${text}` : ''
}

export const reviewStatsApi = {
  codeHost: (endpoint: string | null, caller: string | null, before: string | null) => {
    const params = new URLSearchParams()
    if (endpoint) params.set('endpoint', endpoint)
    if (caller) params.set('caller', caller)
    if (before) params.set('before', before)
    return apiGet<CodeHostCallReport>(`/review-stats/code-host${params.size ? '?' + params.toString() : ''}`)
  },
  /** GitHub #324: the last daily reconcile's report (null before the first pass). */
  reconcile: () => apiGet<{ last: PrReconcileReport | null }>('/review-stats/reconcile'),
  team: (team: string, period: StatsPeriod) =>
    apiGet<ReviewStats>(`/review-stats/teams/${team.split('/').map(encodeURIComponent).join('/')}${query(period)}`),
  /** GitHub #388: the replies on finding threads read twice, per list of outcomes and first model. */
  replies: (team: string, period: StatsPeriod) => {
    const range = query(period)
    return apiGet<ReplyReadings>(`/review-stats/replies${range ? `${range}&` : '?'}team=${encodeURIComponent(team)}`)
  },
  person: (login: string, period: StatsPeriod) => apiGet<ReviewStats>(`/review-stats/people/${encodeURIComponent(login)}${query(period)}`),
}
