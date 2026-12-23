import type { ReviewSyncIssueDto } from '../../../api/reviewEngine'

/** GitHub #363: what fixes a permission problem on the code host. */
export const SYNC_PERMISSION_FIX = 'Grant the reviewer account write access to this repository.'

/** GitHub #363/#356: `Rejected`, `NoAccess` or a message about permissions is fixed by granting write access. */
export function isPermissionIssue(issue: ReviewSyncIssueDto): boolean {
  return issue.kind === 'Rejected' || issue.kind === 'NoAccess' || /permission/i.test(issue.message ?? '')
}

/** A NoAccess skip: the reply posted, the resolve was not attempted, and the event is Synced. A note, not a failure. */
export function isNoAccessNote(issue: ReviewSyncIssueDto): boolean {
  return issue.kind === 'NoAccess'
}

function reason(issue: ReviewSyncIssueDto): string {
  return issue.message?.trim() || (issue.kind ? `${issue.kind} (no message recorded)` : 'no reason recorded')
}

/**
 * The operation and the reason: "Reply posted; the thread could not be resolved: <message>" or
 * "<replyPrefix>: <message>". `replyPrefix` is "Reply not posted" in a tooltip and "The reply was not posted" in the alert.
 * A note (null operation) is its message.
 */
export function syncIssueSummary(issue: ReviewSyncIssueDto, replyPrefix = 'Reply not posted'): string {
  if (issue.operation === 'resolve') return `Reply posted; the thread could not be resolved: ${reason(issue)}`
  if (issue.operation === 'reply') return `${replyPrefix}: ${reason(issue)}`
  return reason(issue)
}

function at(iso: string): string {
  const d = new Date(iso)
  return Number.isNaN(d.getTime()) ? iso : d.toLocaleString()
}

/** "Rejected · attempt 2 · last tried <time> · next try <time>", omitting what is unknown. */
export function syncIssueAttempts(issue: ReviewSyncIssueDto): string {
  return [
    issue.kind,
    issue.attempts > 0 ? `${issue.attempts} attempt${issue.attempts === 1 ? '' : 's'}` : null,
    issue.attemptedAt ? `last tried ${at(issue.attemptedAt)}` : null,
    issue.nextAttemptAt ? `next try ${at(issue.nextAttemptAt)}` : null,
  ]
    .filter(Boolean)
    .join(' · ')
}
