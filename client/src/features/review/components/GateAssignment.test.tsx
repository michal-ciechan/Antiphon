import { describe, expect, it } from 'vitest'
import { renderWithProviders, screen, within } from '../../../test/utils'
import { createSeed } from '../fake/seed'
import { RunHeader } from '../run/RunHeader'
import { fmtWorkingLong, fmtWorkingShort, gateStatusAddsInfo, slaTooltip } from '../reviewFormat'
import { GateAssignment } from './GateAssignment'

// GitHub #287: the assignment is said once wherever an assignee and a gate status appear together, working time reads in
// short units, and the run header highlights the team its open gate waits on among the owners.
describe('GH287 gate assignment and working time', () => {
  it('GH287_status_badge_shows_only_when_it_says_more_than_the_person_chip', () => {
    expect(gateStatusAddsInfo('Unassigned', null)).toBe(false)
    expect(gateStatusAddsInfo('Assigned', 'hmartin')).toBe(false)
    expect(gateStatusAddsInfo('InProgress', 'hmartin')).toBe(true)
    expect(gateStatusAddsInfo('Done', 'hmartin')).toBe(true)
    expect(gateStatusAddsInfo('Assigned', null)).toBe(true)
    expect(gateStatusAddsInfo('Unassigned', 'hmartin')).toBe(true)
  })

  it('GH287_unassigned_reads_once', () => {
    renderWithProviders(<GateAssignment login={null} displayName={null} status="Unassigned" />)
    expect(screen.getAllByText(/^unassigned$/i)).toHaveLength(1)
  })

  it('GH287_assigned_shows_the_person_and_no_assigned_badge', () => {
    renderWithProviders(<GateAssignment login="hmartin" displayName="H Martin" status="Assigned" />)
    expect(within(screen.getByTestId('gate-assignment')).getByRole('link', { name: 'H Martin (@hmartin)' })).toBeInTheDocument()
    expect(screen.queryByText(/^assigned$/i)).not.toBeInTheDocument()
  })

  it('GH287_working_time_short_and_long', () => {
    expect([28, 90, 400, 480, 1260].map(fmtWorkingShort)).toEqual(['28m', '1.5h', '6.7h', '8h', '21h'])
    expect([1, 28, 60, 1260].map(fmtWorkingLong)).toEqual(['1 working minute', '28 working minutes', '1 working hour', '21 working hours'])
    expect(slaTooltip(400, 480, 'Warn', 400 / 480)).toBe("6.7 working hours against an SLA of 8 working hours (83%, near the limit). Weekends and out-of-hours don't count.")
    expect(slaTooltip(30, 0, 'Ok', null)).toBe("30 working minutes. Weekends and out-of-hours don't count.")
  })

  it('GH287_run_header_highlights_the_open_gates_team_among_the_owners_once', () => {
    const seed = createSeed(Date.parse('2026-11-30T12:00:00Z'))
    const base = seed.runs[0]
    const run = {
      ...base,
      subject: { ...base.subject, owners: [{ kind: 'Team' as const, name: 'payments-core' }, { kind: 'Team' as const, name: 'platform-sre' }] },
      openGate: { id: 'g1', kind: 'ApprovalGate' as const, nodeId: 'human-approve', title: 'Approval gate', assignee: null, openedAt: '2026-11-30T10:00:00Z', teamKey: 'Payments-Core' },
    }
    renderWithProviders(<RunHeader run={run} now={Date.parse('2026-11-30T12:00:00Z')} onRefresh={() => {}} refreshing={false} />)
    expect(screen.getByTestId('owner-chip-gate-team')).toHaveTextContent('Payments-Core')
    // Whose move it is names the team too; among the owners it is there once.
    const moves = screen.getByTestId('run-moves')
    expect(screen.queryAllByText(/^payments-core$/).filter((e) => !moves.contains(e))).toEqual([])
  })
})
