import { HttpResponse, http } from 'msw'
import { describe, expect, it, vi } from 'vitest'
import { parseReviewTraceJsonl, traceViewerHref, type ReviewTraceSpanLine } from '../../../../api/reviewTrace'
import { server } from '../../../../test/mocks/server'
import { renderWithProviders, screen, userEvent, within } from '../../../../test/utils'
import { TraceWaterfall } from './TraceWaterfall'
import { buildTraceTree, TRACE_ROW_PAGE, visibleRows } from './traceModel'

vi.mock('../../../agents/SessionTranscriptPanel', () => ({
  SessionTranscriptPanel: ({ sessionId }: { sessionId: string }) => <div data-testid="mock-transcript">{sessionId}</div>,
}))

const TRACE_ID = '6f1d3c520a5b4c8e9d612f7a0e4b9c13'
const TASK_ID = '11111111-2222-3333-4444-555555555555'
const T0 = Date.parse('2026-12-03T10:00:00Z')
const at = (seconds: number) => new Date(T0 + seconds * 1000).toISOString()

function span(
  spanId: string,
  parentSpanId: string | null,
  name: string,
  from: number,
  to: number,
  extra: Partial<ReviewTraceSpanLine> = {},
): ReviewTraceSpanLine {
  return {
    type: 'span',
    traceId: TRACE_ID,
    spanId,
    parentSpanId,
    name,
    kind: 'internal',
    startTime: at(from),
    endTime: at(to),
    durationMs: (to - from) * 1000,
    status: { code: 'ok' },
    attributes: {},
    events: [],
    ...extra,
  }
}

/** run → iteration → fan-out → two reviewers, the first with a failed chat call under it. */
function jsonl(): string {
  const spans = [
    span('r', null, 'review acme/widgets#7', 0, 100, {
      attributes: { 'antiphon.cost_usd': 1.5, 'antiphon.usage.input_tokens': 3000, 'antiphon.usage.output_tokens': 600 },
    }),
    span('i', 'r', 'iteration 1 (manual)', 0, 100),
    span('f', 'i', 'review', 10, 90),
    span('a', 'f', 'invoke_agent security', 20, 70, {
      attributes: {
        'gen_ai.operation.name': 'invoke_agent',
        'gen_ai.usage.input_tokens': 1200,
        'gen_ai.usage.output_tokens': 300,
        'gen_ai.usage.cost': 0.25,
        'gen_ai.response.model': 'claude-opus',
      },
      events: [
        {
          name: 'antiphon.agent_task',
          time: at(20),
          attributes: { 'antiphon.agent_task.attempt': 1, 'antiphon.agent_task.id': TASK_ID, 'antiphon.agent_task.url': `/api/agent-tasks/${TASK_ID}` },
        },
      ],
    }),
    span('c', 'a', 'chat claude-opus', 30, 40, { kind: 'client', status: { code: 'error', message: 'timeout' } }),
    span('b', 'f', 'invoke_agent perf', 50, 90),
  ]
  const header = { type: 'trace', schema: 'antiphon.review-trace.v1', traceId: TRACE_ID, runId: 'run-1', exportedAt: at(100), spanCount: spans.length }
  return [header, ...spans].map((line) => JSON.stringify(line)).join('\n') + '\n'
}

const rows = () => screen.getAllByTestId('trace-row')
const rowOf = (name: string) => rows().find((row) => within(row).queryByText(name)) as HTMLElement

// GitHub #124: the Trace tab's waterfall over the #112 JSONL export.
describe('TraceWaterfall', () => {
  it('nests spans by parent span id, depth first in start order', () => {
    renderWithProviders(<TraceWaterfall trace={parseReviewTraceJsonl(jsonl())} />)

    expect(rows().map((row) => [row.dataset.spanId, row.dataset.depth])).toEqual([
      ['r', '0'],
      ['i', '1'],
      ['f', '2'],
      ['a', '3'],
      ['c', '4'],
      ['b', '3'],
    ])
    expect(screen.getByText('6 spans')).toBeInTheDocument()
  })

  it('places each bar by its start and end relative to the run start, coloured by status', () => {
    renderWithProviders(<TraceWaterfall trace={parseReviewTraceJsonl(jsonl())} />)

    const reviewer = within(rowOf('invoke_agent security')).getByTestId('trace-bar')
    expect(reviewer.style.left).toBe('20%')
    expect(reviewer.style.width).toBe('50%')
    const root = within(rowOf('review acme/widgets#7')).getByTestId('trace-bar')
    expect(root.style.left).toBe('0%')
    expect(root.style.width).toBe('100%')
    expect(rowOf('chat claude-opus')).toHaveAttribute('data-status', 'error')
    expect(rowOf('invoke_agent perf')).toHaveAttribute('data-status', 'ok')
  })

  it('shows tokens, cost and latency from the span attributes', () => {
    renderWithProviders(<TraceWaterfall trace={parseReviewTraceJsonl(jsonl())} />)

    const reviewer = rowOf('invoke_agent security')
    expect(within(reviewer).getByTestId('trace-tokens')).toHaveTextContent('1.2k/300')
    expect(within(reviewer).getByTestId('trace-cost')).toHaveTextContent('25¢')
    expect(within(reviewer).getByTestId('trace-latency')).toHaveTextContent('50s')
    expect(within(reviewer).getByTestId('trace-bar').title).toContain('model claude-opus')

    // the run row carries only the antiphon.* roll-ups
    const run = rowOf('review acme/widgets#7')
    expect(within(run).getByTestId('trace-tokens')).toHaveTextContent('3.0k/600')
    expect(within(run).getByTestId('trace-cost')).toHaveTextContent('$2')

    // a span with no usage shows latency only
    const iteration = rowOf('iteration 1 (manual)')
    expect(within(iteration).queryByTestId('trace-tokens')).toBeNull()
    expect(within(iteration).queryByTestId('trace-cost')).toBeNull()
    expect(within(iteration).getByTestId('trace-latency')).toHaveTextContent('1m 40s')
  })

  it('collapses and expands a span, and collapses everything at once', async () => {
    const user = userEvent.setup()
    renderWithProviders(<TraceWaterfall trace={parseReviewTraceJsonl(jsonl())} />)

    await user.click(screen.getByRole('button', { name: 'Collapse invoke_agent security' }))
    expect(rows().map((row) => row.dataset.spanId)).toEqual(['r', 'i', 'f', 'a', 'b'])

    await user.click(screen.getByRole('button', { name: 'Expand invoke_agent security' }))
    expect(rows()).toHaveLength(6)

    await user.click(screen.getByRole('button', { name: 'Collapse all' }))
    expect(rows().map((row) => row.dataset.spanId)).toEqual(['r'])
    await user.click(screen.getByRole('button', { name: 'Expand all' }))
    expect(rows()).toHaveLength(6)
  })

  it("opens a reviewer's session through its agent_task event: task id → agentSessionId → transcript", async () => {
    server.use(
      http.get(`/api/agent-tasks/${TASK_ID}`, () =>
        HttpResponse.json({ summary: { id: TASK_ID, agentSessionId: 'session-9' }, session: null, events: [] }),
      ),
    )
    const user = userEvent.setup()
    renderWithProviders(<TraceWaterfall trace={parseReviewTraceJsonl(jsonl())} />)

    expect(within(rowOf('invoke_agent perf')).queryByRole('button', { name: /Open session/ })).toBeNull()
    await user.click(screen.getByRole('button', { name: 'Open session for invoke_agent security' }))

    expect(await screen.findByTestId('mock-transcript')).toHaveTextContent('session-9')
    expect(screen.getByTestId('trace-session-task-link')).toHaveAttribute('href', `/orchestrator?tab=delegations&task=${TASK_ID}`)
  })

  it('marks a fallback span and names a failed call’s HTTP status and reason (GitHub #169)', () => {
    const spans = [
      span('v', null, 'verify', 0, 100),
      span('c', 'v', 'chat jev', 10, 20, {
        kind: 'client',
        status: { code: 'error', message: 'too-large' },
        attributes: { 'http.response.status_code': 400, 'antiphon.error.reason': 'max_tokens_exceeded' },
      }),
      span('fb', 'v', 'fallback decision-model:context-relevance → heuristic', 20, 20, {
        status: { code: 'unset' },
        attributes: {
          'antiphon.fallback.from': 'decision-model:context-relevance',
          'antiphon.fallback.to': 'heuristic',
          'antiphon.fallback.reason': 'decision-model:context-relevance abandoned: too large',
        },
      }),
    ]
    renderWithProviders(<TraceWaterfall trace={{ header: null, spans }} />)

    expect(within(rowOf('chat jev')).getByTestId('trace-bar').title).toContain('HTTP 400 · max_tokens_exceeded')
    const fallback = rowOf('fallback decision-model:context-relevance → heuristic')
    expect(within(fallback).getByTestId('trace-fallback')).toHaveAttribute('title', 'decision-model:context-relevance abandoned: too large')
    expect(within(fallback).getByTestId('trace-bar').title).toContain('fallback decision-model:context-relevance → heuristic')
    expect(within(rowOf('chat jev')).queryByTestId('trace-fallback')).toBeNull()
  })

  it('links to the external viewer only when a template is configured', () => {
    const template = 'https://phoenix.example/projects/review/traces/{traceId}'
    const { unmount } = renderWithProviders(<TraceWaterfall trace={parseReviewTraceJsonl(jsonl())} viewerUrlTemplate={template} />)
    const link = screen.getByTestId('trace-viewer-link')
    expect(link).toHaveAttribute('href', `https://phoenix.example/projects/review/traces/${TRACE_ID}`)
    expect(link).toHaveTextContent('Open in Phoenix/Langfuse')
    expect(link).toHaveAttribute('target', '_blank')
    unmount()

    renderWithProviders(<TraceWaterfall trace={parseReviewTraceJsonl(jsonl())} viewerUrlTemplate={null} />)
    expect(screen.queryByTestId('trace-viewer-link')).toBeNull()
    expect(traceViewerHref('https://v.example/t/{traceId}?again={traceId}', 'a b')).toBe('https://v.example/t/a%20b?again=a%20b')
    expect(traceViewerHref(undefined, TRACE_ID)).toBeNull()
  })

  it('caps the rows drawn and shows more on request', async () => {
    const many = [span('root', null, 'review big', 0, 1000)]
    for (let i = 0; i < TRACE_ROW_PAGE + 51; i++) many.push(span(`s${i}`, 'root', `chat ${i}`, i, i + 1))
    const user = userEvent.setup()
    renderWithProviders(<TraceWaterfall trace={{ header: null, spans: many }} />)

    expect(rows()).toHaveLength(TRACE_ROW_PAGE)
    await user.click(screen.getByTestId('trace-show-more'))
    expect(rows()).toHaveLength(TRACE_ROW_PAGE + 52)
    expect(screen.queryByTestId('trace-show-more')).toBeNull()
  })

  it('treats a span whose parent is missing as a root', () => {
    const tree = buildTraceTree([span('x', 'gone', 'orphan', 5, 6), span('r', null, 'run', 0, 10)])
    expect(visibleRows(tree, new Set()).map((row) => [row.span.spanId, row.depth])).toEqual([
      ['r', 0],
      ['x', 0],
    ])
  })
})
