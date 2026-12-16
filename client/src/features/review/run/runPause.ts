import type { ReviewRunPauseDto, ReviewRunSummaryDto } from '../../../api/reviewEngine'
import { FINISHED_STATUSES } from '../runs/runFilters'

/** The server's limit on a pause reason. */
export const MAX_PAUSE_REASON = 500

/** CARD-2540 (GitHub #297): a live run on a pull request that still takes rounds can have its automatic rounds paused. */
export function canPause(run: ReviewRunSummaryDto): boolean {
  return run.subject.prNumber !== null && !run.dryRun && !FINISHED_STATUSES.includes(run.status)
}

/** CARD-2540 (GitHub #297): "Auto re-review paused by bob · pairing on it". */
export function pausedText(paused: ReviewRunPauseDto): string {
  return `Auto re-review paused by ${paused.by}${paused.reason ? ` · ${paused.reason}` : ''}`
}
