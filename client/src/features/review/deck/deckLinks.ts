import type { DeckFile, DeckPr, DeckRef } from './deckApi'

/** The repository's web root from a PR URL (`https://host/owner/repo/pull/7` gives `https://host/owner/repo`). */
export function repoWebUrl(prUrl: string): string {
  return prUrl.replace(/\/pull\/\d+\/?$/, '')
}

/** GitHub #219: the key of a file in a deck's file map: `repo:path` in a deck over several pull requests, else the path. */
export function deckFileKey(path: string, repo?: string | null): string {
  return repo ? `${repo.toLowerCase()}:${path}` : path
}

/**
 * GitHub #219: the pull request a reference belongs to: in a deck over several (`prs`), the one of the reference's repo, at the head SHA
 * the deck pinned; otherwise the deck's own PR.
 */
export function deckPrFor(pr: DeckPr, repo: string | null | undefined, prs?: readonly DeckPr[] | null): DeckPr {
  if (!repo || !prs?.length) return pr
  return prs.find((p) => p.repo.toLowerCase() === repo.toLowerCase()) ?? pr
}

/**
 * GitHub #221: a file:line reference as a code-host deep link with no network call. A line inside the diff goes to the PR's Files tab
 * at the file's anchor (`diff-<sha256 of path>`) and the new-side line (`R12`); any other line goes to the file at the head SHA (`#L12`).
 * Null when the deck has no PR URL. GitHub #219: a reference with a repo resolves in that repo's pull request, at its pinned head.
 */
export function deckRefUrl(pr: DeckPr, files: ReadonlyMap<string, DeckFile>, ref: DeckRef, prs?: readonly DeckPr[] | null): string | null {
  const target = deckPrFor(pr, ref.repo, prs)
  if (!target.url) return null
  const file = files.get(deckFileKey(ref.path, ref.repo)) ?? (ref.repo ? undefined : files.get(ref.path))
  if (ref.inDiff && file) return `${target.url}/files#${file.anchor}R${ref.line}`
  const path = ref.path.split('/').map(encodeURIComponent).join('/')
  return `${repoWebUrl(target.url)}/blob/${target.headSha}/${path}#L${ref.line}`
}

/** A changed file's place on the PR's Files tab (GitHub #219: its own repo's PR in a deck over several). */
export function deckFileUrl(pr: DeckPr, file: DeckFile, prs?: readonly DeckPr[] | null): string | null {
  const target = deckPrFor(pr, file.repo, prs)
  return target.url ? `${target.url}/files#${file.anchor}` : null
}
