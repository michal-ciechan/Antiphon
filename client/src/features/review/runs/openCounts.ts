import type { ReviewRunSummaryDto } from '../../../api/reviewEngine'

/** GitHub #267: "1 below the bar, 1 advice", the open findings that do not block; null when every open finding can block. */
export function nonBlockingText(run: Pick<ReviewRunSummaryDto, 'openBelowBar' | 'openAdvice'>): string | null {
  const parts = [
    run.openBelowBar ? `${run.openBelowBar} below the bar` : null,
    run.openAdvice ? `${run.openAdvice} advice` : null,
  ].filter((part): part is string => part !== null)
  return parts.length > 0 ? parts.join(', ') : null
}
