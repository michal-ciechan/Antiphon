import { apiGet } from './client'

/** GitHub #298: a team's or a person's review stats over a period, against the previous period of the same length. */
export interface StatsCount { key: string; count: number }
export interface StatsPr { runId: string; repo: string; prNumber: number | null; title: string; author: string; costUsd: number; url?: string | null }
export interface StatsWaiting { runId: string; repo: string; prNumber: number | null; title: string; gate: string; workingHours: number; url?: string | null }
export interface StatsCheck { checkId: string; findings: number; dismissed: number; dismissalRate: number }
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
  hotspots: { repos: StatsCount[]; checks: StatsCount[]; oftenDismissed: StatsCheck[] }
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

function query(period: StatsPeriod) {
  const params = new URLSearchParams()
  if (period.since) params.set('since', period.since)
  if (period.until) params.set('until', period.until)
  if (!period.since && period.days) params.set('days', String(period.days))
  const text = params.toString()
  return text ? `?${text}` : ''
}

export const reviewStatsApi = {
  team: (team: string, period: StatsPeriod) =>
    apiGet<ReviewStats>(`/review-stats/teams/${team.split('/').map(encodeURIComponent).join('/')}${query(period)}`),
  person: (login: string, period: StatsPeriod) => apiGet<ReviewStats>(`/review-stats/people/${encodeURIComponent(login)}${query(period)}`),
}
