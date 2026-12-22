import type { Meta, StoryObj } from '@storybook/react'
import { userEvent, within } from 'storybook/test'
import type { CostReport, CostRound, CostRow, CostRun, CostRunDetail } from '../../../api/reviewCosts'
import { status, type StubCall } from '../../../stories/support/stubApi'
import { apiPage, daysAgo, minutesAgo, serveReviewApi, STORY_NOW } from '../apiPageSeed'
import { runIdFor } from '../fake/seed'
import { ReviewCostsPage } from './ReviewCostsPage'

const run = (n: number, title: string, author: string, rounds: number, costUsd: number, startedDaysAgo: number): CostRun => ({
  runId: runIdFor(n), url: `https://github.com/lumen/payments-api/pull/${n}`, repo: 'lumen/payments-api', prNumber: n, title, author,
  bot: author.endsWith('[bot]'),
  team: 'payments-core', startedAt: daysAgo(startedDaysAgo), rounds, costUsd,
})

const RUNS = {
  refunds: run(612, 'Refunds: idempotency keys and partial refunds', 'asmith', 7, 5.9042, 2),
  currencies: run(596, 'Refunds: zero-decimal currencies', 'asmith', 2, 0.9128, 9),
  ledger: run(618, 'Ledger: reconcile partial refunds nightly', 'cwei', 3, 4.3511, 3),
  webhooks: run(604, 'Webhooks: retry delivery with jittered backoff', 'lnovak', 2, 2.1034, 5),
  settlement: run(609, 'Drop legacy settlement_v1 table', 'ksato', 2, 1.4417, 4),
  vat: run(617, 'Hotfix: correct VAT rounding on invoices', 'hmartin', 1, 0.3802, 1),
  npgsql: run(621, 'Bump Npgsql from 9.0.3 to 9.0.4', 'renovate[bot]', 1, 0.0931, 1),
}

function median(values: number[]): number {
  const sorted = [...values].sort((a, b) => a - b)
  const middle = Math.floor(sorted.length / 2)
  return sorted.length === 0 ? 0 : sorted.length % 2 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2
}

/** A row of the report: the counts follow from its runs. */
function row(key: string, runs: CostRun[], extra: Partial<CostRow> = {}): CostRow {
  const roundsPerPr = runs.map((r) => r.rounds)
  const rounds = roundsPerPr.reduce((sum, n) => sum + n, 0)
  const costUsd = runs.reduce((sum, r) => sum + r.costUsd, 0)
  const findingsRaised = rounds * 2
  return {
    key, bot: runs.every((r) => r.bot), pullRequests: runs.length, rounds, roundsPerPrMedian: median(roundsPerPr),
    roundsPerPrMax: Math.max(0, ...roundsPerPr), costUsd, costPerPr: costUsd / Math.max(1, runs.length),
    costPerRound: costUsd / Math.max(1, rounds), botOnlyRounds: 0,
    pushRounds: Math.max(0, rounds - runs.length), commandRounds: 0, otherRounds: runs.length, rapidFollowUps: 0, findingsRaised,
    findingsFixed: Math.round(findingsRaised * 0.6),
    findingsRaisedPerRound: 2, findingsFixedPerRound: 1.2, limitRounds: 0, supersededCostUsd: 0, roundsPerPr, runs, ...extra,
  }
}

const AUTHORS = [
  row('asmith', [RUNS.currencies, RUNS.refunds], { rapidFollowUps: 3, limitRounds: 1, commandRounds: 1, supersededCostUsd: 0.6121 }),
  row('cwei', [RUNS.ledger]), row('lnovak', [RUNS.webhooks]), row('ksato', [RUNS.settlement]), row('hmartin', [RUNS.vat]),
  row('renovate[bot]', [RUNS.npgsql]),
]
const TOTAL = row('total', Object.values(RUNS), { rapidFollowUps: 3, limitRounds: 1, commandRounds: 1, supersededCostUsd: 0.6121 })

const report = (rows: CostRow[], extra: Partial<CostReport> = {}): CostReport => ({
  by: 'authors', since: daysAgo(30), until: STORY_NOW, teamBy: 'author', rapidMinutes: 30, bots: true, team: null, repo: null,
  truncated: false, total: TOTAL, rows, ...extra,
})

const VIEWS: Record<string, CostReport> = {
  authors: report(AUTHORS),
  teams: report([row('payments-core', Object.values(RUNS))], { by: 'teams' }),
  repos: report([row('lumen/payments-api', Object.values(RUNS))], { by: 'repos' }),
}

/** trigger, kind, minutes since the round before, cost, findings raised, findings fixed */
const ROUND_SEEDS: [string, CostRound['kind'], number | null, number, number, number][] = [
  ['opened', 'other', null, 1.4207, 6, 0], ['push', 'push', 240, 0.9034, 2, 3], ['push', 'push', 12, 0.4411, 0, 1],
  ['push', 'push', 8, 0.6121, 1, 0],
  ['another-round', 'command', 310, 1.0342, 2, 2], ['push', 'push', 95, 0.7013, 0, 2], ['push', 'push', 21, 0.57, 0, 1],
]

const ROUNDS: CostRunDetail = {
  run: RUNS.refunds, otherCostUsd: 0.2214, rapidMinutes: 30,
  rounds: ROUND_SEEDS.map(([trigger, kind, minutesSincePrevious, costUsd, findingsRaised, findingsFixed], i) => ({
    iteration: i + 1, round: i + 1, trigger, kind, costUsd, findingsRaised, findingsFixed, minutesSincePrevious,
    startedAt: minutesAgo(2_880 - ROUND_SEEDS.slice(0, i + 1).reduce((sum, seed) => sum + (seed[2] ?? 0), 0)),
    botOnly: i >= 5, hitLimit: i === 4, rapidFollowUp: minutesSincePrevious !== null && minutesSincePrevious < 30,
    supersededCostUsd: i === 3 ? 0.6121 : 0,
  })),
}

const page = () => apiPage('/reviews/costs', '/reviews/costs', <ReviewCostsPage />)

/** What reviews cost (`/reviews/costs`): by author, team or repo, then each pull request, then its rounds. */
const meta: Meta = {
  title: 'Review/Costs',
  parameters: { layout: 'fullscreen' },
  beforeEach: serveReviewApi({
    'GET /api/review-costs/runs/:runId': ROUNDS,
    'GET /api/review-costs/:view': (call: StubCall) => VIEWS[call.params.view],
  }),
}
export default meta

type Story = StoryObj

/** Thirty days by author: one author's pull request took seven rounds, three of them minutes after the one before. */
export const ByAuthor: Story = { render: page }

/** An author opened to their pull requests, and the expensive one opened to its rounds. */
export const RoundsOpened: Story = {
  render: page,
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement)
    await userEvent.click(await canvas.findByRole('button', { name: 'asmith' }))
    const rounds = await canvas.findAllByRole('button', { name: 'Show rounds' })
    await userEvent.click(rounds[1])
    await canvas.findByText('bot-round limit')
  },
}

/** No review in the window. */
export const Empty: Story = {
  beforeEach: serveReviewApi({ 'GET /api/review-costs/:view': report([], { total: row('total', []) }) }),
  render: page,
}

/** The report could not be read. */
export const LoadError: Story = {
  beforeEach: serveReviewApi({ 'GET /api/review-costs/:view': status(500, { title: 'The cost report timed out.' }) }),
  render: page,
}

/** By author, on a phone. */
export const OnPhone: Story = { globals: { viewport: { value: 'iphone12' } }, render: page }
