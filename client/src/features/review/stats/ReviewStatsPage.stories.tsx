import type { Meta, StoryObj } from '@storybook/react'
import { NEVER, status } from '../../../stories/support/stubApi'
import { apiPage, serveReviewApi } from '../apiPageSeed'
import { CodeHostStats } from './CodeHostStats'
import { ReviewStatsPage } from './ReviewStatsPage'
import { CODE_HOST, PERSON_STATS, QUIET_STATS, RECONCILE, REPLY_READINGS, TEAM_MONTH, TEAM_STATS } from './statsSeed'

const team = (name = 'payments-core', query = '') =>
  apiPage(`/reviews/stats/teams/lumen/${name}${query}`, '/reviews/stats/teams/:org/:team', <ReviewStatsPage />)
const person = () => apiPage('/reviews/stats/people/hmartin', '/reviews/stats/people/:login', <ReviewStatsPage />)
const codeHost = () => apiPage('/reviews/stats/code-host', '/reviews/stats/code-host', <CodeHostStats />)

/** Review stats: a team's (`/reviews/stats/teams/...`), a person's (`/reviews/stats/people/...`), and the calls made to the code host. */
const meta: Meta = {
  title: 'Review/Stats',
  parameters: { layout: 'fullscreen' },
  beforeEach: serveReviewApi({
    'GET /api/review-stats/teams/:org/:team': TEAM_STATS,
    'GET /api/review-stats/people/:login': PERSON_STATS,
    'GET /api/review-stats/code-host': CODE_HOST,
    'GET /api/review-stats/reconcile': { last: RECONCILE },
  }),
}
export default meta

type Story = StoryObj

/** A team's week against the week before: two gates past their SLA, 42% of the cost cap. */
export const Team: Story = { render: () => team() }

/** GitHub #388: a team whose policy asks a second model about replies the first was not sure of. */
export const TeamWithSecondReadings: Story = {
  beforeEach: serveReviewApi({ 'GET /api/review-stats/teams/:org/:team': TEAM_STATS, 'GET /api/review-stats/replies': REPLY_READINGS }),
  render: () => team(),
}

/** Thirty days: a daily trend with quiet weekends and one expensive day. */
export const TeamMonth: Story = {
  beforeEach: serveReviewApi({ 'GET /api/review-stats/teams/:org/:team': TEAM_MONTH }),
  render: () => team('payments-core', '?days=30'),
}

/** A team no review ran for in the period. */
export const TeamQuiet: Story = {
  beforeEach: serveReviewApi({ 'GET /api/review-stats/teams/:org/:team': QUIET_STATS }),
  render: () => team('platform-sre'),
}

/** One person: their own pull requests, and the gates they handled beside their team's median. */
export const Person: Story = { render: person }

/** The stats could not be read. */
export const TeamError: Story = {
  beforeEach: serveReviewApi({ 'GET /api/review-stats/teams/:org/:team': status(403,
    { title: 'Only members of lumen/payments-core may see its stats.' }) }),
  render: () => team(),
}

/** Still loading. */
export const TeamLoading: Story = {
  beforeEach: serveReviewApi({ 'GET /api/review-stats/teams/:org/:team': NEVER }),
  render: () => team(),
}

/** A team's week on a phone. */
export const TeamOnPhone: Story = { globals: { viewport: { value: 'iphone12' } }, render: () => team() }

/** The calls Antiphon made to GitHub, by endpoint and by caller, with the daily reconcile's last report. */
export const CodeHost: Story = { render: codeHost }

/** The server has just started: no call kept, and no reconcile yet. */
export const CodeHostEmpty: Story = {
  beforeEach: serveReviewApi({
    'GET /api/review-stats/code-host': { observed: 0, retained: 0, oldestAt: null, newestAt: null, matched: 0, byEndpoint: [], byCaller: [],
      recent: [], nextBefore: null },
    'GET /api/review-stats/reconcile': { last: null },
  }),
  render: codeHost,
}
