import type { Suggestion } from './registry'

export const VERDICTS = { use: 'Use it', change: 'Change it', keep: 'Keep today’s' } as const
export type Verdict = keyof typeof VERDICTS
export interface Decision {
  verdict?: Verdict
  note?: string
}
export type Decisions = Record<string, Decision>

const KEY = 'antiphon-suggestions'

export function loadDecisions(): Decisions {
  try {
    return (JSON.parse(localStorage.getItem(KEY) ?? 'null') as Decisions | null) ?? {}
  } catch {
    return {}
  }
}

/** Kept in this browser only. Reads first, so two open stories do not wipe each other's answers. */
export function saveDecision(id: string, decision: Decision): Decisions {
  const all = { ...loadDecisions(), [id]: decision }
  try {
    localStorage.setItem(KEY, JSON.stringify(all))
  } catch {
    // The answer stays on the page until it is closed.
  }
  return all
}

/** The final review as text to paste to an agent. An unanswered suggestion is named as such, never read as a yes. */
export function decisionsText(list: Suggestion[], decisions: Decisions): string {
  const line = (s: Suggestion) => {
    const d = decisions[s.id]
    return `- ${s.id} (${s.title}): ${d?.verdict ? `**${VERDICTS[d.verdict]}**` : 'not answered'}${d?.note?.trim() ? `. ${d.note.trim()}` : ''}`
  }
  return ['# Suggestions: my final review', '', ...list.map(line), ''].join('\n')
}

// --- Votes: other people's picks, sent back as a GitHub issue -----------------------------------------------------------------------

export type Pick = 'before' | 'after' | 'same'
export interface Vote {
  id: string
  pick: Pick
  /** Which version was shown first: people lean towards the first one, so the tally can check for that. */
  first: 'before' | 'after'
  useful?: string[]
  useless?: string[]
  note?: string
}

export const VOTE_REPO = 'michal-ciechan/Antiphon'
export const VOTE_LABEL = 'ux-vote'

/** The issue body. The JSON block is what `scripts/antiphon ux-votes` reads; the lines above it are for people. */
export function voteBody(votes: Vote[], list: Suggestion[]): string {
  const said = { before: 'today’s version', after: 'the new version', same: 'no preference' }
  const lines = votes.map((v) => {
    const title = list.find((s) => s.id === v.id)?.title ?? v.id
    const parts = [v.useful?.length && `useful: ${v.useful.join(', ')}`, v.useless?.length && `not needed: ${v.useless.join(', ')}`, v.note].filter(Boolean)
    return `- **${title}**: ${said[v.pick]}${parts.length ? ` (${parts.join('; ')})` : ''}`
  })
  return [...lines, '', '```json ux-votes', JSON.stringify(votes), '```', ''].join('\n')
}

export function voteIssueUrl(votes: Vote[], list: Suggestion[]): string {
  const query = new URLSearchParams({ title: `UX vote: ${votes.length} screen${votes.length === 1 ? '' : 's'}`, labels: VOTE_LABEL, body: voteBody(votes, list) })
  return `https://github.com/${VOTE_REPO}/issues/new?${query}`
}
