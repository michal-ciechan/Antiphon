import type { DeckFile, DeckPr, DeckRef } from './deckApi'

/** The repository's web root from a PR URL (`https://host/owner/repo/pull/7` gives `https://host/owner/repo`). */
export function repoWebUrl(prUrl: string): string {
  return prUrl.replace(/\/pull\/\d+\/?$/, '')
}

/**
 * GitHub #221: a file:line reference as a code-host deep link with no network call. A line inside the diff goes to the PR's Files tab
 * at the file's anchor (`diff-<sha256 of path>`) and the new-side line (`R12`); any other line goes to the file at the head SHA (`#L12`).
 * Null when the deck has no PR URL.
 */
export function deckRefUrl(pr: DeckPr, files: ReadonlyMap<string, DeckFile>, ref: DeckRef): string | null {
  if (!pr.url) return null
  const file = files.get(ref.path)
  if (ref.inDiff && file) return `${pr.url}/files#${file.anchor}R${ref.line}`
  const path = ref.path.split('/').map(encodeURIComponent).join('/')
  return `${repoWebUrl(pr.url)}/blob/${pr.headSha}/${path}#L${ref.line}`
}

/** A changed file's place on the PR's Files tab. */
export function deckFileUrl(pr: DeckPr, file: DeckFile): string | null {
  return pr.url ? `${pr.url}/files#${file.anchor}` : null
}
