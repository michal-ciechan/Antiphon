import type { ReviewHost, ReviewRunStatus } from '../../../api/reviewEngine'
import { repoWebUrl } from '../deck/deckLinks'
import { prRef, shortSha } from '../reviewFormat'

/** GitHub #286: what a `repo#number` reference needs to link to its pull request (or, with no PR, to the commit range). */
export interface PrRefTarget {
  /** owner/name (a bare name when the owner is unknown) */
  repo: string
  prNumber: number | null
  url?: string | null
  host?: ReviewHost | null
  title?: string | null
  authorLogin?: string | null
  baseRef?: string | null
  headRef?: string | null
  baseSha?: string | null
  headSha?: string | null
  isDraft?: boolean
}

export type PrState = 'open' | 'draft' | 'merged' | 'closed'

/** The repository's web root: from the subject's URL when it has one (GitHub Enterprise too), else github.com for an owner/name repo. */
function repoRoot(pr: PrRefTarget): string | null {
  if (pr.host === 'Local') return null
  if (pr.url) return repoWebUrl(pr.url).replace(/\/compare\/.*$/, '')
  return pr.repo.includes('/') ? `https://github.com/${pr.repo}` : null
}

/**
 * The code-host link for a reference: the pull request, or, for a pinned commit pair with no PR, the compare view of the range.
 * Null for a Local subject and for a repo without its owner (no URL can be built).
 */
export function prUrlOf(pr: PrRefTarget): string | null {
  if (pr.host === 'Local') return null
  if (pr.prNumber !== null) {
    if (pr.url) return pr.url
    const root = repoRoot(pr)
    return root ? `${root}/pull/${pr.prNumber}` : null
  }
  const root = repoRoot(pr)
  return root && pr.baseSha && pr.headSha ? `${root}/compare/${pr.baseSha}...${pr.headSha}` : null
}

/** The text a reference shows: `name#612` (`owner/name#612` when full), or `name base..head` for a commit pair with no PR. */
export function prRefText(pr: PrRefTarget, full = false): string {
  const text = full ? (pr.prNumber === null ? pr.repo : `${pr.repo}#${pr.prNumber}`) : prRef(pr)
  if (pr.prNumber === null && pr.baseSha && pr.headSha) return `${text} ${shortSha(pr.baseSha)}..${shortSha(pr.headSha)}`
  return text
}

/** For plain-text outputs (notifications, copy prompts): the reference with its full URL next to it. */
export function prRefPlain(pr: PrRefTarget, full = false): string {
  const url = prUrlOf(pr)
  return url ? `${prRefText(pr, full)} (${url})` : prRefText(pr, full)
}

/** The PR's state as the run last saw it: merged or closed from the run, draft from intake, open otherwise. */
export function prStateOf(status: ReviewRunStatus | null | undefined, isDraft: boolean | undefined): PrState {
  if (status === 'Merged') return 'merged'
  if (status === 'Closed') return 'closed'
  return isDraft ? 'draft' : 'open'
}
