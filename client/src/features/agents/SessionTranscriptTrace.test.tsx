import { HttpResponse, http } from 'msw'
import { describe, expect, it } from 'vitest'
import { server } from '../../test/mocks/server'
import { renderWithProviders, screen, userEvent, waitFor } from '../../test/utils'
import { otlpDocument, type FixtureSpan } from '../trace-viewer/traceFixtures'
import { SessionTranscriptTrace } from './SessionTranscriptTrace'

function sessionSpans(content: boolean): FixtureSpan[] {
  return [
    {
      id: 'session',
      name: 'invoke_agent Code',
      end: 5000,
      attrs: { 'gen_ai.operation.name': 'invoke_agent', 'session.id': 's-1', ...(content ? { 'input.value': 'Fix the flaky test' } : {}) },
    },
    {
      id: 'call',
      parent: 'session',
      name: 'chat claude-sonnet-4-5',
      start: 100,
      end: 1200,
      kind: 3,
      attrs: { 'gen_ai.operation.name': 'chat', 'gen_ai.usage.input_tokens': 900, 'gen_ai.usage.output_tokens': 80 },
      events: [{ name: 'antiphon.compaction', at: 1000, attrs: { 'antiphon.compaction.trigger': 'manual' } }],
    },
  ]
}

describe('SessionTranscriptTrace (GitHub #147)', () => {
  it('reads the session trace without content, then refetches with content=true on request', async () => {
    const urls: URL[] = []
    server.use(
      http.get('/api/sessions/:id/transcript/trace', ({ request }) => {
        const url = new URL(request.url)
        urls.push(url)
        return HttpResponse.json(otlpDocument(sessionSpans(url.searchParams.get('content') === 'true')))
      }),
    )
    renderWithProviders(<SessionTranscriptTrace sessionId="s-1" />)

    expect(await screen.findByRole('treeitem', { name: 'chat claude-sonnet-4-5' })).toBeInTheDocument()
    expect(screen.getByTestId('span-compaction')).toBeInTheDocument()
    expect(urls).toHaveLength(1)
    expect(urls[0].pathname).toBe('/api/sessions/s-1/transcript/trace')
    expect(urls[0].searchParams.get('format')).toBe('otlp')
    expect(urls[0].searchParams.has('content')).toBe(false)

    await userEvent.click(screen.getByRole('switch', { name: /Show content/ }))
    await waitFor(() => expect(urls).toHaveLength(2))
    expect(urls[1].searchParams.get('content')).toBe('true')
    expect(await screen.findByText('Fix the flaky test')).toBeInTheDocument()
  })
})
