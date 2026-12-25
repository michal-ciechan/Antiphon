import { describe, expect, it } from 'vitest'
import type { ReviewRunSummaryDto } from '../../api/reviewEngine'
import { sectionRuns, teamMatches } from './runs/runSectionModel'

// CARD-2631: the runs-section fallback decides team membership with the chip rule (sameTeam, CARD-2532),
// so a display name, surrounding whitespace or an org-qualified name names the same team, and a different team stays apart.

const run = (id: string, teams: string[]): ReviewRunSummaryDto =>
  ({
    id,
    status: 'AtGate',
    waitingOn: 'Humans',
    subject: { authorLogin: 'dana', owners: teams.map((name) => ({ kind: 'Team', name })) },
    eval: null,
    dryRun: false,
    costUsd: 0,
    updatedAt: '2026-12-15T09:00:00Z',
    openGate: { id: `g-${id}`, kind: 'ApprovalGate', nodeId: null, title: 'Approval gate', assignee: null, openedAt: '', assigneeLogin: null, addressedTo: [] },
  }) as unknown as ReviewRunSummaryDto

describe('CARD-2631 team membership uses sameTeam', () => {
  it('C2631_teamMatches_display_name_matches_slug', () => {
    expect(teamMatches('Payments Core', 'payments-core')).toBe(true)
  })

  it('C2631_teamMatches_folds_surrounding_whitespace', () => {
    expect(teamMatches('  @org/platform ', 'platform')).toBe(true)
  })

  it('C2631_teamMatches_bare_owner_matches_an_org_viewer_team', () => {
    expect(teamMatches('platform', '@org/platform')).toBe(true)
  })

  it('C2631_section_fallback_puts_a_display_name_owner_with_the_viewer', () => {
    const s = sectionRuns([run('a', ['Payments Core'])], { login: 'lee', teams: ['payments-core'] })
    expect(s.teams.map((t) => t.team)).toEqual(['Payments Core'])
    expect(s.otherTeams).toEqual([])
  })

  it('C2631_different_teams_stay_apart', () => {
    expect(teamMatches('payments-core', 'payments-core-eu')).toBe(false)
    expect(teamMatches('@acme/payments', '@other/payments')).toBe(false)
  })

  // V-9 (round-1 Review B-1): a blank team id (empty, whitespace, a bare "@") names no team, so it never matches another.
  it('C2631_blank_team_ids_never_match', () => {
    const blank: [string, string][] = [
      ['', ''],
      ['   ', ''],
      ['@', ''],
      ['', 'acme/'],
      ['@', '   '],
    ]
    for (const [a, b] of blank) {
      expect(teamMatches(a, b), `${a} !~ ${b}`).toBe(false)
      expect(teamMatches(b, a), `${b} !~ ${a}`).toBe(false)
    }
  })
})
