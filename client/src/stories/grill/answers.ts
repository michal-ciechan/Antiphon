import type { AnswerStore, Kept, KeptAnswers } from '../keptAnswers'
import { ALL_BUGS, bugKey } from './bugs'
import type { Topic } from './topics'

export interface Answers extends Kept {
  /** The chosen option per topic: A, B, C, or 'none'. */
  picks: Record<string, string>
  /** The chosen answer per question id. */
  replies: Record<string, string>
  notes: Record<string, string>
}

export const NO_ANSWERS: Answers = { picks: {}, replies: {}, notes: {} }

/** All answers are one entry, called `all`. */
export const GRILL: AnswerStore<Answers> = {
  name: 'review-grill',
  key: 'antiphon-review-grill',
  upgrade: (saved) => ('picks' in (saved as object) ? { all: { ...NO_ANSWERS, ...(saved as Answers) } } : (saved as KeptAnswers<Answers>)),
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
