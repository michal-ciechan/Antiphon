import type { CardDto, ExternalIssueDto } from '../../api/boards'
import { cardNumber, matchesIdentifierQuery } from '../../shared/cardIdentifier'

/**
 * Board search over a card: its identifier, its linked tracker issue (GitHub `#183`), and its text.
 * Mirror of `server/Application/Interfaces/CardSearchTerms.cs`, so the local board filter and
 * `GET /api/cards/search` agree on what a query means.
 *
 * Reference forms name a card or an issue and match those EXACTLY — `183` never finds `CARD-1834`
 * or issue `#1830`:
 * - `183`, `#183` — card 183 and issue 183;
 * - `CARD-0183`, `card 183` — card 183 only;
 * - `GH-183`, `gh #183`, `issue 183`, `github issue 183` — issue 183 only;
 * - a pasted `https://…/issues/183` URL — the issue with that URL.
 * Every query, reference or not, also matches the text fields (title, description, alias, labels,
 * terminal reason, issue author) as a case-insensitive substring. Plain text additionally matches
 * the identifier, issue key and issue URL as substrings.
 */
export interface ParsedCardQuery {
  text: string
  /** True for reference forms: identifier/key/URL are matched exactly, never as substrings. */
  referenceOnly: boolean
  /** Card number for `183`, `#183`, `CARD-0183`. */
  cardNumber: number | null
  /** Whether a bare number may also name a foreign tracker identifier ending `-183`. */
  foreignSuffix: boolean
  /** Issue number for `183`, `#183`, `GH-183`, `issue 183`. */
  issueNumber: number | null
  /** Normalised (lower-case, no query/fragment/trailing slash) URL for a pasted URL. */
  issueUrl: string | null
}

const BARE_NUMBER = /^#?\s*([0-9]{1,9})$/
const CARD_FORM = /^card[-\s]?#?\s*([0-9]{1,9})$/i
const ISSUE_FORM = /^(?:gh|github|issue|gh\s+issue|github\s+issue)\s*[-:]?\s*#?\s*([0-9]{1,9})$/i
const URL_FORM = /^https?:\/\/\S+$/i

export function normalizeIssueUrl(url: string): string {
  return url.replace(/[?#].*$/, '').replace(/\/+$/, '').toLowerCase()
}

export function parseCardQuery(query: string): ParsedCardQuery {
  const text = query.trim()
  const base: ParsedCardQuery = {
    text, referenceOnly: false, cardNumber: null, foreignSuffix: false, issueNumber: null, issueUrl: null,
  }
  if (URL_FORM.test(text)) return { ...base, referenceOnly: true, issueUrl: normalizeIssueUrl(text) }

  let match = BARE_NUMBER.exec(text)
  if (match) {
    const n = Number(match[1])
    return { ...base, referenceOnly: true, cardNumber: n, foreignSuffix: true, issueNumber: n }
  }
  match = CARD_FORM.exec(text)
  if (match) return { ...base, referenceOnly: true, cardNumber: Number(match[1]) }
  match = ISSUE_FORM.exec(text)
  if (match) return { ...base, referenceOnly: true, issueNumber: Number(match[1]) }
  return base
}

/** The issue number of a linked tracker issue: key `#183` / `183`, else a `/issues/183` URL. */
export function issueNumberOf(issue: Pick<ExternalIssueDto, 'key' | 'url'>): number | null {
  const key = /^#?0*([0-9]{1,9})$/.exec(issue.key.trim())
  if (key) return Number(key[1])
  const url = /\/(?:issues|pull)\/([0-9]{1,9})\/?(?:[?#].*)?$/.exec(issue.url)
  return url ? Number(url[1]) : null
}

function identifierMatchesNumber(identifier: string, parsed: ParsedCardQuery): boolean {
  if (parsed.cardNumber === null) return false
  if (cardNumber(identifier) === parsed.cardNumber) return true
  if (!parsed.foreignSuffix) return false
  const foreign = /-([0-9]+)$/.exec(identifier)
  return !!foreign && foreign[1] === String(parsed.cardNumber)
}

function issueMatchesReference(issue: ExternalIssueDto | null | undefined, parsed: ParsedCardQuery): boolean {
  if (!issue) return false
  if (parsed.issueUrl !== null) return normalizeIssueUrl(issue.url) === parsed.issueUrl
  return parsed.issueNumber !== null && issueNumberOf(issue) === parsed.issueNumber
}

/** True when a reference-form query names this card's identifier or its linked issue exactly. */
export function isExactReference(card: Pick<CardDto, 'identifier' | 'externalIssue'>, query: string | ParsedCardQuery): boolean {
  const parsed = typeof query === 'string' ? parseCardQuery(query) : query
  if (!parsed.referenceOnly) return false
  return identifierMatchesNumber(card.identifier, parsed) || issueMatchesReference(card.externalIssue, parsed)
}

export function cardMatchesQuery(card: CardDto, query: string): boolean {
  const parsed = parseCardQuery(query)
  if (!parsed.text) return true
  if (isExactReference(card, parsed)) return true

  const needle = parsed.text.toLowerCase()
  const has = (value: string | null | undefined) => !!value && value.toLowerCase().includes(needle)
  const issue = card.externalIssue
  if (has(card.title) || has(card.description) || has(card.alias) || has(card.terminalReason)
    || card.labels.some(has) || has(issue?.author)) {
    return true
  }
  if (parsed.referenceOnly) return false
  return matchesIdentifierQuery(card.identifier, parsed.text) || has(issue?.key) || has(issue?.url)
}

/** True when a key event comes from somewhere the user is typing, so `/` must stay a character. */
export function isTypingTarget(target: EventTarget | null): boolean {
  if (typeof HTMLElement === 'undefined' || !(target instanceof HTMLElement)) return false
  const tag = target.tagName
  return tag === 'INPUT' || tag === 'TEXTAREA' || tag === 'SELECT' || target.isContentEditable
}

/**
 * The one card an Enter should open without picking from the list: exactly one distinct card
 * matched by identifier or issue reference. Null for text queries or ambiguous references.
 */
export function uniqueExactHit<T extends Pick<CardDto, 'id' | 'identifier' | 'externalIssue'>>(
  cards: readonly T[],
  query: string,
): T | null {
  const parsed = parseCardQuery(query)
  if (!parsed.referenceOnly) return null
  const hits = new Map<string, T>()
  for (const card of cards) if (isExactReference(card, parsed)) hits.set(card.id, card)
  return hits.size === 1 ? [...hits.values()][0] : null
}
