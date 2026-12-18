import type { ReviewPendingRoundDto, ReviewRunSummaryDto } from '../../../api/reviewEngine'
import { FINISHED_STATUSES } from '../runs/runFilters'
import { shortSha } from '../reviewFormat'

/** GitHub #308: a time left in short units: "3h 12m", "45m", "2d 3h", "<1m"; "now" once it is due. */
export function fmtLeft(ms: number): string {
  if (ms <= 0) return 'now'
  if (ms < 60_000) return '<1m'
  const minutes = Math.ceil(ms / 60_000)
  const days = Math.floor(minutes / 1440)
  const hours = Math.floor((minutes % 1440) / 60)
  const mins = minutes % 60
  if (days > 0) return hours > 0 ? `${days}d ${hours}h` : `${days}d`
  if (hours > 0) return mins > 0 ? `${hours}h ${mins}m` : `${hours}h`
  return `${mins}m`
}

/** GitHub #308: a wait as people say it: "4h", "90s", "1d 2h". */
export function fmtWait(seconds: number): string {
  if (seconds < 60) return `${seconds}s`
  return fmtLeft(seconds * 1000)
}

/** GitHub #308: "15:20" today, else "Tue 17 Dec, 15:20", in the viewer's time zone. */
export function fmtAt(iso: string, now: number): string {
  const at = new Date(iso)
  const today = new Date(now)
  return at.toDateString() === today.toDateString()
    ? at.toLocaleTimeString('en-GB', { hour: '2-digit', minute: '2-digit' })
    : at.toLocaleString('en-GB', { weekday: 'short', day: 'numeric', month: 'short', hour: '2-digit', minute: '2-digit' })
}

/** GitHub #308: a click starts the round: a live run on a pull request (the same check as "Review latest changes"). */
export function canReviewNow(run: ReviewRunSummaryDto): boolean {
  return run.subject.prNumber !== null && !FINISHED_STATUSES.includes(run.status)
}

/** GitHub #308: the timer button's tooltip, line by line. */
export function pendingRoundLines(pending: ReviewPendingRoundDto, now: number, canStart: boolean, refusal?: string | null): string[] {
  const left = Date.parse(pending.dueAt) - now
  const updates = pending.updatesSinceReview
  const heads = pending.reviewedHead ? `${shortSha(pending.reviewedHead)} → ${shortSha(pending.latestHead)}` : shortSha(pending.latestHead)
  const lastPush = pending.lastPushAt
    ? `, last push ${fmtLeft(now - Date.parse(pending.lastPushAt))} ago${pending.lastPushBy ? ` by ${pending.lastPushBy}` : ''}`
    : ''
  return [
    pending.paused
      ? 'Automatic rounds are paused: this round is refused when it falls due unless they resume first.'
      : `Waiting ${fmtWait(pending.debounceSeconds)} after the last push before reviewing again. Next round at ${fmtAt(pending.dueAt, now)} (${left > 0 ? `in ${fmtLeft(left)}` : 'starting now'}).`,
    `${updates} update${updates === 1 ? '' : 's'} since the last review (${heads})${lastPush}.`,
    ...(pending.maxDueAt ? [`Max wait reached at ${fmtAt(pending.maxDueAt, now)}.`] : []),
    refusal ?? (canStart ? 'Click to review the changes now.' : 'Ask the author or a maintainer to review now.'),
  ]
}
