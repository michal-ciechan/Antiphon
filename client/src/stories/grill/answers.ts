import { ALL_BUGS, bugKey } from './bugs'
import type { Topic } from './topics'

export interface Answers {
  /** The chosen option per topic: A, B, C, or 'none'. */
  picks: Record<string, string>
  /** The chosen answer per question id. */
  replies: Record<string, string>
  notes: Record<string, string>
}

const KEY = 'antiphon-review-grill'
export const NO_ANSWERS: Answers = { picks: {}, replies: {}, notes: {} }

/** Kept in this browser only. A browser that refuses storage just starts empty. */
export function loadAnswers(): Answers {
  try {
    const saved = JSON.parse(localStorage.getItem(KEY) ?? 'null') as Partial<Answers> | null
    return { picks: saved?.picks ?? {}, replies: saved?.replies ?? {}, notes: saved?.notes ?? {} }
  } catch {
    return NO_ANSWERS
  }
}

export function saveAnswers(a: Answers): void {
  try {
    localStorage.setItem(KEY, JSON.stringify(a))
  } catch {
    // Nothing to do: the answers stay on the page until it is closed.
  }
}

/** The answers as text to paste to an agent. What was left open says what the pack recommends, so silence is not read as a yes. */
export function answersText(topics: Topic[], a: Answers): string {
  const lines = ['# Review UX grill: my answers', '']
  for (const t of topics) {
    const pick = a.picks[t.id]
    const option = t.options.find((o) => o.id === pick)
    lines.push(`## ${t.question}`)
    if (option) lines.push(`- Pick: ${option.id}, ${option.name}${option.id === t.pick ? ' (as recommended)' : ` (recommended was ${t.pick})`}`)
    else if (pick === 'none') lines.push('- Pick: none of these')
    else lines.push(`- Pick: not answered (recommended: ${t.pick}, ${t.options.find((o) => o.id === t.pick)?.name})`)
    for (const q of t.asks) lines.push(`- ${q.q} ${a.replies[q.id] ? `**${a.replies[q.id]}**` : `not answered (suggested: ${q.mine})`}`)
    if (a.notes[t.id]?.trim()) lines.push(`- Note: ${a.notes[t.id].trim()}`)
    lines.push('')
  }
  lines.push('## Bugs to fix')
  for (const b of ALL_BUGS) lines.push(`- ${b.id}: ${a.replies[bugKey(b)] ? `**${a.replies[bugKey(b)]}**` : 'not answered'}. ${b.what} (${b.where})`)
  lines.push('')
  return lines.join('\n')
}
