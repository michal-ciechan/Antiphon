import { MantineProvider } from '@mantine/core'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { render, screen, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterAll, afterEach, describe, expect, it, vi } from 'vitest'
import type { ExecutionArtifactPart, ExecutionArtifactsDto, NodeExecutionDto, WorkflowNodeDto } from '../../../../api/reviewEngine'
import { oneShotReviewerSpans, otlpDocument } from '../../../trace-viewer/traceFixtures'
import { fakeReviewApi, forceReviewApiMode } from '../../reviewApi'
import { NodeSidePanel } from './NodeSidePanel'

const reviewer: WorkflowNodeDto = { id: 'review', kind: 'Agent', run: 'Review', description: 'Review each group.', params: {} }
const categorise: WorkflowNodeDto = { id: 'categorise', kind: 'Decision', run: 'Categorise', description: 'Categorise the change.', params: {} }

function execution(def: WorkflowNodeDto, overrides: Partial<NodeExecutionDto> = {}): NodeExecutionDto {
  return {
    id: `${def.id}-execution`,
    nodeId: def.id,
    iteration: 1,
    kind: def.kind,
    status: 'Succeeded',
    itemKey: null,
    outcome: null,
    provider: null,
    model: null,
    transport: null,
    inputTokens: 0,
    outputTokens: 0,
    costUsd: 0,
    startedAt: null,
    completedAt: null,
    summary: null,
    ...overrides,
  }
}

function renderPanel(def: WorkflowNodeDto, e: NodeExecutionDto) {
  const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  return render(
    <QueryClientProvider client={queryClient}>
      <MantineProvider forceColorScheme="dark">
        <NodeSidePanel def={def} runId="run-1" execs={[e]} iteration={1} now={0} policyPending={false} policyUnavailable={false} />
      </MantineProvider>
    </QueryClientProvider>,
  )
}

describe('Execution raw input and output (GH-61)', () => {
  const original = { list: fakeReviewApi.listExecutionArtifacts, page: fakeReviewApi.getExecutionArtifactPage }
  const list = vi.fn(async (_runId: string, executionId: string): Promise<ExecutionArtifactsDto> => ({
    executionId,
    kind: 'Agent',
    items: [
      { part: 'pack', attempt: null, taskId: null, available: true, reason: null },
      { part: 'input', attempt: 1, taskId: 'task-1', available: true, reason: null },
      { part: 'output', attempt: 1, taskId: 'task-1', available: true, reason: null },
    ],
  }))
  const page = vi.fn(async (_runId: string, _executionId: string, part: ExecutionArtifactPart) => ({
    text: part === 'input' ? 'the reviewer brief' : part === 'output' ? 'the reviewer answer' : 'the context pack',
    nextOffset: null,
  }))
  forceReviewApiMode('fake')
  fakeReviewApi.listExecutionArtifacts = list
  fakeReviewApi.getExecutionArtifactPage = page
  afterEach(() => {
    list.mockClear()
    page.mockClear()
  })
  afterAll(() => {
    fakeReviewApi.listExecutionArtifacts = original.list
    fakeReviewApi.getExecutionArtifactPage = original.page
    forceReviewApiMode(null)
  })

  it('opens the raw input and output of a reviewer execution', async () => {
    renderPanel(reviewer, execution(reviewer, { itemKey: 'security', transport: 'Seat' }))

    expect(screen.queryByRole('button', { name: 'Show raw input and output' })).toBeInTheDocument()
    await userEvent.click(screen.getByRole('button', { name: 'Show raw input and output' }))
    await userEvent.click(await screen.findByRole('tab', { name: 'Raw parts' }))
    expect(list).toHaveBeenCalledWith('run-1', 'review-execution')
    await userEvent.click(await screen.findByRole('button', { name: 'Open input, attempt 1' }))
    const raw = await screen.findByRole('region', { name: 'input, attempt 1' })
    expect(within(raw).getByText('the reviewer brief')).toBeInTheDocument()
    expect(page).toHaveBeenLastCalledWith('run-1', 'review-execution', 'input', 1, 0)
    await userEvent.click(screen.getByRole('button', { name: 'Open output, attempt 1' }))
    const answer = await screen.findByRole('region', { name: 'output, attempt 1' })
    expect(within(answer).getByText('the reviewer answer')).toBeInTheDocument()
    expect(page).toHaveBeenLastCalledWith('run-1', 'review-execution', 'output', 1, 0)
  })

  it('opens a partial transcript for a running one-shot reviewer attempt', async () => {
    const snapshot = '{"type":"antiphon_transcript_snapshot","status":"partial","eventOffset":1}'
    list.mockResolvedValueOnce({
      executionId: 'review-execution',
      kind: 'Agent',
      items: [{ part: 'transcript', attempt: 2, taskId: null, available: true, reason: null }],
    })
    page.mockResolvedValueOnce({ text: snapshot, nextOffset: null })
    renderPanel(reviewer, execution(reviewer, { status: 'Running', transport: 'OneShot' }))

    await userEvent.click(screen.getByRole('button', { name: 'Show raw input and output' }))
    await userEvent.click(await screen.findByRole('tab', { name: 'Raw parts' }))
    await userEvent.click(await screen.findByRole('button', { name: 'Open transcript, attempt 2' }))
    const transcript = await screen.findByRole('region', { name: 'transcript, attempt 2' })
    expect(within(transcript).getByText(snapshot)).toBeInTheDocument()
    expect(page).toHaveBeenLastCalledWith('run-1', 'review-execution', 'transcript', 2, 0)
  })

  it('opens a retained task range as an event timeline', async () => {
    const transcript = {
      part: 'transcript-range-test' as const, attempt: 1, taskId: 'task-1', status: 'partial',
      capturedAt: '2026-12-03T12:00:00Z', nativeConversationId: null, truncated: false,
    }
    const index = vi.spyOn(fakeReviewApi, 'listExecutionTranscripts').mockResolvedValue([transcript])
    const events = vi.spyOn(fakeReviewApi, 'getExecutionTranscriptEvents').mockResolvedValue({
      events: ['{"type":"response_item","payload":{"type":"function_call"}}'], nextOffset: null,
    })
    try {
      renderPanel(reviewer, execution(reviewer, { status: 'Running', itemKey: 'security', transport: 'Seat' }))
      await userEvent.click(screen.getByRole('button', { name: 'Show raw input and output' }))
      await userEvent.click(await screen.findByRole('tab', { name: 'Raw parts' }))
      await userEvent.click(screen.getByRole('button', { name: 'Show transcript timeline' }))
      await userEvent.click(await screen.findByRole('button', { name: 'Native transcript 1' }))
      expect(await screen.findByText('response_item · function_call')).toBeInTheDocument()
      expect(events).toHaveBeenCalledWith('run-1', 'review-execution', transcript, 0)
    } finally {
      index.mockRestore()
      events.mockRestore()
    }
  })

  it('shows a one-shot execution transcript as a span tree, not JSON lines, and fetches content only on request (GitHub #147)', async () => {
    const trace = vi.spyOn(fakeReviewApi, 'getExecutionTrace').mockImplementation(async (_runId, executionId, { content }) =>
      otlpDocument(oneShotReviewerSpans(content, executionId)))
    const index = vi.spyOn(fakeReviewApi, 'listExecutionTranscripts')
    try {
      renderPanel(reviewer, execution(reviewer, { itemKey: 'security', transport: 'OneShot' }))
      await userEvent.click(screen.getByRole('button', { name: 'Show raw input and output' }))

      expect(screen.getByRole('tab', { name: 'Transcript' })).toHaveAttribute('aria-selected', 'true')
      const tree = await screen.findByRole('tree', { name: 'Trace spans' })
      expect(within(tree).getByRole('treeitem', { name: 'invoke_agent security' })).toBeInTheDocument()
      expect(within(tree).getByRole('treeitem', { name: 'invoke_agent Explore' })).toHaveAttribute('aria-level', '4')
      expect(within(within(tree).getByRole('treeitem', { name: 'execute_tool Bash' })).getByTestId('span-failed')).toBeInTheDocument()
      expect(screen.getByTestId('trace-exit-code')).toHaveTextContent('exit 0')
      expect(screen.queryByRole('button', { name: 'Show transcript timeline' })).not.toBeInTheDocument()
      expect(index).not.toHaveBeenCalled()
      expect(trace).toHaveBeenCalledTimes(1)
      expect(trace).toHaveBeenLastCalledWith('run-1', 'review-execution', { content: false })
      // GitHub #199: "Open full screen" opens the same tree full width in a new tab, at its own URL.
      const fullScreen = screen.getByRole('link', { name: 'Open full screen' })
      expect(fullScreen).toHaveAttribute('href', '/reviews/run-1/executions/review-execution/transcript')
      expect(fullScreen).toHaveAttribute('target', '_blank')

      await userEvent.click(within(tree).getByRole('treeitem', { name: 'invoke_agent claude-cli' }))
      expect(screen.getByTestId('no-content')).toHaveTextContent('Content is off')
      await userEvent.click(screen.getByRole('switch', { name: /Show content/ }))
      expect(trace).toHaveBeenLastCalledWith('run-1', 'review-execution', { content: true })
      expect(await within(screen.getByTestId('trace-details')).findByText('Review the security of this change.')).toBeInTheDocument()
      expect(screen.getByRole('link', { name: 'Open full screen' })).toHaveAttribute('href', '/reviews/run-1/executions/review-execution/transcript?content=true')
    } finally {
      trace.mockRestore()
      index.mockRestore()
    }
  })

  it('opens retained decision input', async () => {
    list.mockResolvedValueOnce({
      executionId: 'categorise-execution',
      kind: 'Decision',
      items: [{ part: 'input', attempt: 1, taskId: null, available: true, reason: null }],
    })
    page.mockResolvedValueOnce({ text: 'the decision request', nextOffset: null })
    renderPanel(categorise, execution(categorise, { summary: 'feature' }))

    await userEvent.click(screen.getByRole('button', { name: 'Show raw input and output' }))
    await userEvent.click(await screen.findByRole('tab', { name: 'Raw parts' }))
    await userEvent.click(await screen.findByRole('button', { name: 'Open input, attempt 1' }))
    expect(await screen.findByText('the decision request')).toBeInTheDocument()
    expect(page).toHaveBeenLastCalledWith('run-1', 'categorise-execution', 'input', 1, 0)
  })
})
