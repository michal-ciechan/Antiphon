import type { ReviewRunDetailDto } from '../../../api/reviewEngine'

/** The outcomes a dry run's stopping step records (server `DryRunStopOutcomes`). */
const STOP_OUTCOMES = ['would-wait', 'dry-run-complete']

/** Where the dry run stopped: the top-level step of its last iteration with a stop outcome, if any. */
export function dryRunStop(run: ReviewRunDetailDto) {
  const last = Math.max(0, ...run.nodes.map((n) => n.iteration))
  return [...run.nodes].reverse().find((n) => n.iteration === last && n.itemKey === null && STOP_OUTCOMES.includes(n.outcome ?? '')) ?? null
}

/** Whether to offer "Promote to live": a settled (Closed) dry run of a PR that stopped at a gate, a wait or branch maintenance. */
export function canPromoteDryRun(run: ReviewRunDetailDto): boolean {
  return !!run.dryRun && run.subject.prNumber !== null && run.status === 'Closed' && dryRunStop(run) !== null
}
