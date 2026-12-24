import { http, HttpResponse } from 'msw'
import { afterEach, describe, expect, it } from 'vitest'
import { Route, Routes } from 'react-router'
import type { ReplyReadingGroup, ReviewStats, StatsNumbers } from '../../../api/reviewStats'
import { SuggestionContext } from '../../../shared/suggestions'
import { server } from '../../../test/mocks/server'
import { renderWithProviders, screen, settleQueries, userEvent, waitFor, within } from '../../../test/utils'
import { ReviewStatsPage } from './ReviewStatsPage'
import { bucketLabel, bucketName, niceMax } from './trendBuckets'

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
    expect(within(cost).getByTestId('stat-Total')).toHaveTextContent('$4.20+$3.2042% of the $10.00 cap')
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

  it('shows zero spend limits without a percentage and omits an absent limit', async () => {
    server.use(http.get('/api/review-stats/teams/:org/:team', ({ request }) => {
      const capUsd = new URL(request.url).searchParams.get('days') === '30' ? null : 0
      return HttpResponse.json({ ...team, current: numbers({ cost: { ...numbers().cost, capUsd, capShare: null } }) })
    }))
    render('/reviews/stats/teams/acme/payments', '/reviews/stats/teams/:org/:team')
    const total = await screen.findByTestId('stat-Total')
    expect(total).toHaveTextContent('$4.20+$3.20$0.00 cap')
    expect(total).not.toHaveTextContent('%')
    await userEvent.click(screen.getByRole('radio', { name: '30 days' }))
    await waitFor(() => expect(screen.getByTestId('stat-Total')).not.toHaveTextContent('cap'))
  })

  it('compares measures and matches reordered ranks by key without inventing missing values', async () => {
    const now = numbers()
    const previous = numbers({
      volume: { ...now.volume, roundsPerPrP90: 5, approvedByBot: 1, approvedByPeople: 2, botApprovalShare: 0.333 },
      speed: { ...now.speed, firstReviewHoursP90: null, approvalHoursP90: 10, gateWaitWorkingHoursMedian: 2,
        waiting: [{ ...now.speed.waiting[0], workingHours: 8 }] },
      quality: { ...now.quality, bySeverity: [{ key: 'minor', count: 6 }], fixed: 2, fixedShare: 0.333, deferredShare: 0.334 },
      cost: { ...now.cost, capShare: 0.3, costUsd: 3, costPerPr: 0.75, topPrs: [{ ...now.cost.topPrs[0], runId: 'earlier', costUsd: 3 }] },
      hotspots: { repos: [{ key: 'new', count: 9 }, { key: 'ACME/api', count: 3 }], checks: [{ key: 'other', count: 5 }],
        oftenDismissed: [{ checkId: 'naming', findings: 5, dismissed: 3, dismissalRate: 0.6 }] },
      people: { topApprovers: [{ login: 'Lee', count: 1, medianWorkingHours: 2 }],
        gatePickUps: [{ login: 'lee', count: 3, medianWorkingHours: 2 }], manyRounds: [{ login: 'sam', pullRequests: 2, roundsPerPrMedian: 4 }] },
    })
    now.people.manyRounds = [{ login: 'sam', pullRequests: 3, roundsPerPrMedian: 3 }]
    server.use(http.get('/api/review-stats/teams/:org/:team', () => HttpResponse.json({ ...team, current: now, previous })))
    render('/reviews/stats/teams/acme/payments', '/reviews/stats/teams/:org/:team')
    expect(await screen.findByTestId('stat-Approved')).toHaveTextContent('2 by the bot (+1) (67%, +33.4 pp), 1 by people (−1)')
    expect(screen.getByTestId('stat-Rounds per PR (median)')).toHaveTextContent('p90 3 (−2)')
    expect(screen.getByTestId('stat-Open to first review (median)')).toHaveTextContent(/p90 1.2h$/)
    expect(screen.getByTestId('stat-First review to approval (median)')).toHaveTextContent('p90 9h (−1h)')
    expect(screen.getByTestId('stat-Human gates decided')).toHaveTextContent('2.5h working median (+0.5h)')
    expect(screen.getByText('Slow one · approval · 12.5 working hours (+4.5h)')).toBeInTheDocument()
    expect(screen.getByTestId('stat-Findings raised')).toHaveTextContent('2 major (+2), 4 minor (−2)')
    expect(screen.getByTestId('stat-Fixed')).toHaveTextContent('50%+16.7 pp3 (+1)')
    expect(screen.getByTestId('stat-Deferred / dismissed / disputed')).toHaveTextContent('17% (−16.7 pp) / 33% / 0%')
    expect(screen.getByTestId('stat-Total')).toHaveTextContent('42% of the $10.00 cap (+12 pp)')
    expect(screen.getByTestId('stat-Per PR')).toHaveTextContent('$1.05+$0.30')
    expect(screen.getByText('$2.50 (−$0.50)')).toBeInTheDocument()
    const spots = screen.getByRole('region', { name: 'Hot spots' })
    expect(spots).toHaveTextContent('acme/api (5, +2)')
    expect(spots).toHaveTextContent('Checks with the most findings: naming (3)')
    expect(spots).toHaveTextContent('naming (2 (−1) of 3 (−2))')
    const people = screen.getByRole('region', { name: 'People' })
    expect(people).toHaveTextContent('2 (+1)')
    expect(people).toHaveTextContent('2 (−1), 1.5h working median (−0.5h)')
    expect(people).toHaveTextContent('3 (−1) over 3 PRs (+1)')
  })

  it('GH298_a_person_page_shows_what_they_handled_and_an_empty_period_says_so', async () => {
    const handled = { gates: 3, approvals: 2, pickUpWorkingHoursMedian: 1.2, team: 'acme/payments', teamRoundsPerPrMedian: 2, teamCostPerPrMedian: 1.5 }
    server.use(
      http.get('/api/review-stats/people/:login', ({ params }) =>
        HttpResponse.json(params.login === 'idle'
          ? { ...team, kind: 'personal', target: 'idle', current: { ...numbers(), empty: true }, previous: numbers() }
          : { ...team, kind: 'personal', target: 'dana', current: numbers({ handled }), previous: numbers({
            handled: { ...handled, gates: 1, approvals: 1, pickUpWorkingHoursMedian: 2, teamRoundsPerPrMedian: 3, teamCostPerPrMedian: 1 },
          }) })),
    )
    render('/reviews/stats/people/dana', '/reviews/stats/people/:login')
    const section = await screen.findByRole('region', { name: 'Handled' })
    expect(within(section).getByTestId('stat-Gates decided')).toHaveTextContent('Gates decided3+22 approved (+1)')
    expect(within(section).getByTestId('stat-Gate opening to decision (median)')).toHaveTextContent('1.2h−0.8h')
    expect(within(section).getByTestId('stat-acme/payments median rounds and cost per PR')).toHaveTextContent('2 (−1) / $1.50 (+$0.50)yours 1.5 / $1.05')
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

  it('GH298_the_trend_charts_each_measure_per_day_with_a_readout_a_table_view_and_a_profile_link', async () => {
    const day = (d: number, pullRequests: number, findings: number, gatesDecided: number, costUsd: number) => ({
      since: `2026-12-${String(d).padStart(2, '0')}T09:00:00Z`, until: `2026-12-${String(d + 1).padStart(2, '0')}T09:00:00Z`,
      pullRequests, rounds: pullRequests, findings, gatesDecided, costUsd,
    })
    const series = [day(7, 1, 2, 0, 0.5), day(8, 0, 0, 1, 0), day(9, 3, 4, 1, 3.7)]
    server.use(
      http.get('/api/review-stats/people/:login', () =>
        HttpResponse.json({ ...team, kind: 'personal', target: 'dana', series, profile: 'https://antiphon.test/people/dana' })),
    )
    render('/reviews/stats/people/dana', '/reviews/stats/people/:login')
    const trend = await screen.findByRole('region', { name: 'Trend' })
    expect(within(trend).getByText('Trend, per day')).toBeInTheDocument()
    expect(within(trend).getByText('PRs reviewed per day')).toBeInTheDocument()
    expect(within(trend).getByText('Cost per day')).toBeInTheDocument()
    expect(screen.getByTestId('stats-profile-link')).toHaveAttribute('href', '/people/dana')

    await userEvent.hover(within(trend).getByTestId('stats-trend-pullRequests-2'))
    expect(within(trend).getByTestId('stats-trend-pullRequests-readout')).toHaveTextContent('Wed 9 Dec: 3')
    expect(within(trend).getByTestId('stats-trend-costUsd-2')).toHaveAttribute('aria-label', 'Wed 9 Dec: $3.70')

    await userEvent.click(within(trend).getByTestId('stats-trend-table-toggle'))
    const rows = within(screen.getByTestId('stats-trend-table')).getAllByRole('row')
    expect(rows).toHaveLength(4)
    expect(rows[3]).toHaveTextContent('Wed 9 Dec341$3.70')
  })

  it('GH388_a_team_with_a_bar_shows_how_its_replies_were_read_and_one_without_shows_nothing', async () => {
    const asked: string[] = []
    let groups = [
      { optionSet: '3f9c2a71be04', provider: 'cheap', model: 'cheap-1', replies: 41, checked: 41, escalated: 15, judged: 14, agreed: 9, fixedFlipped: 4,
        judgeFailed: 1, escalationRate: 0.3659, agreementRate: 0.6429 },
      { replies: 7, checked: 0, escalated: 0, judged: 0, agreed: 0, fixedFlipped: 0, judgeFailed: 0 },
    ] as ReplyReadingGroup[]
    server.use(
      http.get('/api/review-stats/teams/:org/:team', () => HttpResponse.json(team)),
      http.get('/api/review-stats/replies', ({ request }) => {
        asked.push(new URL(request.url).search)
        return HttpResponse.json({ since: '', until: '', groups, truncated: false })
      }),
    )
    const page = () => {
      window.history.pushState({}, '', '/reviews/stats/teams/acme/payments?days=30')
      return renderWithProviders(
        <SuggestionContext value={new Set(['stats-replies-read'])}>
          <Routes><Route path="/reviews/stats/teams/:org/:team" element={<ReviewStatsPage />} /></Routes>
        </SuggestionContext>,
      )
    }
    const first = page()
    const rows = within(await screen.findByRole('region', { name: 'Replies read' })).getAllByRole('row')
    expect(rows.slice(1).map((r) => within(r).getAllByRole('cell').map((c) => c.textContent))).toEqual([
      ['cheap-1', 'Our own 3f9c2a', '41', '15 (37%)', '9 (64%)', '4', '1'],
      ['No answer from the first model', 'Built in', '7', '–', '–', '–', '–'],
    ])
    expect(asked[0]).toBe('?days=30&team=acme%2Fpayments')
    first.unmount()

    groups = groups.slice(1)
    const second = page()
    await waitFor(() => expect(asked).toHaveLength(2))
    expect(await screen.findByRole('region', { name: 'Volume' })).toBeInTheDocument()
    await settleQueries(second.queryClient)
    expect(screen.queryByRole('region', { name: 'Replies read' })).toBeNull()
  })

  it('GH298_the_trend_helpers_name_the_bucket_and_round_the_axis', () => {
    expect(niceMax(0)).toBe(1)
    expect(niceMax(3)).toBe(5)
    expect(niceMax(7.4)).toBe(10)
    expect(niceMax(13)).toBe(20)
    const p = (since: string, until: string) => ({ since, until, pullRequests: 0, rounds: 0, findings: 0, costUsd: 0, gatesDecided: 0 })
    expect(bucketName([p('2026-12-07T08:00:00Z', '2026-12-07T12:00:00Z')])).toBe('4 hours')
    expect(bucketName([p('2026-12-07T09:00:00Z', '2026-12-08T09:00:00Z')])).toBe('day')
    expect(bucketName([p('2026-12-07T09:00:00Z', '2026-12-14T09:00:00Z')])).toBe('week')
    expect(bucketLabel(p('2026-12-07T08:00:00Z', '2026-12-07T12:00:00Z'), true)).toBe('Mon 7 Dec 08:00')
  })
})
