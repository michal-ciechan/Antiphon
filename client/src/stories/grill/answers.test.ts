import { describe, expect, it } from 'vitest'
import { NO_ANSWERS, answersText } from './answers'
import { ALL_BUGS, bugKey } from './bugs'
import { TOPICS } from './topics'

describe('grill pack answers', () => {
  it('marks what was not answered instead of assuming the recommendation', () => {
    const text = answersText(TOPICS, NO_ANSWERS)
    expect(text.match(/Pick: not answered/g)).toHaveLength(TOPICS.length)
    expect(text).not.toContain('(as recommended)')
  })

  it('says whether a pick follows the recommendation, and carries replies and notes', () => {
    const [topic] = TOPICS
    const other = topic.options.find((o) => o.id !== topic.pick)!
    const text = answersText(TOPICS, { picks: { [topic.id]: other.id }, replies: { [topic.asks[0].id]: 'Yes' }, notes: { [topic.id]: ' Keep it short ' } })
    expect(text).toContain(`Pick: ${other.id}, ${other.name} (recommended was ${topic.pick})`)
    expect(text).toContain(`${topic.asks[0].q} **Yes**`)
    expect(text).toContain('Note: Keep it short\n')
  })

  it('lists every bug, and only the answered ones as decided', () => {
    const [first] = ALL_BUGS
    const text = answersText(TOPICS, { ...NO_ANSWERS, replies: { [bugKey(first)]: 'Fix it' } })
    expect(text).toContain(`- ${first.id}: **Fix it**. ${first.what}`)
    expect(text.match(/^- [\w-]+: not answered\./gm)).toHaveLength(ALL_BUGS.length - 1)
  })

  it('has unique ids and a recommendation that exists in every topic', () => {
    const ids = TOPICS.flatMap((t) => [t.id, ...t.asks.map((q) => q.id)]).concat(ALL_BUGS.map(bugKey))
    expect(new Set(ids).size).toBe(ids.length)
    for (const t of TOPICS) expect(t.options.map((o) => o.id)).toContain(t.pick)
  })
})
