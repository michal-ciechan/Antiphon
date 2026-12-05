import type { DryRunBulkPublishDto } from '../../../api/reviewEngine'

/** One line for a report's counts, e.g. "3 published · 1 PR moved · 1 failed". */
export function bulkPublishSummary(report: DryRunBulkPublishDto): string {
  const parts = [
    report.preview ? `${report.wouldPublish} would publish` : `${report.published} published`,
    report.skippedStale > 0 ? `${report.skippedStale} PR moved` : null,
    report.skippedClosed > 0 ? `${report.skippedClosed} PR closed` : null,
    report.skippedOther > 0 ? `${report.skippedOther} skipped` : null,
    report.failed > 0 ? `${report.failed} failed` : null,
  ]
  return parts.filter(Boolean).join(' · ')
}
