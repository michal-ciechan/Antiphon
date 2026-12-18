import type { ReviewSubjectDto } from '../../../api/reviewEngine'

/** GitHub #346: the author resolution's deciding value when no signal named anyone (the author stays the service account). */
export const AUTHOR_UNKNOWN = 'unknown'

/** GitHub #346: whether the subject's author was resolved (a service account opened it), resolved to a person or not. */
export function isResolvedAuthor(s: ReviewSubjectDto): boolean {
  return s.authorResolvedBy != null || s.openedByLogin !== s.authorLogin
}

/**
 * GitHub #346: what the author resolution read, one line each, for a tooltip: every person a signal named with its evidence, the
 * model's pick and confidence when it chose, and why something could not be read.
 */
export function resolvedAuthorDetails(s: ReviewSubjectDto): string[] {
  const lines: string[] = []
  if (s.openedByLogin !== s.authorLogin) lines.push(`Opened by @${s.openedByLogin}; the author was resolved by ${s.authorResolvedBy ?? 'an earlier rule'}.`)
  const r = s.authorResolution
  if (!r) {
    if (lines.length === 0 && s.authorResolvedBy) lines.push(`Resolved by ${s.authorResolvedBy}.`)
    return lines
  }
  for (const c of r.candidates) lines.push(`@${c.login} (${c.signal}): ${c.evidence}`)
  if (r.modelPick) {
    const confidence = r.modelConfidence != null ? `, confidence ${Math.round(r.modelConfidence * 100)}%` : ''
    lines.push(`The signals named more than one person; the model chose @${r.modelPick}${confidence}.`)
  }
  if (r.modelProblem) lines.push(`The signals named more than one person and no model chose (${r.modelProblem}); the first signal stands.`)
  if (r.commitsProblem) lines.push(`The commits could not be read: ${r.commitsProblem}`)
  if (r.by === AUTHOR_UNKNOWN) lines.push('No signal named the person behind it, so it stays with the team queue.')
  return lines
}
