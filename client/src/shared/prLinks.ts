/**
 * GitHub #286: pull request references (`repo#12`) as text, links and Markdown. The PrRef component renders them; these helpers serve
 * plain-text outputs (copy prompts, notifications) and free text (finding bodies).
 */

/** The state a PR reference's hover card shows. */
export type PrState = 'open' | 'draft' | 'merged' | 'closed'

/** `name#12` (short: the repo's name only) or `owner/name#12`; the repo alone without a number. */
export function prLabel(repo: string, number: number | null | undefined, short = true): string {
  const name = short ? (repo.split('/').pop() ?? repo) : repo
  return number == null ? name : `${name}#${number}`
}

/** For plain-text outputs: `owner/name#12 (https://…/pull/12)`, or the bare reference without a link. */
export function prPlainText(repo: string, number: number | null | undefined, url: string | null | undefined): string {
  const label = prLabel(repo, number, false)
  return url ? `${label} (${url})` : label
}

/** For Markdown outputs: `[owner/name#12](https://…/pull/12)`, or the bare reference without a link. */
export function prMarkdown(repo: string, number: number | null | undefined, url: string | null | undefined): string {
  const label = prLabel(repo, number, false)
  return url ? `[${label}](${url})` : label
}

/** A run's PR state for the hover card: merged or closed from the run, else draft or open from the PR. */
export function prStateOf(status: string, isDraft?: boolean | null): PrState {
  if (status === 'Merged') return 'merged'
  if (status === 'Closed') return 'closed'
  return isDraft ? 'draft' : 'open'
}

/** The repository's web page and the host's root from a PR URL (`https://host/owner/repo/pull/7`), or null. */
export function prUrlParts(prUrl: string | null | undefined): { origin: string; repoWeb: string } | null {
  const m = /^(https?:\/\/[^/]+)((?:\/[^/]+)*?\/[^/]+\/[^/]+)\/pull\/\d+\/?(?:[?#].*)?$/.exec(prUrl ?? '')
  return m ? { origin: m[1], repoWeb: m[1] + m[2] } : null
}

// Code (fenced or inline), links, autolinks and HTML stay as they are; references are linked in the text between them.
const SKIP = /(```[\s\S]*?```|~~~[\s\S]*?~~~|`[^`\n]*`|!?\[[^\]\n]*\]\([^)\n]*\)|<[^>\n]+>|https?:\/\/\S+)/g
const REF = /(^|[\s(,;])((?:([A-Za-z0-9][\w.-]*)\/([\w.-]+))?#(\d+))(?=$|[\s).,;:!?])/gm

/**
 * GitHub #286: in Markdown text, `owner/name#12` and a bare `#12` (a pull request of the current one's repo) become links, resolved
 * against the current pull request's URL (its host and repo). Without that URL the text is returned unchanged. Code, existing links,
 * URLs and HTML are left alone, and so is a `#12` that is not a word of its own (`a#12`, `&#12;`).
 */
export function linkifyPrRefs(markdown: string, prUrl: string | null | undefined): string {
  const parts = prUrlParts(prUrl)
  if (!parts || !markdown) return markdown
  return markdown
    .split(SKIP)
    .map((chunk, i) =>
      i % 2 === 1
        ? chunk
        : chunk.replace(REF, (_all, lead: string, ref: string, owner: string | undefined, name: string | undefined, number: string) => {
            const repoWeb = owner && name ? `${parts.origin}/${owner}/${name}` : parts.repoWeb
            return `${lead}[${ref}](${repoWeb}/pull/${number})`
          }),
    )
    .join('')
}

/** CARD-2537 red scaffold: the given URL as it is (master's behaviour); the check lands with the fix. */
export function checkedPrUrl(_repo: string, _number: number | null | undefined, url: string | null | undefined): string | null {
  return url || null
}
