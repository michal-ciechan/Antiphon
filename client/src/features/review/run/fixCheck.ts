import type { FixCheckReportDto, ReviewRunSummaryDto } from '../../../api/reviewEngine'
import { FINISHED_STATUSES } from '../runs/runFilters'

/** GitHub #320: Check fixes applies to a live PR review that is not reviewing right now. */
export function canCheckFixes(run: Pick<ReviewRunSummaryDto, 'subject' | 'dryRun' | 'status'>): boolean {
  return run.subject.prNumber !== null && !run.dryRun && !FINISHED_STATUSES.includes(run.status)
}

/** "3 findings checked: 1 fixed, 2 unverified." */
export function fixCheckResultText(report: FixCheckReportDto): string {
  if (report.verdicts.length === 0) return 'No findings to check.'
  const counts = new Map<string, number>()
  for (const v of report.verdicts) counts.set(v.verdict, (counts.get(v.verdict) ?? 0) + 1)
  const parts = [...counts].map(([verdict, n]) => `${n} ${verdict}`)
  return `${report.verdicts.length} ${report.verdicts.length === 1 ? 'finding' : 'findings'} checked: ${parts.join(', ')}.`
}
