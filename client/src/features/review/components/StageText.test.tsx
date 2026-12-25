import { describe, expect, it } from 'vitest'
import { renderWithProviders, screen } from '../../../test/utils'
import { StageText } from './ReviewBadges'

// GitHub #90: a run parked on a gate names which gate, not a generic "Human gate".
describe('StageText', () => {
  it('names the open gate instead of the generic stage', () => {
    renderWithProviders(
      <StageText
        stage="HumanGate"
        openGate={{ id: 'g1', kind: 'MergeGate', nodeId: 'merge-gate', title: 'Merge gate', assignee: null, openedAt: '2026-11-30T00:00:00Z' }}
      />,
    )
    expect(screen.getByText('At merge gate')).toBeInTheDocument()
    expect(screen.queryByText('Human gate')).not.toBeInTheDocument()
  })

  it('keeps the stage label when no gate is open', () => {
    renderWithProviders(<StageText stage="HumanGate" openGate={null} />)
    expect(screen.getByText('Human gate')).toBeInTheDocument()
  })
})
