import type { ReviewRunStatus, ReviewRunSummaryDto } from '../../../api/reviewEngine'
import type { RunsFilters } from '../useReviewUiStore'
import { displayedRunStatus } from '../reviewMeta'

export const IN_REVIEW_STATUSES: ReviewRunStatus[] = ['Queued', 'Running']

/** GitHub #116: always finished; a Failed run is finished only after the failed window (`isFinishedRun`). */
export const FINISHED_STATUSES: ReviewRunStatus[] = ['Merged', 'Closed', 'SkippedBudget']

/** GitHub #116: the server's default for `Review:RunsList:FailedActiveDays`. */
export const DEFAULT_FAILED_ACTIVE_DAYS = 7

/** GitHub #116: the server's active/finished rule (ReviewRunActivityRule), for the fake API. */
export function isFinishedRun(run: Pick<ReviewRunSummaryDto, 'status' | 'updatedAt'>, now: number, failedActiveDays = DEFAULT_FAILED_ACTIVE_DAYS): boolean {
  if (FINISHED_STATUSES.includes(run.status)) return true
  return run.status === 'Failed' && Date.parse(run.updatedAt) < now - failedActiveDays * 24 * 60 * 60_000
}

export const STATUS_ORDER: ReviewRunStatus[] = ['Queued', 'Running', 'AwaitingFixes', 'AwaitingChecks', 'AtGate', 'Approved', 'AwaitingMerge', 'Merged', 'Closed', 'SkippedBudget', 'Failed']

/** The board's columns: statuses grouped by whose move it is. */
export const BOARD_COLUMNS: { key: string; title: string; statuses: ReviewRunStatus[]; color: string }[] = [
  { key: 'queued', title: 'Queued', statuses: ['Queued'], color: 'gray' },
  { key: 'running', title: 'Antiphon working', statuses: ['Running', 'AwaitingChecks'], color: 'active' },
  { key: 'author', title: 'Awaiting fixes', statuses: ['AwaitingFixes'], color: 'warning' },
  { key: 'gate', title: 'At a human gate', statuses: ['AtGate'], color: 'pink' },
  { key: 'approved', title: 'Approved', statuses: ['Approved', 'AwaitingMerge'], color: 'success' },
  { key: 'done', title: 'Done', statuses: ['Merged', 'Closed', 'SkippedBudget', 'Failed'], color: 'violet' },
]

export function hasAllStatuses(filters: RunsFilters, statuses: ReviewRunStatus[]): boolean {
  return statuses.every((s) => filters.statuses.includes(s))
}

export function toggleStatuses(filters: RunsFilters, statuses: ReviewRunStatus[]): ReviewRunStatus[] {
  return hasAllStatuses(filters, statuses)
    ? filters.statuses.filter((s) => !statuses.includes(s))
    : [...new Set([...filters.statuses, ...statuses])]
}

/** The client-side filters (search and repo go to the server as `q` and `repo`). */
export function applyRunFilters(runs: ReviewRunSummaryDto[], filters: RunsFilters): ReviewRunSummaryDto[] {
  return runs
    .filter((r) => filters.statuses.length === 0 || filters.statuses.includes(displayedRunStatus(r)))
    .filter((r) => !filters.humans || r.waitingOn === 'Humans')
    .filter((r) => !filters.deepRounds || r.round >= 3)
    .filter((r) => filters.models.length === 0 || r.models.some((m) => filters.models.includes(m)))
}

export function anyClientFilter(filters: RunsFilters): boolean {
  return filters.statuses.length > 0 || filters.humans || filters.deepRounds || filters.models.length > 0
}

/** GitHub #90: the open gates of the runs waiting on humans, by title, most first ("2 Merge gate", "1 Approval gate"). */
export function gateBreakdown(runs: ReviewRunSummaryDto[]): { title: string; count: number }[] {
  const counts = new Map<string, number>()
  for (const r of runs) if (r.waitingOn === 'Humans' && r.openGate) counts.set(r.openGate.title, (counts.get(r.openGate.title) ?? 0) + 1)
  return [...counts].map(([title, count]) => ({ title, count })).sort((a, b) => b.count - a.count || a.title.localeCompare(b.title))
}
