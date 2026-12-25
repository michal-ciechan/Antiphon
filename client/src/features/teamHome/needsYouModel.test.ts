import { describe, expect, it } from 'vitest'
import type { AttentionItemDto } from '../../api/attention'
import type { NeedsMeItemDto } from '../../api/teamHome'
import { categoryOf, needsOf, parseOptions, waited } from './needsYouModel'

const item = (extra: Partial<NeedsMeItemDto>): NeedsMeItemDto => ({
  id: 'x', source: 'ReviewGate', kind: 'Code', title: 't', detail: null, link: '/', since: '2026-12-21T10:00:00Z', slaState: null,
    repo: null, team: null, owner: null,
  audience: 'me', actions: [], primaryAction: { kind: 'open', label: 'Open', method: null, url: '/', needsText: false, body: null,
    textField: null, choiceField: null, choices: null },
  ...extra,
})
const machine = (kind: AttentionItemDto['kind']) => ({ kind, title: kind, headline: '', evidence: '', sinceUtc: null,
  actions: [] }) as unknown as AttentionItemDto

describe('categoryOf', () => {
  it('splits by what the person has to do', () => {
    expect(categoryOf(item({}), 'me')).toBe('reviews')
    expect(categoryOf(item({ source: 'MyChange' }), 'me')).toBe('fixes')
    expect(categoryOf(item({ kind: 'Question' }), 'me')).toBe('questions')
    expect(categoryOf(item({ kind: 'Rollback' }), 'me')).toBe('decisions')
    expect(categoryOf(item({ audience: 'team' }), 'me')).toBe('team')
    expect(categoryOf(item({ kind: 'JobFailed' }), 'me')).toBe('machines')
    expect(categoryOf(item({ kind: 'Shipped' }), 'me')).toBe('info')
  })
})

describe('needsOf', () => {
  it('puts the longest wait first and keeps repairs, choices and news from the machines apart', () => {
    const needs = needsOf([item({ id: 'new', since: '2026-12-21T12:00:00Z' }), item({ id: 'old' })],
      [machine('DeadSession'), machine('CeilingHold'), machine('RecentFailure')], [], 'me')
    expect(needs.get('reviews')?.map((n) => n.id)).toEqual(['old', 'new'])
    expect(needs.get('machines')).toHaveLength(1)
    expect(needs.get('decisions')).toHaveLength(1)
    expect(needs.get('info')).toHaveLength(1)
  })
})

describe('parseOptions', () => {
  it('reads lettered or numbered lines and leaves the words around them', () => {
    expect(parseOptions('Which?\nA. One\nB) Two\n\nI recommend A.')).toEqual({
      words: 'Which?\nI recommend A.', options: [{ id: 'A', label: 'One' }, { id: 'B', label: 'Two' }],
    })
  })

  it('leaves text alone that only looks like a list', () => {
    expect(parseOptions('A. One thing only').options).toEqual([])
    expect(parseOptions('Version 2. B. is out').options).toEqual([])
  })

  it('takes a numbered list as options only after a question', () => {
    expect(parseOptions('Which branch?\n1. main\n2. release').options.map((o) => o.label)).toEqual(['main', 'release'])
    expect(parseOptions('Done so far:\n1. Read the job\n2. Ran the tests\nShould it also page somebody?').options).toEqual([])
  })

  it('offers no options from a question that was cut short', () => {
    expect(parseOptions('Which?\nA. One\nB. Tw…\n\nLast check:\nWaiting.').options).toEqual([])
  })
})

it('waited is short', () => {
  const now = Date.parse('2026-12-21T12:00:00Z')
  expect([waited('2026-12-21T11:48:00Z', now), waited('2026-12-20T12:00:00Z', now), waited('2026-12-18T12:00:00Z', now)]).toEqual(['12m',
    '24h', '3d'])
})
