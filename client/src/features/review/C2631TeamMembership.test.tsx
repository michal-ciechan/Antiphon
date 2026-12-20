import { HttpResponse, http } from 'msw'
import { afterEach, describe, expect, it } from 'vitest'
import type { ReviewRunSummaryDto } from '../../api/reviewEngine'
import { renderWithProviders, screen, settleQueries, within } from '../../test/utils'
import { server } from '../../test/mocks/server'
import { createFakeReviewApi } from './fake/fakeReviewApi'
import { runIdFor } from './fake/seed'
import { ReviewQueuePage } from './ReviewQueuePage'
import { forceReviewApiMode } from './reviewApi'
import { sectionRuns, teamMatches } from './runs/runSectionModel'
import { useReviewUiStore } from './useReviewUiStore'

// CARD-2631: queue Not me and the runs-section fallback decide team membership with the chip rule (sameTeam, CARD-2532),
// so a display name, surrounding whitespace or an org-qualified name names the same team, and a different team stays apart.
const now = Date.parse('2026-11-30T12:00:00Z')
const fake = createFakeReviewApi({ latencyMs: 0, now: () => now })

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

async function renderQueue(teams: string[], teamKey: string): Promise<HTMLElement> {
  forceReviewApiMode('http')
  const queue = await fake.getQueue('All')
  const items = queue.items.map((i) =>
    i.run.id === runIdFor(612) ? { ...i, gate: { ...i.gate, assigneeLogin: null, assigneeDisplayName: null, status: 'Unassigned' as const, teamKey } } : i,
  )
  server.use(
    http.get('/api/review-me', () => HttpResponse.json({ login: 'lee', displayName: 'Lee', teams })),
    http.get('/api/review-queue', () => HttpResponse.json({ ...queue, items })),
  )
  useReviewUiStore.getState().setQueueScope('All')
  const { queryClient } = renderWithProviders(<ReviewQueuePage />)
  await settleQueries(queryClient)
  const row = await screen.findByTestId(`review-queue-row-${runIdFor(612)}`)
  return within(row).getByRole('button', { name: 'Not me' })
}

afterEach(() => {
  forceReviewApiMode(null)
  window.history.replaceState(null, '', '/')
})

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

  it('C2631_queue_not_me_enables_for_a_display_name', async () => {
    expect(await renderQueue(['Payments Core'], 'payments-core')).toBeEnabled()
  })

  it('C2631_queue_not_me_enables_when_the_gate_team_has_whitespace', async () => {
    expect(await renderQueue(['payments-core'], ' payments-core ')).toBeEnabled()
  })

  it('C2631_queue_not_me_enables_for_an_org_qualified_gate', async () => {
    expect(await renderQueue(['payments-core'], '@acme/payments-core')).toBeEnabled()
  })

  it('C2631_different_teams_stay_apart', async () => {
    expect(teamMatches('payments-core', 'payments-core-eu')).toBe(false)
    expect(teamMatches('@acme/payments', '@other/payments')).toBe(false)
    const button = await renderQueue(['payments-core'], 'payments-core-eu')
    expect(button).toBeDisabled()
    expect(button).toHaveAttribute('title', 'Not in your team')
  })

  // V-9 (round-1 Review B-1): a blank team id (empty, whitespace, a bare "@") names no team, so it never matches another.
  it('C2631_blank_team_ids_never_match', async () => {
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
    const button = await renderQueue([''], '   ')
    expect(button).toBeDisabled()
    expect(button).toHaveAttribute('title', 'Not in your team')
  })
})
