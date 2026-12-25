import { describe, expect, it } from 'vitest'
import type { ReviewFindingDto } from '../../../../api/reviewEngine'
import { seededFindings, seededGate, seededRun } from '../runStorySeed'
import { REFUND_FINDINGS } from './findingStorySeed'
import { groupByMeaning } from './meaningGroups'
import { approveProblem, dropResponses, gateRequest, listedDisputes, summarise, type Rulings } from './rulings'

const all = REFUND_FINDINGS
const id = (key: string) => all.find((f) => f.key === key)!.id
const none = new Set<string>()
const keys = (list: ReviewFindingDto[]) => list.map((f) => f.key)

describe('rulings on findings', () => {
  it('needs a ruling only on blockers: an open dispute about a smaller finding does not hold the approval', () => {
    expect(keys(summarise(all, {}).missing)).toEqual(['F1'])
    expect(approveProblem(summarise(all, {}))).toBe('Rule on F1 first.')
    expect(approveProblem(summarise(all, { [id('F1')]: { verdict: 'drop', reason: 'ByDesign' } }))).toBeNull()
    expect(approveProblem(summarise(all, { [id('F1')]: { verdict: 'fix' } }))).toBe('You asked for F1 to be fixed.')
  })

  it('goes by what the server says stops the merge, not by severity', () => {
    const said = all.map((f) => ({ ...f, blocksMerge: f.key === 'F3' }))
    const sum = summarise(said, {})
    expect(keys(sum.missing)).toEqual(['F3'])
    expect(keys(sum.left)).toContain('F1')
    expect(keys(groupByMeaning(said).groups[0].items)).toEqual(['F3'])
    // "Not a blocker" is about severity: letting a major go is a dismissal, whatever it stops.
    expect(dropResponses(said, { [id('F3')]: { verdict: 'drop' } }, none)[0].action).toBe('Dismiss')
  })

  it('records what was let go with its reason, and a blocker as not a blocker', () => {
    const rulings: Rulings = { [id('F1')]: { verdict: 'drop', reason: 'AcceptedRisk', text: 'One merchant until January' },
      [id('F6')]: { verdict: 'drop' }, [id('F3')]: { verdict: 'fix' } }
    expect(dropResponses(all, rulings, none)).toEqual([
      { findingId: id('F1'), action: 'NotABlocker', reasonCategory: 'AcceptedRisk', text: 'One merchant until January' },
      { findingId: id('F6'), action: 'Dismiss', reasonCategory: 'AcceptedRisk', text: 'Accepted risk.', scope: 'Instance' },
    ])
  })

  it('names what must be fixed when it is sent back', () => {
    const rulings: Rulings = { [id('F1')]: { verdict: 'fix' }, [id('F3')]: { verdict: 'fix' } }
    expect(gateRequest('AnotherRound', ' Check the lock. ', all, rulings, none)).toEqual({ decision: 'AnotherRound',
      steerPrompt: 'Must be fixed: F1, F3. Check the lock.' })
    expect(gateRequest('Approve', 'x', all, {}, none)).toEqual({ decision: 'Approve' })
  })

  it('settles listed disputes in the decision itself, not as replies', () => {
    const gate = { ...seededGate(seededRun(612)), kind: 'DisputedFindings' as const, reasonDetails: undefined }
    const listed = listedDisputes(gate, all)
    expect([...listed].sort()).toEqual(['F3', 'F5'])
    const rulings: Rulings = { [id('F3')]: { verdict: 'drop' }, [id('F5')]: { verdict: 'fix' } }
    expect(dropResponses(all, rulings, listed)).toEqual([])
    expect(gateRequest('AnotherRound', '', all, rulings, listed)).toEqual({ decision: 'AnotherRound',
      findings: { F3: 'Approve', F5: 'AnotherRound' } })
    expect(gateRequest('Close', '', all, rulings, listed)).toEqual({ decision: 'Close' })
  })
})

describe('findings by meaning', () => {
  it('puts every finding in exactly one place', () => {
    const { groups, answered } = groupByMeaning(all)
    expect(Object.fromEntries(groups.map((g) => [g.key, keys(g.items)]))).toEqual({ must: ['F1'], call: ['F3', 'F5', 'F6', 'F7'],
      info: ['F9', 'F8'] })
    expect(keys(answered).sort()).toEqual(['F10', 'F2', 'F4'])
  })

  it('keeps a blocker in sight until it is fixed, even when the author will fix it', () => {
    const { groups } = groupByMeaning(seededFindings(612).map((f) => (f.key === 'F1' ? { ...f, status: 'WillFix' as const } : f)))
    expect(keys(groups[0].items)).toEqual(['F1'])
  })
})
