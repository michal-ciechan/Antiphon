import { HttpResponse, http } from 'msw'
import { afterEach, beforeEach, describe, expect, test } from 'vitest'
import { server } from '../../../../test/mocks/server'
import { renderWithProviders, screen, settleQueries, userEvent, within } from '../../../../test/utils'
import { otlpDocument, type FixtureSpan } from '../../../trace-viewer/traceFixtures'
import { createSeed } from '../../fake/seed'
import { forceReviewApiMode } from '../../reviewApi'
import { TraceTab } from './TraceTab'

const run = createSeed(Date.parse('2026-11-30T12:00:00Z')).runs[0]

/** A run trace: run, a reviewer node, one of its session attempts and a chat turn inside that attempt. */
const spans: FixtureSpan[] = [
  { id: 'run', name: 'review octo/repo#7', start: 0, end: 1000, attrs: { 'antiphon.run.open': true } },
  { id: 'node', parent: 'run', name: 'invoke_agent security', start: 10, end: 900, attrs: { 'antiphon.node.execution_id': 'exec-1' } },
  { id: 'attempt', parent: 'node', name: 'invoke_agent claude-cli', start: 20, end: 800, attrs: { 'antiphon.attempt': 2, 'antiphon.node.execution_id': 'exec-1' } },
  { id: 'turn', parent: 'attempt', name: 'chat claude-opus', start: 30, end: 400, kind: 3, attrs: { 'gen_ai.operation.name': 'chat' } },
]

describe("the Trace tab opens a span's transcript in a new tab (GitHub #199)", () => {
  beforeEach(() => {
    forceReviewApiMode('http')
    server.use(
      http.get('/api/review-me', () => HttpResponse.json({ login: 'asmith', displayName: 'A Smith', teams: [] })),
      http.get('/api/review-runs/:id/trace', () => HttpResponse.json(otlpDocument(spans))),
    )
  })
  afterEach(() => forceReviewApiMode(null))

  test('a span inside an execution links that execution at its attempt; the run span links nothing', async () => {
    const { queryClient } = renderWithProviders(<TraceTab run={run} />)
    await settleQueries(queryClient)

    const tree = screen.getByRole('tree', { name: 'Trace spans' })
    await userEvent.click(within(tree).getByRole('treeitem', { name: 'chat claude-opus' }))
    expect(within(screen.getByTestId('trace-details')).getByRole('link', { name: 'Open transcript in a new tab' }))
      .toHaveAttribute('href', `/reviews/${run.id}/executions/exec-1/transcript?attempt=2`)

    await userEvent.click(within(tree).getByRole('treeitem', { name: 'invoke_agent security' }))
    expect(within(screen.getByTestId('trace-details')).getByRole('link', { name: 'Open transcript in a new tab' }))
      .toHaveAttribute('href', `/reviews/${run.id}/executions/exec-1/transcript`)

    await userEvent.click(within(tree).getByRole('treeitem', { name: 'review octo/repo#7' }))
    expect(within(screen.getByTestId('trace-details')).queryByRole('link', { name: 'Open transcript in a new tab' })).not.toBeInTheDocument()
  })
})
