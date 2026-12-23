import { expect, test } from 'vitest'
import { renderWithProviders, screen } from '../../../test/utils'
import { GatePanel } from './GatePanel'
import { decidedGateLook } from './gateRules'
import { HUGO, NOW, disputeReason, seededFinding, seededGate, seededRun } from './runStorySeed'

const run = seededRun(612)
test.each([['Approve', 'success'], ['AnotherRound', 'warning'], ['Close', 'gray']] as const)('%s has its own colour', (decision, color) => {
  renderWithProviders(<GatePanel run={run} gate={seededGate(run, { status: 'Done', decision, decidedBy: 'hmartin' })} findings={[]} viewer={HUGO}
    now={NOW} />)
  expect(screen.getByTestId('review-gate-decided-icon')).toHaveAttribute('data-color', color)
})

test('a disputes decision looks like its rulings', () => {
  const reason = (key: string, settled: string) => disputeReason(seededFinding(612, key), 'asmith', 'x', { settled })
  const look = (...settled: string[]) =>
    decidedGateLook(seededGate(run,
      { kind: 'DisputedFindings', decision: 'Approve', reasonDetails: settled.map((s, i) => reason(`F${i + 1}`, s)) })).color
  expect([look('kept'), look('upheld', 'kept'), look('upheld', 'dismissed')]).toEqual(['warning', 'active', 'success'])
})
