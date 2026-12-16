import type { ReviewRunSummaryDto } from '../../../api/reviewEngine'
import { createSeed } from '../fake/seed'

/** Review 7e81278e D-2 (CARD-2517): a run whose author avatar sits inside the row (table) or card (board) that opens the run. */
export const avatarRun: ReviewRunSummaryDto = (() => {
  const run = createSeed(Date.parse('2026-12-14T12:00:00Z')).runs[0] as ReviewRunSummaryDto
  return { ...run, subject: { ...run.subject, authorLogin: 'pp-author', authorDisplayName: 'Pat Author', authorResolvedBy: null } }
})()

export const avatarRunNow = Date.parse('2026-12-14T12:00:00Z')

/** Starts each test at a neutral route, so a navigation the click makes is the only one recorded. */
export function resetLocation() {
  window.history.replaceState(null, '', '/start')
}
