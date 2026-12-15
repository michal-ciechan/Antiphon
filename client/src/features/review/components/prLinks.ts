import type { ReviewHost, ReviewRunStatus } from '../../../api/reviewEngine'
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

/**
 * CARD-2520 Review 5f88ef92 D-1: the stored subject URL, parsed, when it is https and its path is this repo (`/<owner>/<name>`, any
 * case), with what follows it. Null for any other scheme, an unparsable URL, or a path that names another repo; a bare-name repo never
 * matches. The host is kept as given, so a GitHub Enterprise host keeps working.
 */
function checkedRepoUrl(pr: PrRefTarget): { root: string; rest: string[] } | null {
  if (!pr.url || !pr.repo.includes('/')) return null
  let parsed: URL
  try {
    parsed = new URL(pr.url)
  } catch {
    return null
  }
  if (parsed.protocol !== 'https:') return null
  const segments = parsed.pathname.split('/').filter((p) => p !== '')
  const repo = pr.repo.split('/')
  if (repo.length !== 2 || segments.length < 2) return null
  let owner: string
  let name: string
  try {
    owner = decodeURIComponent(segments[0])
    name = decodeURIComponent(segments[1])
  } catch {
    return null
  }
  if (owner.toLowerCase() !== repo[0].toLowerCase() || name.toLowerCase() !== repo[1].toLowerCase()) return null
  return { root: `${parsed.origin}/${segments[0]}/${segments[1]}`, rest: segments.slice(2) }
}

/** The repository's web root: from the checked subject URL when it has one (GitHub Enterprise too), else github.com for an owner/name repo. */
function repoRoot(pr: PrRefTarget): string | null {
  if (pr.host === 'Local') return null
  const checked = checkedRepoUrl(pr)
  if (checked) return checked.root
  return pr.repo.includes('/') ? `https://github.com/${pr.repo}` : null
}

/**
 * The code-host link for a reference: the pull request, or, for a pinned commit pair with no PR, the compare view of the range.
 * Null for a Local subject and for a repo without its owner (no URL can be built). The stored URL is used only when it is https and
 * names this repo's pull request (D-1); any other stored URL is ignored and the github.com link rebuilt.
 */
export function prUrlOf(pr: PrRefTarget): string | null {
  if (pr.host === 'Local') return null
  if (pr.prNumber !== null) {
    const checked = checkedRepoUrl(pr)
    if (checked && checked.rest.length === 2 && checked.rest[0] === 'pull' && checked.rest[1] === String(pr.prNumber))
      return `${checked.root}/pull/${pr.prNumber}`
    return pr.repo.includes('/') ? `https://github.com/${pr.repo}/pull/${pr.prNumber}` : null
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
