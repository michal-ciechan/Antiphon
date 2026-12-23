import { expect, test } from 'vitest'
import { SuggestionContext, type SuggestionSet } from '../../../shared/suggestions'
import { renderWithProviders, screen } from '../../../test/utils'
import { GatePanel } from './GatePanel'
import { decidedGateLook } from './gateRules'
import { HUGO, NOW, disputeReason, seededFinding, seededGate, seededRun } from './runStorySeed'

const run = seededRun(612)
const show = (decision: 'Approve' | 'AnotherRound' | 'Close', on: SuggestionSet) =>
  renderWithProviders(
    <SuggestionContext.Provider value={on}>
      <GatePanel run={run} gate={seededGate(run, { status: 'Done', decision, decidedBy: 'hmartin' })} findings={[]} viewer={HUGO}
        now={NOW} />
    </SuggestionContext.Provider>,
  )

test.each([['Approve', 'success'], ['AnotherRound', 'warning'], ['Close', 'gray']] as const)('%s has its own colour', (decision, color) => {
  show(decision, 'all')
  expect(screen.getByTestId('review-gate-decided-icon')).toHaveAttribute('data-color', color)
})

test('nothing changes while the suggestion is off', () => {
  show('Close', new Set())
  expect(screen.queryByTestId('review-gate-decided-icon')).not.toBeInTheDocument()
})

test('a disputes decision looks like its rulings', () => {
  const reason = (key: string, settled: string) => disputeReason(seededFinding(612, key), 'asmith', 'x', { settled })
  const look = (...settled: string[]) =>
    decidedGateLook(seededGate(run,
      { kind: 'DisputedFindings', decision: 'Approve', reasonDetails: settled.map((s, i) => reason(`F${i + 1}`, s)) })).color
  expect([look('kept'), look('upheld', 'kept'), look('upheld', 'dismissed')]).toEqual(['warning', 'active', 'success'])
})
