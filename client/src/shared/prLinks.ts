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

/** CARD-2537: an https URL's origin (host kept, user info dropped) and its path segments, or null for any other or unparsable URL. */
function httpsPath(url: string | null | undefined): { origin: string; segments: string[] } | null {
  if (!url) return null
  let parsed: URL
  try {
    parsed = new URL(url)
  } catch {
    return null
  }
  if (parsed.protocol !== 'https:') return null
  const segments = parsed.pathname.replace(/\/$/, '').split('/').slice(1)
  return segments.some((p) => p === '') ? null : { origin: parsed.origin, segments }
}

/**
 * The repository's web page and the host's root from a PR URL (`https://host/owner/repo/pull/7`), or null. CARD-2537: only an https URL
 * whose path is exactly `/<owner>/<name>/pull/<n>`; both are rebuilt from the parsed URL.
 */
export function prUrlParts(prUrl: string | null | undefined): { origin: string; repoWeb: string } | null {
  const u = httpsPath(prUrl)
  if (!u || u.segments.length !== 4 || u.segments[2] !== 'pull' || !/^\d+$/.test(u.segments[3])) return null
  return { origin: u.origin, repoWeb: `${u.origin}/${u.segments[0]}/${u.segments[1]}` }
}

/**
 * CARD-2537: the link a pull request reference may use. A given URL counts only when it is https and its path is exactly
 * `/<owner>/<name>/pull/<number>` naming this repo (any case; a bare-name repo matches the name, an empty repo any but only with a
 * number) and number, or, without a number, `/<owner>/<name>` or below it. It is rebuilt from the parsed URL (no query, fragment or user info; a GitHub
 * Enterprise host is kept). Any other given URL becomes the github.com link of an owner/name repo, else null. No URL stays null.
 */
export function checkedPrUrl(repo: string, number: number | null | undefined, url: string | null | undefined): string | null {
  if (!url) return null
  const parts = repo ? repo.split('/') : []
  const u = httpsPath(url)
  if (u && parts.length <= 2 && u.segments.length >= 2) {
    const [owner, name] = u.segments
    const same = (a: string, b: string) => a.toLowerCase() === b.toLowerCase()
    const repoMatches =
      parts.length === 2 ? same(owner, parts[0]) && same(name, parts[1]) : parts.length === 1 ? same(name, parts[0]) : number != null
    if (repoMatches && number == null) return `${u.origin}/${u.segments.join('/')}`
    if (repoMatches && u.segments.length === 4 && u.segments[2] === 'pull' && u.segments[3] === String(number))
      return `${u.origin}/${owner}/${name}/pull/${number}`
  }
  if (parts.length !== 2 || !parts[0] || !parts[1]) return null
  return number == null ? `https://github.com/${repo}` : `https://github.com/${repo}/pull/${number}`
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
