import { describe, expect, it, vi } from 'vitest'
import type { CostReport, CostRow, CostRunDetail } from '../../../api/reviewCosts'
import { renderWithProviders, screen, userEvent, within } from '../../../test/utils'
import { ReviewCostsPage } from './ReviewCostsPage'

/** GitHub #276: rounds and cost per author with sorting, a PR's rounds, the total and the CSV export. */

const row = (key: string, rounds: number, costUsd: number, extra: Partial<CostRow> = {}): CostRow => ({
  key, bot: false, pullRequests: 1, rounds, roundsPerPrMedian: rounds, roundsPerPrMax: rounds, costUsd, costPerPr: costUsd,
  costPerRound: costUsd / rounds, botOnlyRounds: rounds, pushRounds: rounds - 1, commandRounds: 0, otherRounds: 1, rapidFollowUps: 0,
  findingsRaised: 1, findingsFixed: 1, findingsRaisedPerRound: 0.5, findingsFixedPerRound: 0.5, limitRounds: 0, roundsPerPr: [rounds], runs: [],
  ...extra,
})

const report: CostReport = {
  by: 'authors', since: '2026-11-15T12:00:00Z', until: '2026-12-15T12:00:00Z', teamBy: 'author', rapidMinutes: 10, bots: true, team: null,
  repo: null, truncated: false,
  total: row('(total)', 7, 1.6, { pullRequests: 3, rapidFollowUps: 1, roundsPerPr: [], supersededCostUsd: 0.25 }),
  rows: [
    row('dana', 4, 1.2, {
      rapidFollowUps: 1, limitRounds: 1, roundsPerPr: [2, 4],
      runs: [{ runId: 'r1', repo: 'acme/widgets', prNumber: 7, title: 'Rough PR', author: 'dana', bot: false, team: 'payments-core',
        startedAt: '2026-12-12T12:00:00Z', rounds: 4, costUsd: 1.2 }],
    }),
    row('ellis', 2, 0.3),
    row('dependabot[bot]', 1, 0.1, { bot: true }),
  ],
}

const detail: CostRunDetail = {
  run: report.rows[0].runs[0], otherCostUsd: 0.05, rapidMinutes: 10,
  rounds: [
    { iteration: 1, round: 1, trigger: 'opened', kind: 'other', startedAt: '2026-12-12T12:00:00Z', minutesSincePrevious: null, costUsd: 0.5,
      findingsRaised: 2, findingsFixed: 0, botOnly: true, hitLimit: false, rapidFollowUp: false },
    { iteration: 2, round: 2, trigger: 'push', kind: 'push', startedAt: '2026-12-12T12:04:00Z', minutesSincePrevious: 4, costUsd: 0.3,
      findingsRaised: 1, findingsFixed: 1, botOnly: true, hitLimit: true, rapidFollowUp: true, supersededCostUsd: 0.12 },
  ],
}

const api = vi.hoisted(() => ({ report: vi.fn(), run: vi.fn(), csvUrl: vi.fn() }))
vi.mock('../../../api/reviewCosts', () => ({ reviewCostsApi: api }))

describe('ReviewCostsPage', () => {
  it('lists authors by cost, sorts by a column, shows a PR rounds and links the CSV', async () => {
    api.report.mockResolvedValue(report)
    api.run.mockResolvedValue(detail)
    api.csvUrl.mockReturnValue('/api/review-costs/authors?days=30&format=csv')
    const user = userEvent.setup()
    renderWithProviders(<ReviewCostsPage />)

    const table = await screen.findByRole('table', { name: 'Review costs' })
    // GitHub #289: an author is their avatar; the row's toggle is named by the login, and a bot keeps its badge.
    const keys = () =>
      within(table).getAllByRole('row').slice(1).map((r) => {
        const cell = within(r).getAllByRole('cell')[0]
        return `${within(cell).getByRole('button').getAttribute('aria-label')}${within(cell).queryByText('bot') ? 'bot' : ''}`
      })
    expect(keys()).toEqual(['dana', 'ellis', 'dependabot[bot]bot'])
    expect(within(table).getAllByRole('img', { name: '@dana' }).length).toBeGreaterThan(0)
    expect(screen.getByTestId('review-costs-total')).toHaveTextContent('3 PRs, 7 rounds, $1.6000')
    expect(screen.getByTestId('review-costs-total')).toHaveTextContent('$0.2500 spent on superseded rounds')
    expect(screen.getByRole('img', { name: 'Rounds per PR: 2, 4' })).toBeInTheDocument()
    expect(screen.getByRole('link', { name: 'Export CSV' })).toHaveAttribute('href', '/api/review-costs/authors?days=30&format=csv')
    expect(api.report).toHaveBeenCalledWith('authors', { days: 30, bots: true, teamBy: 'author', repo: undefined })

    await user.click(within(table).getByRole('button', { name: 'Rounds' }))
    expect(within(table).getByRole('button', { name: 'Rounds ↓' })).toBeInTheDocument()
    await user.click(within(table).getByRole('button', { name: 'Rounds ↓' }))
    expect(keys()).toEqual(['dependabot[bot]bot', 'ellis', 'dana'])
    await user.click(within(table).getByRole('button', { name: 'Author' }))
    expect(keys()).toEqual(['dana', 'dependabot[bot]bot', 'ellis'])

    await user.click(within(table).getByRole('button', { name: 'dana' }))
    // GitHub #286: the reference links to the PR (when known); the icon beside it opens the run.
    expect(within(table).getByRole('link', { name: 'Open the run for acme/widgets#7' })).toHaveAttribute('href', '/reviews/r1')
    await user.click(within(table).getByRole('button', { name: 'Show rounds' }))
    const rounds = await screen.findByRole('table', { name: 'Rounds of acme/widgets#7' })
    expect(within(rounds).getByText('push (push)')).toBeInTheDocument()
    expect(within(rounds).getByText('4 min')).toBeInTheDocument()
    expect(within(rounds).getByText('rapid push')).toBeInTheDocument()
    expect(within(rounds).getByText('bot-round limit')).toBeInTheDocument()
    expect(within(rounds).getByText('($0.1200 superseded)')).toBeInTheDocument()
    expect(within(rounds).getByText('Cost outside every round: $0.0500')).toBeInTheDocument()
    expect(api.run).toHaveBeenCalledWith('r1', 'author')

    await user.click(screen.getByRole('switch', { name: 'Include bots' }))
    expect(api.report).toHaveBeenLastCalledWith('authors', { days: 30, bots: false, teamBy: 'author', repo: undefined })
  })
})
