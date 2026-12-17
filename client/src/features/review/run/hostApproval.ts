import type { ReviewHostApprovalNote } from '../../../api/reviewEngine'
import { shortSha } from '../reviewFormat'

/** GitHub #334: the approval on the code host decided the gate (it was not only shown, and was not dismissed since). */
export function hostApprovalDecides(note: ReviewHostApprovalNote | null | undefined): boolean {
  return !!note && (note.action === 'approved' || note.action === 'carried') && !note.dismissedAt
}

/** GitHub #334: an approval on GitHub a gate saw, in a line: who, at which head, the commits since, and a dismissal. */
export function hostApprovalText(note: ReviewHostApprovalNote): string {
  const decided = note.action === 'approved' || note.action === 'carried'
  let text = `${decided ? 'Approved' : 'Already approved'} on GitHub by @${note.login}`
  if (note.commitSha) text += ` at ${shortSha(note.commitSha)}`
  const since = note.commitsSince ?? 0
  if (since > 0) {
    const commits = since === 1 ? '1 commit' : `${since} commits`
    text += note.action === 'carried' ? ` · ${commits} since, no open finding in them` : note.action === 'older' ? ` · ${commits} since, with open findings` : ` · ${commits} since`
  } else if (note.action === 'older') {
    text += ' · not the reviewed head'
  }
  if (!decided) text += ' · shown only, the gate still needs a decision'
  if (note.dismissedAt) text += ' · review dismissed since'
  return text
}
