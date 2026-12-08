/**
 * GitHub #202: links to a check's detail page, `/review-checks/{id}?run={runId}`. The same page a PR comment's check link opens
 * (the server's `ReviewRunUrl.CheckUrl`), so a link pasted into a PR or chat shows the same view (after sign-in when sign-in is on).
 */

export const CHECK_ROUTE = '/review-checks/:checkId'

/** The check page's path on this site; with a run, the page also shows why that run selected the check and its result. */
export function checkPagePath(checkId: string, runId?: string | null): string {
  return `/review-checks/${encodeURIComponent(checkId)}${runId ? `?run=${encodeURIComponent(runId)}` : ''}`
}

/** One piece of a text that names checks: plain text, or a check id to link. */
export type CheckTextPart = { text: string } | { checkId: string }

/** The reasons a gate gives that name a check (as the server writes them in `NeedsHumanApproval`). */
const CHECK_REASON = /^((?:high-severity )?check )([^\s()]+)( (?:requires a human|was marked unverified\b.*))$/s

/**
 * A gate reason split so the check it names can be a link: `check DATA_CHECK requires a human` and `high-severity check X was marked
 * unverified (...)`. Any other text is one plain part.
 */
export function splitCheckReason(reason: string): CheckTextPart[] {
  const match = CHECK_REASON.exec(reason)
  if (!match) return [{ text: reason }]
  return [{ text: match[1] }, { checkId: match[2] }, { text: match[3] }]
}
