import type { ReviewRunSummaryDto } from '../../../api/reviewEngine'

/** GitHub #293: queued runs in the executor's order (a run with no known place last). */
export function byQueuePosition(runs: ReviewRunSummaryDto[]): ReviewRunSummaryDto[] {
  return [...runs].sort((a, b) => (a.queue?.position ?? Number.MAX_SAFE_INTEGER) - (b.queue?.position ?? Number.MAX_SAFE_INTEGER))
}
