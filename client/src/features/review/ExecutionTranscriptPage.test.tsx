import { HttpResponse, http } from 'msw'
import { Route, Routes } from 'react-router'
import { afterEach, beforeEach, describe, expect, test } from 'vitest'
import type { ReviewRunDetailDto } from '../../api/reviewEngine'
import { server } from '../../test/mocks/server'
import { renderWithProviders, screen, settleQueries, userEvent } from '../../test/utils'
import { oneShotReviewerSpans, otlpDocument } from '../trace-viewer/traceFixtures'
import { ExecutionTranscriptPage } from './ExecutionTranscriptPage'
import { createSeed } from './fake/seed'
import { forceReviewApiMode } from './reviewApi'
import { parseAttempt, spanTranscriptTarget, transcriptPagePath } from './transcriptLink'

const run: ReviewRunDetailDto = createSeed(Date.parse('2026-11-30T12:00:00Z')).runs.find((r) => r.nodes.length > 0)!
const execution = run.nodes[0]

/** Serves the run, its execution's raw parts (attempts 1 and 2) and its trace; records each trace request's query. */
function serve() {
  const traces: URLSearchParams[] = []
  server.use(
    http.get('/api/review-runs/:id', ({ params }) =>
      params.id === run.id
        ? HttpResponse.json(run)
        : HttpResponse.json({ title: 'Not Found', status: 404 }, { status: 404, headers: { 'Content-Type': 'application/problem+json' } }),
    ),
    http.get('/api/review-runs/:id/executions/:executionId/artifacts', ({ params }) =>
      HttpResponse.json({
        executionId: params.executionId,
        kind: execution.kind,
        items: [
          { part: 'input', attempt: 1, taskId: null, available: true, reason: null },
          { part: 'transcript', attempt: 2, taskId: null, available: true, reason: null },
        ],
      }),
    ),
    http.get('/api/review-runs/:id/executions/:executionId/trace', ({ request, params }) => {
      const query = new URL(request.url).searchParams
      traces.push(query)
      return HttpResponse.json(otlpDocument(oneShotReviewerSpans(query.get('content') === 'true', String(params.executionId))))
    }),
  )
  return traces
}

function renderAt(path: string) {
  window.history.replaceState(null, '', path)
  return renderWithProviders(
    <Routes>
      <Route path="/reviews/:runId/executions/:executionId/transcript" element={<ExecutionTranscriptPage />} />
    </Routes>,
  )
}

describe('the full-width transcript page (GitHub #199)', () => {
  beforeEach(() => forceReviewApiMode('http'))
  afterEach(() => forceReviewApiMode(null))

  test('opens a deep link with its attempt and content, and keeps both in the URL', async () => {
    const traces = serve()
    const { queryClient } = renderAt(transcriptPagePath(run.id, execution.id, { attempt: 2, content: true }))
    await settleQueries(queryClient)

    expect(screen.getByRole('heading', { name: new RegExp(execution.nodeId) })).toBeInTheDocument()
    expect(screen.getByRole('tree', { name: 'Trace spans' })).toBeInTheDocument()
    expect(traces.at(-1)?.get('attempt')).toBe('2')
    expect(traces.at(-1)?.get('content')).toBe('true')
    expect(traces.at(-1)?.get('format')).toBe('otlp')
    expect(screen.getByRole('switch', { name: /Show content/ })).toBeChecked()
    expect(screen.getByRole('radio', { name: 'Attempt 2' })).toBeChecked()

    await userEvent.click(screen.getByRole('switch', { name: /Show content/ }))
    await settleQueries(queryClient)
    expect(new URLSearchParams(window.location.search).has('content')).toBe(false)
    expect(traces.at(-1)?.has('content')).toBe(false)

    await userEvent.click(screen.getByRole('radio', { name: 'All attempts' }))
    await settleQueries(queryClient)
    expect(window.location.search).toBe('')
    expect(traces.at(-1)?.has('attempt')).toBe(false)
    expect(screen.getByRole('radio', { name: 'Attempt 1' })).toBeInTheDocument()
  })

  test('a run outside the viewer scope is the run page\'s "No such review run", and no trace is read', async () => {
    const traces = serve()
    const { queryClient } = renderAt(transcriptPagePath('00000000-0000-0000-0000-000000000000', execution.id))
    await settleQueries(queryClient)

    expect(screen.getByText('No such review run')).toBeInTheDocument()
    expect(traces).toHaveLength(0)
  })

  test('an execution that is not in the run reads no trace', async () => {
    const traces = serve()
    const { queryClient } = renderAt(transcriptPagePath(run.id, 'not-an-execution'))
    await settleQueries(queryClient)

    expect(screen.getByTestId('transcript-page-missing')).toBeInTheDocument()
    expect(traces).toHaveLength(0)
  })
})

describe('transcript links (GitHub #199)', () => {
  test('build the page path and read the attempt back', () => {
    expect(transcriptPagePath('run 1', 'exec-1')).toBe('/reviews/run%201/executions/exec-1/transcript')
    expect(transcriptPagePath('run-1', 'exec-1', { attempt: 3, content: true })).toBe('/reviews/run-1/executions/exec-1/transcript?attempt=3&content=true')
    expect(parseAttempt('3')).toBe(3)
    for (const raw of [null, '', '0', '-1', '1.5', 'two']) expect(parseAttempt(raw)).toBeNull()
  })

  test('a span opens the execution it belongs to, at the nearest attempt', () => {
    const node = { 'antiphon.node.execution_id': 'exec-1' }
    const attempt = { 'antiphon.attempt': 2, 'antiphon.node.execution_id': 'exec-1' }
    expect(spanTranscriptTarget([{ 'gen_ai.operation.name': 'chat' }, attempt, node])).toEqual({ executionId: 'exec-1', attempt: 2 })
    expect(spanTranscriptTarget([node])).toEqual({ executionId: 'exec-1', attempt: null })
    expect(spanTranscriptTarget([{ 'antiphon.artifact.execution_id': 'exec-2', 'antiphon.artifact.attempt': 4 }, node])).toEqual({ executionId: 'exec-2', attempt: 4 })
    expect(spanTranscriptTarget([{ 'antiphon.iteration': 1 }, { 'antiphon.run.open': true }])).toBeNull()
  })
})
