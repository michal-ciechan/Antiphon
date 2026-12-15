import { apiGet } from './client'

/** GitHub #276: the review cost report's views and how a run is assigned to a team. */
export type CostView = 'authors' | 'teams' | 'repos'
export type CostTeamBy = 'author' | 'owner'

/** One round (iteration) of a pull request review. `kind` is push, command or other. */
export interface CostRound {
  iteration: number
  round: number
  trigger: string
  kind: 'push' | 'command' | 'other'
  startedAt: string
  minutesSincePrevious: number | null
  costUsd: number
  findingsRaised: number
  findingsFixed: number
  botOnly: boolean
  hitLimit: boolean
  rapidFollowUp: boolean
  /** GitHub #279: the part of costUsd that reviewer calls a later push superseded spent */
  supersededCostUsd?: number
}

export interface CostRun {
  runId: string
  /** GitHub #286: the pull request on the code host */
  url?: string | null
  repo: string
  prNumber: number | null
  title: string
  author: string
  bot: boolean
  team: string
  startedAt: string
  rounds: number
  costUsd: number
}

export interface CostRow {
  key: string
  bot: boolean
  pullRequests: number
  rounds: number
  roundsPerPrMedian: number
  roundsPerPrMax: number
  costUsd: number
  costPerPr: number
  costPerRound: number
  botOnlyRounds: number
  pushRounds: number
  commandRounds: number
  otherRounds: number
  rapidFollowUps: number
  findingsRaised: number
  findingsFixed: number
  findingsRaisedPerRound: number
  findingsFixedPerRound: number
  limitRounds: number
  /** GitHub #279: what superseded reviewer calls spent; part of costUsd */
  supersededCostUsd?: number
  /** Rounds per pull request, oldest run first. */
  roundsPerPr: number[]
  runs: CostRun[]
}

/** `GET /api/review-costs/{view}`: every run is in one row, so the rows add up to the total. */
export interface CostReport {
  by: CostView
  since: string
  until: string
  teamBy: CostTeamBy
  rapidMinutes: number
  bots: boolean
  team: string | null
  repo: string | null
  truncated: boolean
  total: CostRow
  rows: CostRow[]
}

/** `GET /api/review-costs/runs/{runId}`: one pull request's rounds; `otherCostUsd` is run cost outside every round. */
export interface CostRunDetail {
  run: CostRun
  rounds: CostRound[]
  otherCostUsd: number
  rapidMinutes: number
}

export interface CostFilter {
  days: number
  bots: boolean
  teamBy: CostTeamBy
  repo?: string
  team?: string
}

export const costQuery = (filter: CostFilter, format?: 'csv') => {
  const params = new URLSearchParams({ days: String(filter.days), bots: String(filter.bots), teamBy: filter.teamBy })
  if (filter.repo) params.set('repo', filter.repo)
  if (filter.team) params.set('team', filter.team)
  if (format) params.set('format', format)
  return params.toString()
}

export const reviewCostsApi = {
  report: (view: CostView, filter: CostFilter) => apiGet<CostReport>(`/review-costs/${view}?${costQuery(filter)}`),
  run: (runId: string, teamBy: CostTeamBy) => apiGet<CostRunDetail>(`/review-costs/runs/${runId}?teamBy=${teamBy}`),
  csvUrl: (view: CostView, filter: CostFilter) => `/api/review-costs/${view}?${costQuery(filter, 'csv')}`,
}
