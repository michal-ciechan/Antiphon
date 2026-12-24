import type { Meta, StoryObj } from '@storybook/react'
import { userEvent, within } from 'storybook/test'
import { status, type StubCall } from '../../../stories/support/stubApi'
import { apiPage, serveReviewApi } from '../apiPageSeed'
import {
  BASE, CHEAP, COMPARISON, EVAL_LIST, EVALS, REPLY_COMPARISON, REPLY_EVALS, ROUTING, SCORE, SCORE_AGAINST_BASE, TRACE_DIFF, TRACE_DIFF_MANY, VARIANTS,
} from './evalsSeed'
import { ReviewEvalComparePage } from './ReviewEvalComparePage'
import { ReviewEvalPage } from './ReviewEvalPage'
import { ReviewEvalsPage } from './ReviewEvalsPage'
import { ReviewRoutingPage } from './ReviewRoutingPage'

const list = () => apiPage('/reviews/evals', '/reviews/evals', <ReviewEvalsPage />)
const one = (query = '') => apiPage(`/reviews/evals/${CHEAP}${query}`, '/reviews/evals/:evalId', <ReviewEvalPage />)
const compare = (evals = EVALS) => apiPage(`/reviews/evals/compare?evals=${evals.join(',')}`, '/reviews/evals/compare',
  <ReviewEvalComparePage />)
const routing = () => apiPage('/reviews/routing', '/reviews/routing', <ReviewRoutingPage />)

/** Regression evals of the reviewer: the list, one eval's score, several compared, and the reviewer routing plan. */
const meta: Meta = {
  title: 'Review/Evals',
  parameters: { layout: 'fullscreen' },
  beforeEach: serveReviewApi({
    'GET /api/review-evals/variants': VARIANTS,
    'GET /api/review-evals/runs': EVAL_LIST,
    'GET /api/review-evals/runs/:id': ({ url }: StubCall) => (url.searchParams.get('baseline') ? SCORE_AGAINST_BASE : SCORE),
    'GET /api/review-evals/runs/:id/trace-diff': TRACE_DIFF,
    'GET /api/review-evals/compare': COMPARISON,
    'GET /api/review-evals/compare/trace-diff': TRACE_DIFF_MANY,
    'POST /api/review-routing/plan': ROUTING,
  }),
}
export default meta

type Story = StoryObj

/** The eval list: one running, one imported, and one whose case files changed since it ran. */
export const List: Story = { render: list }

/** No eval has run. */
export const ListEmpty: Story = {
  beforeEach: serveReviewApi({ 'GET /api/review-evals/runs': [], 'GET /api/review-evals/variants': [] }),
  render: list,
}

/** The eval list on a phone. */
export const ListOnPhone: Story = { globals: { viewport: { value: 'iphone12' } }, render: list }

/** One eval's score, case by case: a missed must-find, a capped reviewer call and a changed case file. */
export const OneEval: Story = { render: () => one() }

/** The same eval against a baseline (`?baseline=`): regressions, improvements and each case's trace diff. */
export const OneEvalAgainstBaseline: Story = { render: () => one(`?baseline=${BASE}`) }

/** An eval id nobody ran. */
export const OneEvalNotFound: Story = {
  beforeEach: serveReviewApi({ 'GET /api/review-evals/runs/:id': status(404, { title: 'No eval with that id.' }) }),
  render: () => one(),
}

/** Three evals of one suite side by side: today's prompts, a cheaper chain, one shared session. */
export const Compare: Story = { render: () => compare() }

/** The same, with a case opened to its expectations and the trace diff on. */
export const CompareOpened: Story = {
  render: () => compare(),
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement)
    await userEvent.click(await canvas.findByRole('button', { name: 'Expectations of refund-idempotency' }))
    await userEvent.click(canvas.getByRole('switch', { name: 'Trace diff' }))
    await canvas.findAllByTestId('comparison-expectation-row')
  },
}

/** Two wordings of the reply classifier's options over the same reply cases, one case opened. */
export const CompareReplyCases: Story = {
  beforeEach: serveReviewApi({ 'GET /api/review-evals/compare': REPLY_COMPARISON }),
  render: () => compare(REPLY_EVALS),
  play: async ({ canvasElement }) => {
    await userEvent.click(await within(canvasElement).findByRole('button', { name: 'Expectations of promises' }))
  },
}

/** Opened without choosing evals. */
export const CompareNothingChosen: Story = { render: () => compare([]) }

/** How the checks would be grouped into reviewers under each grouping, and the estimated cost; the instance uses "absorb". */
export const RoutingPlan: Story = { render: routing }

/** A repository whose policy names a chain that does not exist. */
export const RoutingError: Story = {
  beforeEach: serveReviewApi({ 'POST /api/review-routing/plan': status(422,
    { title: "Review:Reviewers names the chain 'deep-eu', which is not configured." }) }),
  render: routing,
}
