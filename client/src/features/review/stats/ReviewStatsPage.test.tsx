import { http, HttpResponse } from 'msw'
import { afterEach, describe, expect, it } from 'vitest'
import { Route, Routes } from 'react-router'
import type { ReviewStats, StatsNumbers } from '../../../api/reviewStats'
import { server } from '../../../test/mocks/server'
import { renderWithProviders, screen, userEvent, waitFor, within } from '../../../test/utils'
import { ReviewStatsPage } from './ReviewStatsPage'

/** GitHub #298: a team's and a person's review stats page, with the period from the URL (as a digest links it). */

const numbers = (extra: Partial<StatsNumbers> = {}): StatsNumbers => ({
  since: '2026-12-07T09:00:00Z', until: '2026-12-14T09:00:00Z', empty: false,
  volume: { pullRequests: 4, rounds: 7, roundsPerPrMedian: 1.5, roundsPerPrP90: 3, approved: 3, approvedByBot: 2, approvedByPeople: 1, botApprovalShare: 0.667 },
  speed: {
    firstReviewHoursMedian: 0.4, firstReviewHoursP90: 1.2, approvalHoursMedian: 5.1, approvalHoursP90: 9, gatesDecided: 2,
    gateWaitWorkingHoursMedian: 2.5, slaWorkingHours: 8, slaBreaches: 1, waitingHours: 8, waitingAtEnd: 1,
    waiting: [{ runId: 'r9', repo: 'acme/api', prNumber: 9, title: 'Slow one', gate: 'approval', workingHours: 12.5 }],
  },
  quality: {
    findings: 6, bySeverity: [{ key: 'major', count: 2 }, { key: 'minor', count: 4 }], fixed: 3, deferred: 1, dismissed: 2, disputed: 0,
    fixedShare: 0.5, deferredShare: 0.167, dismissedShare: 0.333, disputedShare: 0, missedByAntiphon: 1, verifierDrops: 2,
  },
  cost: { costUsd: 4.2, costPerPr: 1.05, costPerRound: 0.6, topPrs: [{ runId: 'r1', repo: 'acme/api', prNumber: 1, title: 'Big', author: 'dana', costUsd: 2.5 }], capUsd: 10, capShare: 0.42 },
  hotspots: { repos: [{ key: 'acme/api', count: 5 }], checks: [{ key: 'naming', count: 3 }], oftenDismissed: [{ checkId: 'naming', findings: 3, dismissed: 2, dismissalRate: 0.667 }] },
  people: { topApprovers: [{ login: 'lee', count: 2, medianWorkingHours: 1.5 }], gatePickUps: [{ login: 'lee', count: 2, medianWorkingHours: 1.5 }], manyRounds: [] },
  handled: null,
  ...extra,
})

const team: ReviewStats = {
  kind: 'team', target: 'acme/payments', link: '/reviews/stats/teams/acme/payments', truncated: false,
  current: numbers(),
  previous: numbers({ since: '2026-11-30T09:00:00Z', until: '2026-12-07T09:00:00Z', volume: { ...numbers().volume, pullRequests: 1 }, cost: { ...numbers().cost, costUsd: 1 } }),
}

function render(path: string, route: string) {
  window.history.pushState({}, '', path)
  return renderWithProviders(
    <Routes>
      <Route path={route} element={<ReviewStatsPage />} />
    </Routes>,
  )
}

afterEach(() => window.history.pushState({}, '', '/'))

describe('GH298 review stats page', () => {
  it('GH298_the_team_page_reads_the_period_from_the_link_and_shows_each_section_against_the_previous_period', async () => {
    const requests: string[] = []
    server.use(
      http.get('/api/review-stats/teams/:org/:team', ({ request, params }) => {
        requests.push(`${params.org}/${params.team}${new URL(request.url).search}`)
        return HttpResponse.json(team)
      }),
    )
    render('/reviews/stats/teams/acme/payments?since=2026-12-07T09%3A00%3A00Z&until=2026-12-14T09%3A00%3A00Z', '/reviews/stats/teams/:org/:team')

    expect(await screen.findByTestId('stats-period')).toHaveTextContent('2026-12-07 09:00 to 2026-12-14 09:00 UTC, against 2026-11-30 09:00 to 2026-12-07 09:00 UTC')
    expect(requests).toEqual(['acme/payments?since=2026-12-07T09%3A00%3A00Z&until=2026-12-14T09%3A00%3A00Z'])
    const volume = screen.getByRole('region', { name: 'Volume' })
    expect(within(volume).getByTestId('stat-PRs reviewed')).toHaveTextContent('PRs reviewed4+3')
    expect(within(volume).getByTestId('stat-Approved')).toHaveTextContent('2 by the bot (67%), 1 by people')
    const cost = screen.getByRole('region', { name: 'Cost' })
    expect(within(cost).getByTestId('stat-Total')).toHaveTextContent('$4.20was $1.0042% of the $10.00 cap')
    expect(within(screen.getByRole('region', { name: 'Speed' })).getByText('Slow one · approval · 12.5 working hours')).toBeInTheDocument()
    expect(within(screen.getByRole('region', { name: 'Hot spots' })).getByText('Often dismissed (tuning candidates): naming (2 of 3)')).toBeInTheDocument()
    // GitHub #289: a person is their avatar, linked to their profile.
    const people = within(screen.getByRole('region', { name: 'People' }))
    expect(people.getAllByRole('link', { name: '@lee' })[0]).toHaveAttribute('href', '/people/lee')
    expect(people.getByText('Most rounds per PR:').parentElement).toHaveTextContent('Most rounds per PR:none')

    // Choosing a period replaces the link's since/until with days.
    await userEvent.click(screen.getByRole('radio', { name: '30 days' }))
    await waitFor(() => expect(requests.at(-1)).toBe('acme/payments?days=30'))
  })

  it('GH298_a_person_page_shows_what_they_handled_and_an_empty_period_says_so', async () => {
    const handled = { gates: 3, approvals: 2, pickUpWorkingHoursMedian: 1.2, team: 'acme/payments', teamRoundsPerPrMedian: 2, teamCostPerPrMedian: 1.5 }
    server.use(
      http.get('/api/review-stats/people/:login', ({ params }) =>
        HttpResponse.json(params.login === 'idle'
          ? { ...team, kind: 'personal', target: 'idle', current: { ...numbers(), empty: true }, previous: numbers() }
          : { ...team, kind: 'personal', target: 'dana', current: numbers({ handled }), previous: numbers({ handled: { ...handled, gates: 1 } }) })),
    )
    render('/reviews/stats/people/dana', '/reviews/stats/people/:login')
    const section = await screen.findByRole('region', { name: 'Handled' })
    expect(within(section).getByTestId('stat-Gates decided')).toHaveTextContent('Gates decided3+22 approved')
    expect(within(section).getByTestId('stat-acme/payments median rounds and cost per PR')).toHaveTextContent('2 / $1.50yours 1.5 / $1.05')
    expect(screen.queryByRole('region', { name: 'Hot spots' })).toBeNull()
    expect(within(screen.getByRole('region', { name: 'Quality' })).getByText('Findings received')).toBeInTheDocument()
  })

  it('GH298_an_empty_period_says_nothing_happened', async () => {
    server.use(
      http.get('/api/review-stats/people/:login', () =>
        HttpResponse.json({ ...team, kind: 'personal', target: 'idle', current: { ...numbers(), empty: true }, previous: numbers() })),
    )
    render('/reviews/stats/people/idle', '/reviews/stats/people/:login')
    expect(await screen.findByText('Nothing happened in this period: no PR reviewed, no gate decided and none waiting.')).toBeInTheDocument()
  })
})
