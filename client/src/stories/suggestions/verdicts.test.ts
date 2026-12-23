import { beforeEach, describe, expect, it } from 'vitest'
import { SUGGESTIONS, type Suggestion } from './registry'
import { decisionsText, loadDecisions, saveDecision, voteBody, voteIssueUrl } from './verdicts'

const list = [
  { id: 'a', title: 'Menu', area: 'Menu', asked: '', changed: [], stories: [] },
  { id: 'b', title: 'List', area: 'Review list', asked: '', changed: [], stories: [] },
] satisfies Suggestion[]

describe('suggestion verdicts', () => {
  beforeEach(() => localStorage.clear())

  it('keeps other answers when one is saved, and names what was not answered', () => {
    saveDecision('a', { verdict: 'use' })
    saveDecision('c', { verdict: 'keep' })
    expect(loadDecisions()).toEqual({ a: { verdict: 'use' }, c: { verdict: 'keep' } })
    const text = decisionsText(list, { a: { verdict: 'change', note: ' smaller ' } })
    expect(text).toContain('- a (Menu): **Change it**. smaller\n')
    expect(text).toContain('- b (List): not answered\n')
  })

  it('writes a vote people can read and a block a script can parse', () => {
    const votes = [{ id: 'a', pick: 'after' as const, first: 'before' as const, useful: ['cost'], note: 'say "hi"' }]
    const body = voteBody(votes, list)
    expect(body).toContain('- **Menu**: the new version (useful: cost; say "hi")')
    expect(JSON.parse(/```json ux-votes\n(.*)\n```/.exec(body)![1])).toEqual(votes)
    expect(new URL(voteIssueUrl(votes, list)).searchParams.get('body')).toBe(body)
  })
})

describe('the registered suggestions', () => {
  it('have unique ids that a Storybook address can carry', () => {
    const ids = SUGGESTIONS.map((s) => s.id)
    expect(new Set(ids).size).toBe(ids.length)
    for (const id of ids) expect(id).toMatch(/^[a-z0-9-]+$/)
  })

  it('name a partner that exists where a screen needs one', () => {
    const ids = SUGGESTIONS.map((s) => s.id)
    for (const s of SUGGESTIONS) for (const story of s.stories) if (story.with) expect(ids).toContain(story.with)
  })

  it('each say what changed and show at least one screen', () => {
    for (const s of SUGGESTIONS) expect([s.id, s.changed.length > 0, s.stories.length > 0]).toEqual([s.id, true, true])
  })
})
