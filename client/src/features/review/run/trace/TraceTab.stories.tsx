import type { Meta, StoryObj } from '@storybook/react'
import { NEVER, status, type StubCall } from '../../../../stories/support/stubApi'
import { fixtureSpanId, otlpDocument, threeRoundRunSpans, type FixtureSpan } from '../../../trace-viewer/traceFixtures'
import { reviewerExecution, reviewerTranscript } from '../../transcriptStorySeed'
import { httpApi, seededRun, storyFrame } from '../runStorySeed'
import { TraceTab } from './TraceTab'

/** The run page's Trace tab: the whole run as rounds, steps and model calls, by time or by cost. */
const meta: Meta = {
  title: 'Review/Trace tab',
}
export default meta

type Story = StoryObj

const run = seededRun(612)
const execution = reviewerExecution(run)

/** Three rounds of payments-api#612, the last one waiting for a person. */
const rounds: FixtureSpan[] = threeRoundRunSpans().map((span) => (span.id === 'run' ? { ...span,
  name: 'review lumen/payments-api#612' } : span))

/** One round whose concurrency reviewer lost a seat and then failed; its transcript hangs under it ("Include sessions"). */
function failedRound(content: boolean): FixtureSpan[] {
  const link = { 'antiphon.node.execution_id': execution.id }
  const transcript = reviewerTranscript(content, 'failed').map((span) =>
    span.id === 'execution' ? { ...span, parent: 'review', name: 'review concurrency', attrs: { ...span.attrs, ...link } } : span,
  )
  return [
    { id: 'run', name: 'review lumen/payments-api#612', start: 0, end: 160_000, error: true, attrs: { 'antiphon.cost_usd': 1.43 } },
    { id: 'it1', parent: 'run', name: 'iteration 1 (opened)', start: 0, end: 160_000, error: true, attrs: { 'antiphon.iteration': 1 } },
    { id: 'review', parent: 'it1', name: 'review', start: 0, end: 150_000, error: true, attrs: { 'antiphon.node.kind': 'FanOut' } },
    ...transcript,
  ]
}

const serveRounds = () => httpApi({ 'GET /api/review-runs/:id/trace': otlpDocument(rounds) })
const serveFailed = () =>
  httpApi({ 'GET /api/review-runs/:id/trace': ({ url }: StubCall) =>
    otlpDocument(failedRound(url.searchParams.get('content') === 'true')) })
const tab = (query = '') => storyFrame(<TraceTab run={run} />, { path: `/reviews/${run.id}?tab=trace${query}` })

/** Three rounds by time: days of waiting for a person dwarf the minutes of work. */
export const ByTime: Story = { beforeEach: serveRounds, render: () => tab() }

/** The same run with the waiting folded away. */
export const WaitsHidden: Story = { beforeEach: serveRounds, render: () => tab('&waits=hide') }

/** Where the money went: by step, reviewer and round. */
export const ByCost: Story = { beforeEach: serveRounds, render: () => tab('&layout=cost') }

/** Only the failed steps, with one of them open. */
export const ErrorsOnly: Story = {
  beforeEach: serveFailed,
  render: () => tab(`&sessions=1&content=1&errors=1&span=${fixtureSpanId('run-tests')}`),
}

/** No trace was exported for this run. */
export const Empty: Story = {
  beforeEach: () => httpApi({ 'GET /api/review-runs/:id/trace': status(404, { title: 'Not Found' }) }),
  render: () => tab(),
}

/** The trace could not be read. */
export const LoadError: Story = {
  beforeEach: () => httpApi({ 'GET /api/review-runs/:id/trace': status(500, { title: 'The trace export timed out' }) }),
  render: () => tab(),
}

/** Still loading. */
export const Loading: Story = { beforeEach: () => httpApi({ 'GET /api/review-runs/:id/trace': NEVER }), render: () => tab() }

/** By time, on a phone. */
export const ByTimeOnPhone: Story = { ...ByTime, globals: { viewport: { value: 'iphone12' } } }
