import { HttpResponse, http } from 'msw'
import { afterEach, beforeEach, describe, expect, test } from 'vitest'
import { server } from '../../../../test/mocks/server'
import { act, renderWithProviders, screen, settleQueries, userEvent, within } from '../../../../test/utils'
import { mergeByoaContext } from '../../../byoa/byoaContext'
import { buildByoaPrompt } from '../../../byoa/byoaPrompt'
import { fixtureAxisSpans, fixtureSpanId, otlpDocument, threeRoundRunSpans, type FixtureSpan } from '../../../trace-viewer/traceFixtures'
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
    window.history.replaceState(null, '', '/')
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

  test('Include sessions and Show content live in the URL: a reload restores them and turning one off removes it (GitHub #265)', async () => {
    const asked: string[] = []
    server.use(http.get('/api/review-runs/:id/trace', ({ request }) => {
      asked.push(new URL(request.url).search)
      return HttpResponse.json(otlpDocument(spans))
    }))
    window.history.replaceState(null, '', '/reviews/x?tab=trace')
    const first = renderWithProviders(<TraceTab run={run} />)
    await settleQueries(first.queryClient)
    await userEvent.click(screen.getByRole('switch', { name: /Include sessions/ }))
    await userEvent.click(screen.getByRole('switch', { name: /Show content/ }))
    expect(new URLSearchParams(window.location.search).get('sessions')).toBe('1')
    expect(new URLSearchParams(window.location.search).get('content')).toBe('1')
    first.unmount()

    // A reload of the same address (or the link opened elsewhere) shows the same trace.
    const second = renderWithProviders(<TraceTab run={run} />)
    await settleQueries(second.queryClient)
    expect(screen.getByRole('switch', { name: /Include sessions/ })).toBeChecked()
    expect(screen.getByRole('switch', { name: /Show content/ })).toBeChecked()
    expect(asked.at(-1)).toContain('sessions=true')
    expect(asked.at(-1)).toContain('content=true')

    await userEvent.click(screen.getByRole('switch', { name: /Include sessions/ }))
    expect(window.location.search).not.toContain('sessions=')
    expect(window.location.search).toContain('tab=trace')
  })

  test('the span search and Errors only live in the URL: a reload restores them and clearing them removes them (GitHub #265)', async () => {
    const withError = spans.map((s) => (s.id === 'turn' ? { ...s, error: true } : s))
    server.use(http.get('/api/review-runs/:id/trace', () => HttpResponse.json(otlpDocument(withError))))
    window.history.replaceState(null, '', '/reviews/x?tab=trace')
    const first = renderWithProviders(<TraceTab run={run} />)
    await settleQueries(first.queryClient)
    await userEvent.type(screen.getByRole('textbox', { name: 'Search spans' }), 'chat')
    await userEvent.click(screen.getByRole('switch', { name: /Errors only/ }))
    expect(new URLSearchParams(window.location.search).get('search')).toBe('chat')
    expect(new URLSearchParams(window.location.search).get('errors')).toBe('1')
    first.unmount()

    // A reload of the same address shows the same filtered tree.
    const second = renderWithProviders(<TraceTab run={run} />)
    await settleQueries(second.queryClient)
    expect(screen.getByRole('textbox', { name: 'Search spans' })).toHaveValue('chat')
    expect(screen.getByRole('switch', { name: /Errors only/ })).toBeChecked()
    expect(within(screen.getByRole('tree', { name: 'Trace spans' })).getByRole('treeitem', { name: 'chat claude-opus' })).toBeInTheDocument()

    await userEvent.click(screen.getByRole('switch', { name: /Errors only/ }))
    await userEvent.clear(screen.getByRole('textbox', { name: 'Search spans' }))
    expect(window.location.search).not.toContain('errors=')
    expect(window.location.search).not.toContain('search=')
    expect(window.location.search).toContain('tab=trace')
  })

  test('the selected span lives in the URL: a reload selects it again and an unknown id falls back to the first span (GitHub #265)', async () => {
    window.history.replaceState(null, '', '/reviews/x?tab=trace')
    const first = renderWithProviders(<TraceTab run={run} />)
    await settleQueries(first.queryClient)
    expect(window.location.search).not.toContain('span=')
    await userEvent.click(within(screen.getByRole('tree', { name: 'Trace spans' })).getByRole('treeitem', { name: 'chat claude-opus' }))
    const written = new URLSearchParams(window.location.search).get('span')
    expect(written).toBe(fixtureSpanId('turn'))
    expect(window.location.search).toContain('tab=trace')
    first.unmount()

    // A reload of the same address (or the link opened elsewhere) selects the same span.
    const second = renderWithProviders(<TraceTab run={run} />)
    await settleQueries(second.queryClient)
    const tree = screen.getByRole('tree', { name: 'Trace spans' })
    expect(within(tree).getByRole('treeitem', { name: 'chat claude-opus' })).toHaveAttribute('aria-selected', 'true')
    expect(within(screen.getByTestId('trace-details')).getByRole('link', { name: 'Open transcript in a new tab' }))
      .toHaveAttribute('href', `/reviews/${run.id}/executions/exec-1/transcript?attempt=2`)
    second.unmount()

    // An id the trace does not have (an old or hand-edited link) reads as the default: the first span.
    window.history.replaceState(null, '', '/reviews/x?tab=trace&span=ffffffffffffffff')
    const third = renderWithProviders(<TraceTab run={run} />)
    await settleQueries(third.queryClient)
    expect(within(screen.getByRole('tree', { name: 'Trace spans' })).getByRole('treeitem', { name: 'review octo/repo#7' })).toHaveAttribute('aria-selected', 'true')
  })
})

/** The fixture as the JSONL export (the Waterfall's form). */
function jsonlText(fixture: FixtureSpan[]): string {
  const lines = fixtureAxisSpans(fixture).map((s) =>
    JSON.stringify({
      type: 'span',
      traceId: 't',
      spanId: fixtureSpanId(s.id),
      parentSpanId: s.parentId ? fixtureSpanId(s.parentId) : null,
      name: s.name,
      kind: 'internal',
      startTime: new Date(s.start).toISOString(),
      endTime: new Date(s.end).toISOString(),
      durationMs: s.end - s.start,
      status: { code: 'unset' },
      attributes: s.attributes,
      events: [],
    }),
  )
  return [JSON.stringify({ type: 'trace', schema: 'antiphon.review-trace/1', traceId: 't', runId: run.id, exportedAt: '2026-12-09T00:00:00Z', spanCount: lines.length }), ...lines].join('\n')
}

function setupTraceFixture(fixture: FixtureSpan[]) {
  beforeEach(() => {
    forceReviewApiMode('http')
    server.use(
      http.get('/api/review-me', () => HttpResponse.json({ login: 'asmith', displayName: 'A Smith', teams: [] })),
      http.get('/api/review-runs/:id/trace', ({ request }) =>
        new URL(request.url).searchParams.get('format') === 'jsonl'
          ? HttpResponse.text(jsonlText(fixture))
          : HttpResponse.json(otlpDocument(fixture)),
      ),
    )
  })
  afterEach(() => {
    forceReviewApiMode(null)
    window.history.replaceState(null, '', '/')
  })
}

describe('collapsed spans in the Trace tab URL (GitHub #265)', () => {
  setupTraceFixture(spans)
  const collapsed = () => new URLSearchParams(window.location.search).get('collapsed')
  const click = (name: string) => userEvent.click(screen.getByRole('button', { name }))
  const open = async () => {
    const result = renderWithProviders(<TraceTab run={run} />)
    await settleQueries(result.queryClient)
    return result
  }

  test.each(['tree', 'waterfall'])('%s restores nested collapses from a copied address and removes the last one', async (view) => {
    const address = `/reviews/x?tab=trace&span=${fixtureSpanId('node')}${view === 'waterfall' ? '&view=waterfall' : ''}`
    window.history.replaceState(null, '', address)
    const first = await open()
    const length = window.history.length
    expect(collapsed()).toBeNull()
    await click('Collapse invoke_agent claude-cli')
    await click('Collapse invoke_agent security')
    const ids = [fixtureSpanId('attempt'), fixtureSpanId('node')]
    expect(collapsed()?.split(',').sort()).toEqual(ids.toSorted())
    expect(window.history.length).toBe(length)
    const context = mergeByoaContext(null, [], window.location, window.location.origin)
    const prompt = buildByoaPrompt(context, { baseUrl: window.location.origin, includeBodies: false, includeDiffs: false, selectedOnly: false })
    expect(prompt).toContain(`collapsed=${collapsed()}`)
    first.unmount()

    await open()
    expect(screen.queryByRole('button', { name: 'Expand invoke_agent claude-cli' })).not.toBeInTheDocument()
    await click('Expand invoke_agent security')
    expect(collapsed()).toBe(fixtureSpanId('attempt'))
    await click('Expand invoke_agent claude-cli')
    expect(window.location.pathname + window.location.search).toBe(address)
    expect(window.history.length).toBe(length)
  })

  test.each(['tree', 'waterfall'])('%s keeps Collapse all compact, remembers reopened parents and clears on Expand all', async (view) => {
    window.history.replaceState(null, '', `/reviews/x?tab=trace${view === 'waterfall' ? '&view=waterfall' : ''}`)
    const first = await open()
    await click('Collapse all')
    expect(collapsed()).toBe('all')
    await click('Expand review octo/repo#7')
    expect(collapsed()).toBe(`all,${fixtureSpanId('run')}`)
    first.unmount()

    await open()
    expect(screen.getByRole('button', { name: 'Expand invoke_agent security' })).toBeInTheDocument()
    await click('Expand all')
    expect(collapsed()).toBeNull()
    expect(screen.getByRole('button', { name: 'Collapse invoke_agent claude-cli' })).toBeInTheDocument()
  })

  test('both views follow navigation and ignore stale, duplicate and leaf ids', async () => {
    const node = fixtureSpanId('node')
    window.history.replaceState(null, '', `/reviews/x?tab=trace&collapsed=missing,,${node},${node},${fixtureSpanId('turn')}`)
    const { queryClient } = await open()
    expect(screen.getByRole('treeitem', { name: 'invoke_agent security' })).toHaveAttribute('aria-expanded', 'false')
    await userEvent.click(screen.getByRole('radio', { name: 'Waterfall' }))
    await settleQueries(queryClient)
    expect(screen.getAllByTestId('trace-row')).toHaveLength(2)
    await click('Expand invoke_agent security')
    expect(collapsed()).toBeNull()
    act(() => {
      window.history.replaceState(null, '', `/reviews/x?tab=trace&view=waterfall&collapsed=${node}`)
      window.dispatchEvent(new PopStateEvent('popstate'))
    })
    expect(screen.getAllByTestId('trace-row')).toHaveLength(2)
  })
})

describe('the Trace tab hides gate and wait time (GitHub #215)', () => {
  setupTraceFixture(threeRoundRunSpans())

  test('a link with waits=hide opens collapsed in both views, with wall, active and waiting totals; turning it off clears the URL', async () => {
    window.history.replaceState(null, '', '/reviews/x?tab=trace&waits=hide')
    const { queryClient } = renderWithProviders(<TraceTab run={run} />)
    await settleQueries(queryClient)

    expect(screen.getByRole('switch', { name: /Hide waits/ })).toBeChecked()
    expect(screen.getByTestId('trace-axis-totals')).toHaveTextContent('139.0 h wall · 5.9 min active · 138.9 h waiting')
    expect(within(screen.getByTestId('trace-wait-strip')).getAllByTestId('trace-wait-marker')).toHaveLength(3)
    const treeTotal = screen.getByTestId('trace-axis-totals').getAttribute('data-active-ms')

    await userEvent.click(screen.getByRole('radio', { name: 'Waterfall' }))
    await settleQueries(queryClient)
    const waterfall = screen.getByTestId('trace-waterfall')
    expect(within(waterfall).getByTestId('trace-axis-totals')).toHaveTextContent('139.0 h wall · 5.9 min active · 138.9 h waiting')
    // the views agree on the active total
    expect(within(waterfall).getByTestId('trace-axis-totals').getAttribute('data-active-ms')).toBe(treeTotal)
    expect(within(waterfall).getAllByTestId('trace-wait-label').map((label) => label.textContent)).toEqual([
      'await-fixes · waited 6.3 min',
      'human-approve · waited 103.4 h',
      'human-approve · still waiting, 35.4 h so far',
    ])
    expect(window.location.search).toContain('waits=hide')

    await userEvent.click(screen.getByRole('switch', { name: /Hide waits/ }))
    expect(window.location.search).not.toContain('waits=')
    expect(window.location.search).toContain('tab=trace')
    expect(within(waterfall).queryByTestId('trace-axis-totals')).not.toBeInTheDocument()
    expect(within(waterfall).getByText(/end to end/)).toBeInTheDocument()
  })

  test('layout=cost opens the cost layout with the roll-up; it keeps waits=hide and returns to it in the time layout (GitHub #216)', async () => {
    window.history.replaceState(null, '', '/reviews/x?tab=trace&layout=cost&waits=hide')
    const { queryClient } = renderWithProviders(<TraceTab run={run} />)
    await settleQueries(queryClient)

    expect(screen.getByRole('radio', { name: 'Cost' })).toBeChecked()
    expect(screen.getByTestId('trace-cost-scale')).toHaveTextContent("Cost layout: bar width is the span's share of the run's $3.05")
    const rollUp = screen.getByTestId('trace-cost-rollup')
    const nodes = within(within(rollUp).getByTestId('trace-rollup-nodes')).getAllByTestId('trace-rollup-row')
    expect(nodes.slice(0, 4).map((row) => row.getAttribute('data-name'))).toEqual(['review', 'categorise', 'verify', 'select'])
    expect(within(nodes[0]).getByText('$2.66')).toBeInTheDocument()
    expect(within(nodes[0]).getByText('87%')).toBeInTheDocument()
    const reviewers = within(within(rollUp).getByTestId('trace-rollup-reviewers')).getAllByTestId('trace-rollup-row')
    expect(reviewers.map((row) => row.getAttribute('data-name'))).toEqual(['general', 'data-loss', 'security'])
    // the per-round split
    await userEvent.click(within(rollUp).getByRole('radio', { name: 'Round 2' }))
    expect(within(rollUp).getByTestId('trace-rollup-total')).toHaveTextContent('$0.440 in round 2')

    await userEvent.click(screen.getByRole('radio', { name: 'Waterfall' }))
    await settleQueries(queryClient)
    const waterfall = screen.getByTestId('trace-waterfall')
    expect(within(waterfall).getByTestId('trace-cost-scale')).toBeInTheDocument()
    // the costliest round comes first; gates and waits are uncosted markers, not bars
    const rows = within(waterfall).getAllByTestId('trace-row')
    expect(rows[1]).toHaveTextContent('iteration 1')
    expect(within(waterfall).getAllByTestId('trace-uncosted-label').length).toBeGreaterThanOrEqual(3)
    expect(within(waterfall).queryByTestId('trace-wait-label')).not.toBeInTheDocument()
    expect(within(screen.getByTestId('trace-cost-rollup')).getAllByTestId('trace-rollup-row').length).toBeGreaterThan(0)

    await userEvent.click(screen.getByRole('radio', { name: 'Time' }))
    expect(window.location.search).not.toContain('layout=')
    expect(window.location.search).toContain('waits=hide')
    expect(screen.queryByTestId('trace-cost-rollup')).not.toBeInTheDocument()
    expect(within(screen.getByTestId('trace-waterfall')).getByTestId('trace-axis-totals')).toBeInTheDocument()
  })
})
