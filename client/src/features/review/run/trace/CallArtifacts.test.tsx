import userEvent from '@testing-library/user-event'
import { afterAll, afterEach, describe, expect, it, vi } from 'vitest'
import type { ExecutionArtifactPart } from '../../../../api/reviewEngine'
import { renderWithProviders, screen, within } from '../../../../test/utils'
import { otlpDocument, type FixtureSpan } from '../../../trace-viewer/traceFixtures'
import { errorDetailLine } from '../../../trace-viewer/traceFormat'
import { buildTranscriptTrace } from '../../../trace-viewer/traceModel'
import { TraceViewer } from '../../../trace-viewer/TraceViewer'
import { fakeReviewApi, forceReviewApiMode } from '../../reviewApi'
import { CallArtifacts } from './CallArtifacts'
import { callArtifactLink } from './traceModel'

const rejected: FixtureSpan = {
  id: 'call-0',
  parent: 'verify',
  name: 'chat jev',
  kind: 3,
  start: 10,
  end: 40,
  error: true,
  attrs: {
    'gen_ai.operation.name': 'chat',
    'antiphon.call.outcome': 'too-large',
    'error.type': 'max_tokens_exceeded',
    'http.response.status_code': 400,
    'antiphon.error.reason': 'max_tokens_exceeded',
    'antiphon.artifact.execution_id': 'exec-1',
    'antiphon.artifact.attempt': 3,
    'antiphon.artifact.parts': ['input', 'output'],
  },
}

const spans: FixtureSpan[] = [
  { id: 'verify', name: 'verify', start: 0, end: 100, attrs: { 'openinference.span.kind': 'CHAIN' } },
  rejected,
  {
    id: 'fallback-0',
    parent: 'verify',
    name: 'fallback decision-model:context-relevance → heuristic',
    start: 40,
    end: 40,
    attrs: {
      'antiphon.fallback.kind': 'context-scorer',
      'antiphon.fallback.from': 'decision-model:context-relevance',
      'antiphon.fallback.to': 'heuristic',
      'antiphon.fallback.reason': 'decision-model:context-relevance abandoned: too large',
    },
  },
]

function withSpanExtras() {
  return (
    <TraceViewer
      document={otlpDocument(spans)}
      loading={false}
      content={false}
      onContentChange={() => {}}
      spanExtras={(span) => {
        const link = callArtifactLink(span.metadata.attributes)
        return link ? <CallArtifacts runId="run-1" link={link} /> : null
      }}
    />
  )
}

describe('a model call span links its retained request and response (GitHub #169)', () => {
  const original = fakeReviewApi.getExecutionArtifactPage
  const page = vi.fn(async (_runId: string, _executionId: string, part: ExecutionArtifactPart) => ({
    text: part === 'input' ? '{"questions":{}}' : 'HTTP body\n{"error":{"type":"invalid_request_error"}}',
    nextOffset: null,
  }))
  forceReviewApiMode('fake')
  fakeReviewApi.getExecutionArtifactPage = page
  afterEach(() => page.mockClear())
  afterAll(() => {
    fakeReviewApi.getExecutionArtifactPage = original
    forceReviewApiMode(null)
  })

  it('reads the artifact link from the span attributes', () => {
    expect(callArtifactLink({ 'antiphon.artifact.execution_id': 'exec-1', 'antiphon.artifact.attempt': 3, 'antiphon.artifact.parts': ['input', 'output', 'transcript'] }))
      .toEqual({ executionId: 'exec-1', attempt: 3, parts: ['input', 'output'] })
    expect(callArtifactLink({ 'antiphon.artifact.execution_id': 'exec-1', 'antiphon.artifact.attempt': '2' }))
      .toEqual({ executionId: 'exec-1', attempt: 2, parts: ['input', 'output'] })
    expect(callArtifactLink({ 'antiphon.artifact.attempt': 3 })).toBeNull()
    expect(callArtifactLink({ 'antiphon.artifact.execution_id': 'exec-1', 'antiphon.artifact.attempt': 0 })).toBeNull()
  })

  it('reads "outcome · HTTP status · reason" for a failed call, and an older span once, not twice', () => {
    const trace = buildTranscriptTrace(otlpDocument(spans))
    expect(errorDetailLine(trace.byId.get(trace.spans.find((s) => s.title === 'chat jev')!.id)!.metadata)).toBe('too-large · HTTP 400 · max_tokens_exceeded')

    const older = otlpDocument([{ id: 'old', name: 'chat jev', error: true, attrs: { 'antiphon.call.outcome': 'rejected', 'error.type': 'rejected' } }])
    older.resourceSpans![0].scopeSpans![0].spans![0].status = { code: 2, message: 'rejected' }
    const span = buildTranscriptTrace(older).spans[0]
    expect(errorDetailLine(span.metadata)).toBe('rejected')
  })

  it('shows the detail line and loads the request and the error body only when opened', async () => {
    renderWithProviders(withSpanExtras())

    await userEvent.click(screen.getByRole('treeitem', { name: 'chat jev' }))
    const details = screen.getByTestId('trace-details')
    expect(within(details).getByTestId('span-error-detail')).toHaveTextContent('too-large · HTTP 400 · max_tokens_exceeded')
    expect(within(details).queryByTestId('no-content')).not.toBeInTheDocument()
    expect(page).not.toHaveBeenCalled()
    // GitHub #199: the retained call opens its attempt's transcript full width in a new tab.
    expect(within(details).getByRole('link', { name: 'Open transcript' })).toHaveAttribute('href', '/reviews/run-1/executions/exec-1/transcript?attempt=3')

    await userEvent.click(within(details).getByRole('button', { name: 'Response or error body' }))
    const body = await screen.findByRole('region', { name: 'Response or error body, attempt 3' })
    expect(await within(body).findByText(/invalid_request_error/)).toBeInTheDocument()
    expect(page).toHaveBeenLastCalledWith('run-1', 'exec-1', 'output', 3, 0)

    await userEvent.click(within(details).getByRole('button', { name: 'Request' }))
    expect(await screen.findByRole('region', { name: 'Request, attempt 3' })).toBeInTheDocument()
    expect(page).toHaveBeenLastCalledWith('run-1', 'exec-1', 'input', 3, 0)
  })

  // GitHub #171: a call span with its own record opens the exact request and the raw response by its call parts.
  it('opens the full request and response of a call with its own record', async () => {
    const callId = '0f8fad5b-d9cb-469f-a165-70867728950e'
    const hex = callId.replace(/-/g, '')
    const attributes = {
      'antiphon.artifact.execution_id': 'exec-1',
      'antiphon.artifact.attempt': 4,
      'antiphon.artifact.parts': ['input', 'output', `call-${hex}-request`, `call-${hex}-response`, `call-${hex}`],
      'antiphon.call.id': callId,
    }
    const link = callArtifactLink(attributes)
    expect(link).toEqual({
      executionId: 'exec-1',
      attempt: 4,
      parts: ['input', 'output'],
      call: { id: callId, request: `call-${hex}-request`, response: `call-${hex}-response` },
    })
    expect(callArtifactLink({ ...attributes, 'antiphon.artifact.parts': ['input', 'output'] })).toEqual({ executionId: 'exec-1', attempt: 4, parts: ['input', 'output'] })

    renderWithProviders(<CallArtifacts runId="run-1" link={link!} />)
    expect(screen.getByTestId('call-id')).toHaveTextContent(callId)
    expect(screen.queryByRole('button', { name: 'Request' })).not.toBeInTheDocument()
    await userEvent.click(screen.getByRole('button', { name: 'Open full request' }))
    expect(await screen.findByRole('region', { name: 'Open full request, attempt 4' })).toBeInTheDocument()
    await vi.waitFor(() => expect(page).toHaveBeenLastCalledWith('run-1', 'exec-1', `call-${hex}-request`, 4, 0))
    await userEvent.click(screen.getByRole('button', { name: 'Open full response' }))
    expect(await screen.findByRole('region', { name: 'Open full response, attempt 4' })).toBeInTheDocument()
    await vi.waitFor(() => expect(page).toHaveBeenLastCalledWith('run-1', 'exec-1', `call-${hex}-response`, 4, 0))
  })

  it('shows a fallback span with its reason and no artifact link', async () => {
    renderWithProviders(withSpanExtras())

    await userEvent.click(screen.getByRole('treeitem', { name: 'fallback decision-model:context-relevance → heuristic' }))
    const details = screen.getByTestId('trace-details')
    expect(within(details).getByTestId('span-fallback')).toHaveTextContent('Fallback: decision-model:context-relevance → heuristic')
    expect(within(details).getByTestId('span-fallback')).toHaveTextContent('abandoned: too large')
    expect(within(details).queryByTestId('call-artifacts')).not.toBeInTheDocument()
  })
})
